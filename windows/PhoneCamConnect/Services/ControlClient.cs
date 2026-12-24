using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;

namespace PhoneCamConnect.Services;

public interface IControlTransport : IDisposable
{
    string TransportKind { get; } // "tcp" or "bluetooth"
    bool IsConnected { get; }
    Stream InputStream { get; }
    Stream OutputStream { get; }
    Task OpenAsync(CancellationToken ct);
}

public sealed class TcpControlTransport : IControlTransport
{
    private readonly string _host;
    private readonly int _port;
    private TcpClient? _tcp;
    private NetworkStream? _stream;

    public TcpControlTransport(string host, int port)
    {
        _host = host;
        _port = port;
    }

    public string TransportKind => "tcp";
    public bool IsConnected => _tcp?.Connected == true;
    public Stream InputStream => _stream ?? throw new InvalidOperationException("TCP transport not opened");
    public Stream OutputStream => _stream ?? throw new InvalidOperationException("TCP transport not opened");

    public async Task OpenAsync(CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(_host, _port, ct);
        _tcp = tcp;
        _stream = tcp.GetStream();
    }

    public void Dispose()
    {
        try { _stream?.Dispose(); } catch { }
        try { _tcp?.Dispose(); } catch { }
        _stream = null;
        _tcp = null;
    }
}

public sealed class BluetoothControlTransport : IControlTransport
{
    private readonly string _serviceDeviceId;
    private RfcommDeviceService? _service;
    private StreamSocket? _socket;
    private Stream? _inStream;
    private Stream? _outStream;
    private volatile bool _connected;

    public BluetoothControlTransport(string serviceDeviceId)
    {
        _serviceDeviceId = serviceDeviceId;
    }

    public string TransportKind => "bluetooth";
    public bool IsConnected => _connected && _socket is not null;
    public Stream InputStream => _inStream ?? throw new InvalidOperationException("Bluetooth transport not opened");
    public Stream OutputStream => _outStream ?? throw new InvalidOperationException("Bluetooth transport not opened");

    public async Task OpenAsync(CancellationToken ct)
    {
        RfcommDeviceService? service = null;
        if (_serviceDeviceId.StartsWith("btdev:", StringComparison.Ordinal))
        {
            var btId = _serviceDeviceId.Substring("btdev:".Length);
            using var btDev = await Windows.Devices.Bluetooth.BluetoothDevice.FromIdAsync(btId).AsTask(ct)
                ?? throw new IOException("Could not open paired Bluetooth device. Ensure phone Bluetooth is ON and paired.");
            var found = await btDev.GetRfcommServicesForIdAsync(
                RfcommServiceId.FromUuid(BluetoothControl.SppUuid),
                Windows.Devices.Bluetooth.BluetoothCacheMode.Uncached).AsTask(ct);
            if (found?.Services is null || found.Services.Count == 0)
                throw new IOException("PhoneCam Connect Bluetooth service not found on phone. Open PhoneCam Connect on the phone first.");
            foreach (var candidate in found.Services)
            {
                if (service is null)
                    service = candidate;
                else
                    candidate.Dispose();
            }
        }
        else
        {
            service = await RfcommDeviceService.FromIdAsync(_serviceDeviceId).AsTask(ct)
                ?? throw new IOException("Could not open Bluetooth RFCOMM service. Ensure the phone is paired and PhoneCam Connect is open.");
        }

        if (service is null)
            throw new IOException("PhoneCam Connect Bluetooth service not found on phone. Open PhoneCam Connect on the phone first.");

        var socket = new StreamSocket();
        await socket.ConnectAsync(
            service.ConnectionHostName,
            service.ConnectionServiceName,
            SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication).AsTask(ct);

        _service = service;
        _socket = socket;
        _inStream = socket.InputStream.AsStreamForRead(0);
        _outStream = socket.OutputStream.AsStreamForWrite(0);
        _connected = true;
    }

    public void Dispose()
    {
        _connected = false;
        try { _inStream?.Dispose(); } catch { }
        try { _outStream?.Dispose(); } catch { }
        try { _socket?.Dispose(); } catch { }
        try { _service?.Dispose(); } catch { }
        _inStream = null;
        _outStream = null;
        _socket = null;
        _service = null;
    }
}

public class ControlClient : IDisposable
{
    private IControlTransport? _transport;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private CancellationTokenSource? _readCts;
    private int _disposed;
    private volatile bool _closed;

    public event Action<JsonElement>? MessageReceived;
    public event Action<Protocol.Frame>? VideoFrameReceived;
    public event Action<string?>? Disconnected;

    public string TransportKind => _transport?.TransportKind ?? "none";
    public bool IsConnected => _disposed == 0 && !_closed && _transport?.IsConnected == true;

    public Task ConnectAsync(string host, int port, CancellationToken ct) =>
        ConnectWithTransportAsync(new TcpControlTransport(host, port), ct);

    public Task ConnectBluetoothAsync(string serviceDeviceId, CancellationToken ct) =>
        ConnectWithTransportAsync(new BluetoothControlTransport(serviceDeviceId), ct);

    public async Task ConnectWithTransportAsync(IControlTransport transport, CancellationToken ct)
    {
        _transport = transport;
        await transport.OpenAsync(ct);
        _closed = false;
        var isBt = transport.TransportKind == "bluetooth";
        _reader = isBt ? null : new StreamReader(transport.InputStream, Encoding.UTF8);
        _writer = new StreamWriter(transport.OutputStream, new UTF8Encoding(false)) { AutoFlush = true };
        _readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var token = _readCts.Token;
        _ = Task.Run(async () =>
        {
            string? reason = null;
            try
            {
                if (isBt)
                {
                    reason = await ReadBluetoothDemuxLoopAsync(transport.InputStream, token);
                }
                else
                {
                    while (!token.IsCancellationRequested)
                    {
                        var line = await _reader!.ReadLineAsync(token);
                        if (line is null)
                        {
                            reason = "Remote closed connection";
                            break;
                        }
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        try
                        {
                            using var doc = JsonDocument.Parse(line);
                            MessageReceived?.Invoke(doc.RootElement.Clone());
                        }
                        catch
                        {
                            // Ignore malformed JSON line instead of dropping session.
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                reason = null;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
            }
            finally
            {
                _closed = true;
                if (_disposed == 0)
                    Disconnected?.Invoke(reason);
            }
        }, token);
    }

    private async Task<string?> ReadBluetoothDemuxLoopAsync(Stream stream, CancellationToken token)
    {
        var rxBuf = new byte[65536];
        int rxPos = 0, rxLen = 0;
        var header = new byte[24];
        using var lineBuf = new MemoryStream(4096);

        async ValueTask<int> ReadByteOrEofAsync()
        {
            if (rxPos >= rxLen)
            {
                rxLen = await stream.ReadAsync(rxBuf.AsMemory(0, rxBuf.Length), token);
                rxPos = 0;
                if (rxLen == 0) return -1;
            }
            return rxBuf[rxPos++];
        }

        async ValueTask<bool> ReadExactAsync(byte[] dst, int offset, int count)
        {
            while (count > 0)
            {
                if (rxPos < rxLen)
                {
                    int take = Math.Min(count, rxLen - rxPos);
                    Buffer.BlockCopy(rxBuf, rxPos, dst, offset, take);
                    rxPos += take;
                    offset += take;
                    count -= take;
                }
                else
                {
                    rxLen = await stream.ReadAsync(rxBuf.AsMemory(0, rxBuf.Length), token);
                    rxPos = 0;
                    if (rxLen == 0) return false;
                }
            }
            return true;
        }

        while (!token.IsCancellationRequested)
        {
            int b = await ReadByteOrEofAsync();
            if (b < 0) return "Remote closed connection";
            if (b is '\r' or '\n' or ' ' or '\t') continue;

            if (b == 'P')
            {
                header[0] = (byte)'P';
                if (!await ReadExactAsync(header, 1, 23)) return "Remote closed connection";
                if (header[1] != 'C' || header[2] != 'C' || header[3] != '1')
                    throw new InvalidDataException("Bad BT binary frame magic");
                byte type = header[4];
                bool key = (header[5] & 1) != 0;
                long pts = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8));
                uint len = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16));
                uint seq = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20));
                if (len > 4 * 1024 * 1024) throw new InvalidDataException("BT frame too large");
                var payload = new byte[len];
                if (!await ReadExactAsync(payload, 0, (int)len)) return "Remote closed connection";
                VideoFrameReceived?.Invoke(new Protocol.Frame(type, key, pts, seq, payload));
            }
            else
            {
                lineBuf.SetLength(0);
                lineBuf.WriteByte((byte)b);
                while (!token.IsCancellationRequested)
                {
                    int c = await ReadByteOrEofAsync();
                    if (c < 0) return "Remote closed connection";
                    if (c == '\n') break;
                    if (c != '\r') lineBuf.WriteByte((byte)c);
                }
                if (lineBuf.Length == 0) continue;
                try
                {
                    var text = Encoding.UTF8.GetString(lineBuf.GetBuffer(), 0, (int)lineBuf.Length);
                    using var doc = JsonDocument.Parse(text);
                    MessageReceived?.Invoke(doc.RootElement.Clone());
                }
                catch
                {
                    // Ignore malformed line
                }
            }
        }
        return null;
    }

    public async Task SendAsync(object message)
    {
        if (_disposed != 0 || _closed) throw new InvalidOperationException("Not connected");
        var writer = _writer ?? throw new InvalidOperationException("Not connected");
        var line = JsonSerializer.Serialize(message);
        await _sendLock.WaitAsync();
        try
        {
            if (_disposed != 0 || _closed) throw new InvalidOperationException("Not connected");
            await writer.WriteLineAsync(line);
            await writer.FlushAsync();
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public Task HelloAsync() => SendAsync(new
    {
        type = "hello",
        version = Protocol.ProtocolVersion,
        client = "PhoneCam Connect Windows",
        clientId = Environment.MachineName,
        clientName = Environment.MachineName
    });

    public Task PairAsync(string? token, string? pairingCode = null) => SendAsync(new
    {
        type = "pair_request",
        clientId = Environment.MachineName,
        clientName = Environment.MachineName,
        pairingToken = token,
        pairingCode
    });

    public Task GetNetworkInfoAsync() => SendAsync(new { type = "get_network_info" });
    public Task RequestStatusAsync() => SendAsync(new { type = "status" });
    public Task RequestKeyframeAsync() => SendAsync(new { type = "request_keyframe" });

    public Task ConfigureAsync(string camera, int w, int h, int fps, int kbps, bool flash) =>
        SendAsync(new
        {
            type = "camera_config",
            camera,
            width = w,
            height = h,
            fps,
            bitrateKbps = kbps,
            flash
        });

    public Task CameraControlAsync(
        double? zoom = null,
        int? exposureEv = null,
        string? wbMode = null,
        string? afMode = null,
        bool triggerFocus = false)
    {
        var payload = new Dictionary<string, object> { ["type"] = "camera_control" };
        if (zoom.HasValue) payload["zoom"] = zoom.Value;
        if (exposureEv.HasValue) payload["exposureEv"] = exposureEv.Value;
        if (!string.IsNullOrWhiteSpace(wbMode)) payload["wbMode"] = wbMode;
        if (!string.IsNullOrWhiteSpace(afMode)) payload["afMode"] = afMode;
        if (triggerFocus) payload["triggerFocus"] = true;
        return SendAsync(payload);
    }

    public Task StartStreamAsync() => SendAsync(new { type = "stream_start" });
    public Task StopStreamAsync() => SendAsync(new { type = "stream_stop" });
    public Task StartBtVideoAsync(int width = 320, int height = 240, int fps = 12, int quality = 34) =>
        SendAsync(new { type = "bt_video_start", width, height, fps, quality });
    public Task StopBtVideoAsync() => SendAsync(new { type = "bt_video_stop" });
    public Task StartBtH264Async(int width = 512, int height = 288, int fps = 15, int bitrateKbps = 450) =>
        SendAsync(new { type = "bt_h264_start", width, height, fps, bitrateKbps });
    public Task StopBtH264Async() => SendAsync(new { type = "bt_h264_stop" });
    public Task PingAsync(long tsMs) => SendAsync(new { type = "ping", ts = tsMs });

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _closed = true;
        try { _readCts?.Cancel(); } catch { }
        try { _writer?.Dispose(); } catch { }
        try { _reader?.Dispose(); } catch { }
        try { _transport?.Dispose(); } catch { }
        _readCts?.Dispose();
        _sendLock.Dispose();
    }
}
