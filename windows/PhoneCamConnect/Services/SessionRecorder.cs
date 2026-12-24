using System.Diagnostics;
using System.IO;

namespace PhoneCamConnect.Services;

/// Zero-reencode local MP4 recorder piping incoming H.264 Annex-B packets
/// directly to ffmpeg.exe (-c:v copy) strictly on user demand.
public class SessionRecorder : IDisposable
{
    private Process? _proc;
    private readonly object _lock = new();
    private byte[]? _cachedConfig;
    private bool _wroteHeaderKeyframe;
    private long _bytesWritten;
    private DateTime _startedUtc;
    private string? _outputPath;
    private volatile bool _recording;

    public bool IsRecording => _recording;
    public string? OutputPath => _outputPath;
    public long BytesWritten => Interlocked.Read(ref _bytesWritten);
    public TimeSpan Elapsed => _recording ? (DateTime.UtcNow - _startedUtc) : TimeSpan.Zero;

    public static string DefaultRecordingsFolder() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "PhoneCamConnect");

    public static string BuildOutputPath(string? folder = null)
    {
        var dir = string.IsNullOrWhiteSpace(folder) ? DefaultRecordingsFolder() : folder;
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"PhoneCam_{DateTime.Now:yyyyMMdd_HHmmss}.mp4");
    }

    public static string BuildFfmpegArgs(int fps, string outputPath)
    {
        int safeFps = Math.Clamp(fps, 10, 60);
        return $"-hide_banner -loglevel error -y -fflags +genpts -r {safeFps} -f h264 -i pipe:0 -c:v copy -movflags +faststart \"{outputPath}\"";
    }

    public string Start(int fps, string? customFfmpegPath = null, string? outputFolder = null, byte[]? initialConfig = null)
    {
        Stop();
        var exe = FfmpegDecoder.FindFfmpeg(customFfmpegPath)
            ?? throw new FileNotFoundException("ffmpeg.exe not found — required for MP4 recording.");

        var outPath = BuildOutputPath(outputFolder);
        var psi = new ProcessStartInfo(exe, BuildFfmpegArgs(fps, outPath))
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg recorder.");
        lock (_lock)
        {
            _proc = proc;
            _outputPath = outPath;
            _cachedConfig = initialConfig?.ToArray();
            _wroteHeaderKeyframe = false;
            _bytesWritten = 0;
            _startedUtc = DateTime.UtcNow;
            _recording = true;
        }
        return outPath;
    }

    public void Feed(Protocol.Frame frame)
    {
        if (!_recording || frame.Payload.Length == 0) return;
        lock (_lock)
        {
            var proc = _proc;
            if (!_recording || proc is null) return;
            try
            {
                if (proc.HasExited)
                {
                    _recording = false;
                    return;
                }
                if (frame.Type == Protocol.FrameTypeConfig)
                {
                    _cachedConfig = frame.Payload.ToArray();
                    return;
                }
                var stdin = proc.StandardInput.BaseStream;
                if (!_wroteHeaderKeyframe)
                {
                    if (!frame.Keyframe) return;
                    if (_cachedConfig is { Length: > 0 })
                    {
                        stdin.Write(_cachedConfig, 0, _cachedConfig.Length);
                        Interlocked.Add(ref _bytesWritten, _cachedConfig.Length);
                    }
                    _wroteHeaderKeyframe = true;
                }
                else if (frame.Keyframe && _cachedConfig is { Length: > 0 } && !H264SpsParser.ContainsSps(frame.Payload))
                {
                    stdin.Write(_cachedConfig, 0, _cachedConfig.Length);
                    Interlocked.Add(ref _bytesWritten, _cachedConfig.Length);
                }
                stdin.Write(frame.Payload, 0, frame.Payload.Length);
                stdin.Flush();
                Interlocked.Add(ref _bytesWritten, frame.Payload.Length);
            }
            catch
            {
                _recording = false;
            }
        }
    }

    public string? Stop()
    {
        Process? proc;
        string? outPath;
        lock (_lock)
        {
            _recording = false;
            proc = _proc;
            _proc = null;
            outPath = _outputPath;
            _wroteHeaderKeyframe = false;
        }
        if (proc is not null)
        {
            try { proc.StandardInput.Close(); } catch { }
            try
            {
                if (!proc.WaitForExit(4000))
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
            try { proc.Dispose(); } catch { }
        }
        return outPath;
    }

    public void Dispose() => Stop();
}
