using System.IO.MemoryMappedFiles;

namespace PhoneCamConnect.Services;

/// Feeds top-down BGRA32 frames to the DirectShow "PhoneCam Connect" filter via shared memory.
/// Layout (little-endian int32 header + pixels):
///   [0] width (0 when inactive)
///   [4] height (0 when inactive)
///   [8] sequence (seqlock: odd while writing, even when complete)
///   [12] heartbeatMs (low 32 bits of TickCount64)
///   [16..] width * height * 4 bytes BGRA32 (max 1920x1080)
public class SharedMemoryOutput : IDisposable
{
    public const string MapName = "PhoneCamConnectFrame";
    public const int MaxWidth = 1920;
    public const int MaxHeight = 1080;
    public const int HeaderBytes = 16;

    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _view;
    private readonly object _lock = new();
    private int _seq; // always kept even when idle
    private volatile bool _disposed;

    public SharedMemoryOutput(string? mapName = null)
    {
        _mmf = MemoryMappedFile.CreateOrOpen(mapName ?? MapName, HeaderBytes + MaxWidth * MaxHeight * 4);
        _view = _mmf.CreateViewAccessor();
        Clear();
    }

    public void WriteFrame(byte[] bgra, int width, int height)
    {
        if (_disposed) return;
        if (width <= 0 || height <= 0 || width > MaxWidth || height > MaxHeight) return;
        int byteCount = Math.Min(bgra.Length, width * height * 4);

        lock (_lock)
        {
            if (_disposed) return;
            // Odd sequence tells the DirectShow reader a write is in progress.
            int odd = _seq + 1;
            _view.Write(8, odd);
            Thread.MemoryBarrier();

            _view.Write(0, width);
            _view.Write(4, height);
            _view.Write(12, unchecked((int)Environment.TickCount64));
            _view.WriteArray(HeaderBytes, bgra, 0, byteCount);

            Thread.MemoryBarrier();
            _seq = odd + 1;
            _view.Write(8, _seq);
        }
    }

    public void Clear()
    {
        if (_disposed) return;
        lock (_lock)
        {
            if (_disposed) return;
            int odd = _seq + 1;
            _view.Write(8, odd);
            Thread.MemoryBarrier();
            _view.Write(0, 0);
            _view.Write(4, 0);
            _view.Write(12, unchecked((int)Environment.TickCount64));
            Thread.MemoryBarrier();
            _seq = odd + 1;
            _view.Write(8, _seq);
        }
    }

    public (int Width, int Height, int Sequence, int HeartbeatMs) ReadHeader()
    {
        lock (_lock)
        {
            return (_view.ReadInt32(0), _view.ReadInt32(4), _view.ReadInt32(8), _view.ReadInt32(12));
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        Clear();
        _disposed = true;
        lock (_lock)
        {
            try { _view.Dispose(); } catch { }
            try { _mmf.Dispose(); } catch { }
        }
    }
}
