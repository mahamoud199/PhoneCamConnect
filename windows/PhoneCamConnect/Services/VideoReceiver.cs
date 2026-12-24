using System.Net.Sockets;

namespace PhoneCamConnect.Services;

/// Connects to phone video port (Wi-Fi IP, or 127.0.0.1 via adb forward for USB).
public class VideoReceiver
{
    public event Action<Protocol.Frame>? FrameReceived;
    public event Action<string?>? Disconnected;

    public async Task RunAsync(string host, int port, CancellationToken ct)
    {
        string? reason = null;
        try
        {
            using var tcp = new TcpClient { NoDelay = true, ReceiveBufferSize = 1024 * 1024 };
            await tcp.ConnectAsync(host, port, ct);
            var stream = tcp.GetStream();
            while (!ct.IsCancellationRequested)
            {
                var frame = await Protocol.ReadFrameAsync(stream, ct);
                if (frame is null)
                {
                    reason = "Video stream closed by phone";
                    break;
                }
                FrameReceived?.Invoke(frame);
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
            Disconnected?.Invoke(reason);
        }
    }
}
