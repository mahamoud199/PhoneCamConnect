using System.Net;
using System.Net.Sockets;

namespace PhoneCamConnect.Services;

/// MVP OBS fallback path: relays raw H.264 to OBS as a Media Source
/// (udp://127.0.0.1:47813, input format h264), then in OBS click "Start Virtual Camera".
/// Caches the latest SPS/PPS codec config and prepends it before every IDR keyframe so
/// late-joining OBS sessions lock onto video immediately.
public class ObsRelay : IDisposable
{
    public const int SafeUdpPayloadBytes = 1400;

    private readonly UdpClient _udp = new();
    private readonly IPEndPoint _target;
    private readonly object _lock = new();
    private byte[]? _cachedCodecConfig;
    private volatile bool _disposed;

    public ObsRelay(int port = Protocol.ObsUdpPort)
    {
        _target = new IPEndPoint(IPAddress.Loopback, port);
    }

    public bool Enabled { get; set; } = true;

    public byte[]? CachedConfig
    {
        get { lock (_lock) return _cachedCodecConfig is null ? null : (byte[])_cachedCodecConfig.Clone(); }
    }

    public bool HasCachedConfig
    {
        get { lock (_lock) return _cachedCodecConfig is { Length: > 0 }; }
    }

    public void Feed(byte frameType, bool keyframe, byte[] h264) =>
        Feed(h264, isConfig: frameType == Protocol.FrameTypeConfig, isKeyframe: keyframe);

    public void Feed(byte[] h264) => Feed(h264, isConfig: false, isKeyframe: false);

    public void Feed(byte[] h264, bool isConfig, bool isKeyframe)
    {
        if (_disposed || h264.Length == 0) return;

        byte[]? configToPrepend = null;
        lock (_lock)
        {
            if (isConfig)
            {
                _cachedCodecConfig = (byte[])h264.Clone();
            }
            else if (isKeyframe && _cachedCodecConfig is { Length: > 0 })
            {
                configToPrepend = _cachedCodecConfig;
            }
        }

        if (!Enabled) return;
        try
        {
            if (configToPrepend is not null && !StartsWithSameBytes(h264, configToPrepend) && !H264SpsParser.ContainsSps(h264))
            {
                SendChunked(configToPrepend);
            }
            SendChunked(h264);
        }
        catch
        {
            // Never stall or crash the main receive pipeline if UDP relay fails.
        }
    }

    public void ResetCache()
    {
        lock (_lock) { _cachedCodecConfig = null; }
    }

    private void SendChunked(byte[] data)
    {
        for (int i = 0; i < data.Length; i += SafeUdpPayloadBytes)
        {
            int count = Math.Min(SafeUdpPayloadBytes, data.Length - i);
            _udp.Send(data.AsSpan(i, count), _target);
        }
    }

    private static bool StartsWithSameBytes(byte[] haystack, byte[] prefix)
    {
        if (haystack.Length < prefix.Length) return false;
        return haystack.AsSpan(0, prefix.Length).SequenceEqual(prefix);
    }

    public void Dispose()
    {
        _disposed = true;
        try { _udp.Dispose(); } catch { }
    }
}
