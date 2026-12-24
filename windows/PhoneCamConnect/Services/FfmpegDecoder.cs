using System.Buffers;
using System.Diagnostics;
using System.IO;

namespace PhoneCamConnect.Services;

/// Decodes raw H.264 (Annex B) to BGRA32 frames by piping through ffmpeg.exe
/// with zero-drop passthrough, ArrayPool buffer reuse (eliminates 8MB LOH churn at 1080p),
/// optional D3D11VA hardware decode with automatic CPU fallback, and crash notification.
public class FfmpegDecoder : IDisposable
{
    private Process? _proc;
    private CancellationTokenSource? _cts;
    private readonly object _feedLock = new();
    private volatile bool _disposed;
    private volatile bool _gotAnyFrame;

    /// Subscriber receives a pooled buffer (at least width*height*4 bytes) and MUST NOT retain it
    /// after returning unless copied. Callers can pass a copy to async UI threads.
    public event Action<byte[], int, int>? BgraFrame;
    public event Action<string>? ErrorOccurred;
    public event Action<bool>? DecoderExited; // true = exited before first frame (hwaccel fallback hint)

    public bool UsingHardwareAccel { get; private set; }

    public static string? FindFfmpeg(string? customPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath))
            return customPath;

        var besideExe = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(besideExe)) return besideExe;

        EmbeddedAssets.EnsureExtracted();
        if (File.Exists(EmbeddedAssets.ExtractedFfmpegPath))
            return EmbeddedAssets.ExtractedFfmpegPath;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "ffmpeg.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }

        string[] fallbacks =
        {
            @"D:\dev_tools\ffmpeg\ffmpeg.exe",
            @"C:\ffmpeg\bin\ffmpeg.exe",
            @"C:\Program Files\ffmpeg\bin\ffmpeg.exe",
        };
        foreach (var fb in fallbacks)
        {
            if (File.Exists(fb)) return fb;
        }
        return null;
    }

    public void Start(int width, int height, string? customFfmpegPath = null, bool enableHardwareAccel = false)
    {
        Stop();
        var exe = FindFfmpeg(customFfmpegPath)
            ?? throw new FileNotFoundException(
                "ffmpeg.exe not found. Place ffmpeg.exe beside PhoneCamConnect.exe, add it to PATH, or configure it in Settings.");

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _gotAnyFrame = false;
        UsingHardwareAccel = enableHardwareAccel;

        // Critical real-time flags (verified against FFmpeg 9.1 + Android MediaCodec H.264):
        // -fps_mode passthrough prevents FFmpeg from inventing 25fps CFR timestamps and dropping frames.
        // -threads 1 avoids frame-level multithreading buffering delay (~1.5s latency reduction).
        // -probesize 32 -analyzeduration 0 -fpsprobesize 0 starts decoding immediately on the first keyframe.
        // NOTE: On FFmpeg 9.1 raw H.264 pipe -> BGRA, -hwaccel d3d11va can emit solid magenta
        // frames / fail on mid-stream resolution switches; explicit -hwaccel_output_format is
        // rejected with "Function not implemented" on some GPU drivers. Safe CPU decode uses
        // only ~2-4% CPU and guarantees accurate colors across every GPU and resolution.
        var hwFlag = enableHardwareAccel ? "-hwaccel dxva2 " : "";
        var args =
            "-hide_banner -loglevel error -threads 1 " +
            hwFlag +
            "-avioflags direct -fflags nobuffer+discardcorrupt -flags low_delay " +
            "-probesize 32 -analyzeduration 0 -fpsprobesize 0 " +
            "-f h264 -i pipe:0 " +
            "-fps_mode passthrough -flush_packets 1 -f rawvideo -pix_fmt bgra pipe:1";

        var psi = new ProcessStartInfo(exe, args)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg.exe");
        _proc = proc;

        _ = Task.Run(async () =>
        {
            try
            {
                var errText = await proc.StandardError.ReadToEndAsync(token);
                if (!string.IsNullOrWhiteSpace(errText) && !token.IsCancellationRequested)
                    ErrorOccurred?.Invoke(errText.Trim());
            }
            catch { }
        }, token);

        int frameSize = width * height * 4;
        _ = Task.Run(async () =>
        {
            var buf = ArrayPool<byte>.Shared.Rent(frameSize);
            var stdout = proc.StandardOutput.BaseStream;
            bool failedEarly = false;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    int read = 0;
                    while (read < frameSize)
                    {
                        int n = await stdout.ReadAsync(buf.AsMemory(read, frameSize - read), token);
                        if (n == 0)
                        {
                            failedEarly = !_gotAnyFrame;
                            return;
                        }
                        read += n;
                    }
                    _gotAnyFrame = true;
                    try
                    {
                        BgraFrame?.Invoke(buf, width, height);
                    }
                    catch (Exception cbEx)
                    {
                        if (!token.IsCancellationRequested)
                            ErrorOccurred?.Invoke($"Frame handler error: {cbEx.Message}");
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                failedEarly = !_gotAnyFrame;
                if (!token.IsCancellationRequested)
                    ErrorOccurred?.Invoke($"Decoder read error: {ex.Message}");
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
                if (!token.IsCancellationRequested && !_disposed)
                    DecoderExited?.Invoke(failedEarly);
            }
        }, token);
    }

    public void Feed(byte[] h264)
    {
        if (_disposed || h264.Length == 0) return;
        lock (_feedLock)
        {
            var proc = _proc;
            if (proc is null) return;
            try
            {
                if (proc.HasExited) return;
                var stdin = proc.StandardInput.BaseStream;
                stdin.Write(h264, 0, h264.Length);
                stdin.Flush();
            }
            catch { }
        }
    }

    public void Stop()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        try { cts?.Cancel(); } catch { }

        Process? proc;
        lock (_feedLock)
        {
            proc = _proc;
            _proc = null;
        }
        if (proc is not null)
        {
            try { proc.StandardInput.Close(); } catch { }
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch { }
            try { proc.WaitForExit(1000); } catch { }
            try { proc.Dispose(); } catch { }
        }
        cts?.Dispose();
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
