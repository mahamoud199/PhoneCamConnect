using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;

namespace PhoneCamConnect.Services;

public record BluetoothPeer(string Id, string Name, bool IsPhoneCamService, string? ServiceName = null, bool IsPaired = true, bool HasSpp = true);
public record BluetoothProbeResult(bool Ok, string? DeviceId, string? DeviceName, int Battery, string? Error);

/// Bluetooth on Windows: fast parallel RFCOMM SPP discovery (cached selector + timeout-bounded
/// uncached SDP query on paired devices), clear PhoneCam SDP filtering, probe handshake,
/// pairing, network bootstrap (get_network_info), and full-duplex remote control.
/// Never carries HD video (uses Wi-Fi / USB tether / Hotspot for H.264).
public static class BluetoothControl
{
    public static readonly Guid SppUuid = new("00001101-0000-1000-8000-00805F9B34FB");
    public const string ExpectedServiceName = "PhoneCamConnect";
    private const uint SdpServiceNameAttributeId = 0x0100;
    private const byte SdpStringHeaderType = 0x25;

    public static string FormatException(Exception ex)
    {
        if (!string.IsNullOrWhiteSpace(ex.Message)) return ex.Message.Trim();
        if (ex.InnerException is not null && !string.IsNullOrWhiteSpace(ex.InnerException.Message))
            return ex.InnerException.Message.Trim();
        return $"{ex.GetType().Name} (0x{ex.HResult:X8})";
    }

    public static async Task<(List<BluetoothPeer> Peers, List<string> AllPairedNames, string? Error)> FindSppPeersAsync(bool includeAllSpp = false)
    {
        var peers = new Dictionary<string, BluetoothPeer>(StringComparer.OrdinalIgnoreCase);
        var allPairedNames = new List<string>();
        var errors = new List<string>();

        // 1. Fast cached RFCOMM SPP selector scan
        try
        {
            var selector = RfcommDeviceService.GetDeviceSelector(RfcommServiceId.FromUuid(SppUuid));
            var infos = await DeviceInformation.FindAllAsync(selector);
            foreach (var info in infos)
            {
                if (string.IsNullOrWhiteSpace(info.Name)) continue;
                try
                {
                    using var svc = await RfcommDeviceService.FromIdAsync(info.Id);
                    if (svc is not null)
                    {
                        await AddServiceIfMatchingAsync(svc, info.Name, info.Id, includeAllSpp, peers);
                    }
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            errors.Add(FormatException(ex));
        }

        // 2. Fast PARALLEL timeout-bounded uncached SDP query on all paired Classic Bluetooth devices.
        // Never blocks 20+ seconds on sleeping speakers/earbuds!
        try
        {
            var pairedSelector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            var pairedInfos = await DeviceInformation.FindAllAsync(pairedSelector);
            foreach (var d in pairedInfos)
            {
                if (!string.IsNullOrWhiteSpace(d.Name))
                    allPairedNames.Add(d.Name);
            }

            var tasks = pairedInfos.Select(async devInfo =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2500));
                    var task = QueryPairedDeviceAsync(devInfo, includeAllSpp, peers);
                    var done = await Task.WhenAny(task, Task.Delay(Timeout.Infinite, cts.Token));
                    if (done == task) await task;
                }
                catch { }
            }).ToArray();

            await Task.WhenAll(tasks);
        }
        catch (Exception ex)
        {
            errors.Add(FormatException(ex));
        }

        var result = peers.Values.ToList();
        result.Sort((a, b) =>
        {
            int cmp = b.IsPhoneCamService.CompareTo(a.IsPhoneCamService);
            if (cmp != 0) return cmp;
            cmp = b.HasSpp.CompareTo(a.HasSpp);
            return cmp != 0 ? cmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        return (result, allPairedNames.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n).ToList(),
            result.Count == 0 && errors.Count > 0 ? string.Join(" | ", errors) : null);
    }

    private static async Task QueryPairedDeviceAsync(
        DeviceInformation devInfo,
        bool includeAllSpp,
        Dictionary<string, BluetoothPeer> peers)
    {
        using var btDev = await BluetoothDevice.FromIdAsync(devInfo.Id);
        if (btDev is null) return;
        var name = string.IsNullOrWhiteSpace(btDev.Name) ? devInfo.Name : btDev.Name;
        var rfcomm = await btDev.GetRfcommServicesForIdAsync(
            RfcommServiceId.FromUuid(SppUuid),
            BluetoothCacheMode.Uncached);

        if (rfcomm?.Services is not null && rfcomm.Services.Count > 0)
        {
            foreach (var svc in rfcomm.Services)
            {
                using (svc)
                {
                    await AddServiceIfMatchingAsync(svc, name, $"btdev:{devInfo.Id}", includeAllSpp, peers);
                }
            }
        }
        else if (includeAllSpp)
        {
            // When user checks "Show all SPP", also show paired phones that don't expose SPP right now
            // so the user immediately sees which devices ARE paired in Windows!
            lock (peers)
            {
                var key = $"paired-nospp:{devInfo.Id}";
                peers.TryAdd(key, new BluetoothPeer($"btdev:{devInfo.Id}", name, false, null, true, false));
            }
        }
    }

    private static async Task AddServiceIfMatchingAsync(
        RfcommDeviceService svc,
        string fallbackName,
        string preferredConnectId,
        bool includeAllSpp,
        Dictionary<string, BluetoothPeer> target)
    {
        string? svcName = null;
        bool isPhoneCam = false;
        try
        {
            var attrs = await svc.GetSdpRawAttributesAsync(BluetoothCacheMode.Uncached);
            if (attrs.TryGetValue(SdpServiceNameAttributeId, out var rawBuf))
            {
                svcName = DecodeSdpString(rawBuf.ToArray());
                if (!string.IsNullOrWhiteSpace(svcName) &&
                    svcName.Contains(ExpectedServiceName, StringComparison.OrdinalIgnoreCase))
                {
                    isPhoneCam = true;
                }
            }
        }
        catch
        {
            try
            {
                var attrs = await svc.GetSdpRawAttributesAsync();
                if (attrs.TryGetValue(SdpServiceNameAttributeId, out var rawBuf))
                {
                    svcName = DecodeSdpString(rawBuf.ToArray());
                    if (!string.IsNullOrWhiteSpace(svcName) &&
                        svcName.Contains(ExpectedServiceName, StringComparison.OrdinalIgnoreCase))
                    {
                        isPhoneCam = true;
                    }
                }
            }
            catch { }
        }

        if (!isPhoneCam && !includeAllSpp) return;

        var key = !string.IsNullOrWhiteSpace(svc.ConnectionHostName?.RawName)
            ? $"{svc.ConnectionHostName.RawName}:{svc.ConnectionServiceName}"
            : $"{fallbackName}:{svc.ServiceId?.AsString()}";

        lock (target)
        {
            if (!target.TryGetValue(key, out var existing) || (isPhoneCam && !existing.IsPhoneCamService))
            {
                target[key] = new BluetoothPeer(preferredConnectId, fallbackName, isPhoneCam, svcName, true, true);
            }
        }
    }

    public static async Task<BluetoothProbeResult> ProbeAsync(BluetoothPeer peer, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var tcs = new TaskCompletionSource<BluetoothProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var client = new ControlClient();
        client.MessageReceived += msg =>
        {
            if (msg.TryGetProperty("type", out var tp) && tp.GetString() == "hello_ack")
            {
                var devId = msg.TryGetProperty("deviceId", out var idp) ? idp.GetString() : null;
                var devName = msg.TryGetProperty("deviceName", out var np) ? np.GetString() : peer.Name;
                int bat = msg.TryGetProperty("battery", out var bp) && bp.TryGetInt32(out var bv) ? bv : -1;
                tcs.TrySetResult(new BluetoothProbeResult(true, devId, devName, bat, null));
            }
        };
        client.Disconnected += reason =>
        {
            tcs.TrySetResult(new BluetoothProbeResult(false, null, peer.Name, -1, reason ?? "Closed"));
        };

        try
        {
            await client.ConnectBluetoothAsync(peer.Id, cts.Token);
            await client.HelloAsync();
            using var reg = cts.Token.Register(() => tcs.TrySetCanceled(cts.Token));
            return await tcs.Task;
        }
        catch (OperationCanceledException)
        {
            return new BluetoothProbeResult(false, null, peer.Name, -1, "Timed out waiting for PhoneCam hello_ack");
        }
        catch (Exception ex)
        {
            var msg = FormatException(ex);
            if (ex.HResult == unchecked((int)0x8007277C) || ex.HResult == unchecked((int)0x80072750))
                msg = $"{peer.Name} is not running PhoneCam Connect (or is out of range).";
            return new BluetoothProbeResult(false, null, peer.Name, -1, msg);
        }
    }

    public static List<Protocol.NetworkAddress> ParseNetworkAddresses(JsonElement networkInfoMsg)
    {
        var list = new List<Protocol.NetworkAddress>();
        if (!networkInfoMsg.TryGetProperty("addresses", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var ip = item.TryGetProperty("ip", out var ipP) ? ipP.GetString() : null;
            if (string.IsNullOrWhiteSpace(ip)) continue;
            var kind = item.TryGetProperty("kind", out var kP) ? (kP.GetString() ?? "other") : "other";
            var iface = item.TryGetProperty("iface", out var iP) ? (iP.GetString() ?? "") : "";
            var prio = item.TryGetProperty("priority", out var pP) && pP.TryGetInt32(out var pv) ? pv : 0;
            list.Add(new Protocol.NetworkAddress(ip, kind, iface, prio));
        }
        list.Sort((a, b) => b.Priority.CompareTo(a.Priority));
        return list;
    }

    private static string? DecodeSdpString(byte[] bytes)
    {
        if (bytes.Length < 2) return null;
        if (bytes[0] == SdpStringHeaderType)
        {
            int len = bytes[1];
            if (bytes.Length >= 2 + len)
                return Encoding.UTF8.GetString(bytes, 2, len).TrimEnd('\0');
        }
        if (bytes[0] == 0x26 && bytes.Length >= 3)
        {
            int len = (bytes[1] << 8) | bytes[2];
            if (bytes.Length >= 3 + len)
                return Encoding.UTF8.GetString(bytes, 3, len).TrimEnd('\0');
        }
        return null;
    }
}
