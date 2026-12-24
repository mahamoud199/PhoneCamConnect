using System.Buffers.Binary;
using System.IO;

namespace PhoneCamConnect;

public static class Protocol
{
    public const int ProtocolVersion = 2;
    public const int DiscoveryPort = 47810;
    public const int ControlPort = 47811;
    public const int VideoPort = 47812;
    public const int ObsUdpPort = 47813;

    public const byte FrameTypeVideo = 1;
    public const byte FrameTypeConfig = 2;

    public const string DirectShowClsid = "{7E3A1C2E-9B4D-4F6A-A1C2-50486F6E6543}";
    public const string VirtualCameraName = "PhoneCam Connect";

    public record VideoPreset(string Key, string Label, int Width, int Height, int Fps, int BitrateKbps);

    public static readonly VideoPreset[] Presets =
    {
        new("LOW", "Low 640x480 @15", 640, 480, 15, 800),
        new("STANDARD", "Standard 1280x720 @30", 1280, 720, 30, 4000),
        new("HIGH", "High 1920x1080 @30", 1920, 1080, 30, 8000),
        new("SMOOTH", "Smooth 1280x720 @60", 1280, 720, 60, 6000),
    };

    public static readonly string[] WbModes = { "auto", "daylight", "cloudy", "tungsten", "fluorescent" };
    public static readonly string[] AfModes = { "auto", "locked" };

    public record NetworkAddress(string Ip, string Kind, string Iface, int Priority);

    public record Frame(byte Type, bool Keyframe, long PtsUs, uint Sequence, byte[] Payload);

    public static byte[] EncodeFrame(byte type, bool keyframe, long ptsUs, uint seq, ReadOnlySpan<byte> payload)
    {
        var buf = new byte[24 + payload.Length];
        buf[0] = (byte)'P';
        buf[1] = (byte)'C';
        buf[2] = (byte)'C';
        buf[3] = (byte)'1';
        buf[4] = type;
        buf[5] = keyframe ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(8), ptsUs);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20), seq);
        payload.CopyTo(buf.AsSpan(24));
        return buf;
    }

    public static async Task<Frame?> ReadFrameAsync(Stream s, CancellationToken ct)
    {
        var header = new byte[24];
        if (!await ReadExactAsync(s, header, ct)) return null;
        if (header[0] != 'P' || header[1] != 'C' || header[2] != 'C' || header[3] != '1')
            throw new InvalidDataException("Bad frame magic");
        byte type = header[4];
        bool key = (header[5] & 1) != 0;
        long pts = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8));
        uint len = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16));
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20));
        if (len > 16 * 1024 * 1024) throw new InvalidDataException("Frame too large");
        var payload = new byte[len];
        if (!await ReadExactAsync(s, payload, ct)) return null;
        return new Frame(type, key, pts, seq, payload);
    }

    private static async Task<bool> ReadExactAsync(Stream s, byte[] buf, CancellationToken ct)
    {
        int read = 0;
        while (read < buf.Length)
        {
            int n = await s.ReadAsync(buf.AsMemory(read), ct);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }
}
