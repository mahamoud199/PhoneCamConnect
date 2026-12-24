using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace PhoneCamConnect.Services;

public record PhoneDevice(
    string DeviceId,
    string DeviceName,
    string IpAddress,
    int ControlPort,
    int VideoPort,
    int Battery,
    string[] Transports);

public class DiscoveryService
{
    private static List<IPEndPoint> GetBroadcastTargets(int port)
    {
        var targets = new Dictionary<string, IPEndPoint>
        {
            ["255.255.255.255"] = new(IPAddress.Broadcast, port)
        };
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                var props = nic.GetIPProperties();
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ipBytes = ua.Address.GetAddressBytes();
                    var maskBytes = ua.IPv4Mask?.GetAddressBytes();
                    if (maskBytes is null || maskBytes.Length != 4) continue;
                    var bcast = new byte[4];
                    for (int i = 0; i < 4; i++)
                        bcast[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
                    var addr = new IPAddress(bcast);
                    targets.TryAdd(addr.ToString(), new IPEndPoint(addr, port));
                }
            }
        }
        catch
        {
            // Fall back to global broadcast only.
        }
        return targets.Values.ToList();
    }

    public async Task<List<PhoneDevice>> DiscoverAsync(TimeSpan timeout, CancellationToken ct, int port = Protocol.DiscoveryPort)
    {
        var found = new Dictionary<string, PhoneDevice>();
        using var udp = new UdpClient { EnableBroadcast = true };
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

        var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            type = "discover",
            version = Protocol.ProtocolVersion,
            client = "PhoneCam Connect Windows",
            clientId = Environment.MachineName
        }));

        foreach (var ep in GetBroadcastTargets(port))
        {
            try { await udp.SendAsync(payload, ep, ct); } catch { }
        }
        // Also probe loopback in case fake_phone.py is running locally.
        try { await udp.SendAsync(payload, new IPEndPoint(IPAddress.Loopback, port), ct); } catch { }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            while (true)
            {
                var result = await udp.ReceiveAsync(cts.Token);
                try
                {
                    using var doc = JsonDocument.Parse(result.Buffer);
                    var r = doc.RootElement;
                    if (!r.TryGetProperty("type", out var typeProp) || typeProp.GetString() != "device_announce")
                        continue;
                    var id = r.GetProperty("deviceId").GetString() ?? result.RemoteEndPoint.Address.ToString();
                    var name = r.GetProperty("deviceName").GetString() ?? "Android Phone";
                    var ctrlPort = r.GetProperty("controlPort").GetInt32();
                    var vidPort = r.GetProperty("videoPort").GetInt32();
                    int battery = r.TryGetProperty("battery", out var b) && b.TryGetInt32(out var bv) ? bv : -1;
                    var transports = r.TryGetProperty("transports", out var t) && t.ValueKind == JsonValueKind.Array
                        ? t.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToArray()
                        : Array.Empty<string>();
                    found[id] = new PhoneDevice(id, name, result.RemoteEndPoint.Address.ToString(),
                        ctrlPort, vidPort, battery, transports);
                }
                catch
                {
                    // Ignore stray/malformed UDP packets.
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        return found.Values.ToList();
    }
}
