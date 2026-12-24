using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace PhoneCamConnect.Services;

public record VirtualCameraStatus(bool X64Registered, bool X86Registered, string Summary);
public record AdbDeviceInfo(string Serial, string State);

public static class VirtualCameraHelper
{
    public static VirtualCameraStatus CheckRegistration()
    {
        bool x64 = HasClsid(RegistryView.Registry64);
        bool x86 = HasClsid(RegistryView.Registry32);
        string summary = (x64, x86) switch
        {
            (true, true) => "Registered (x64 & x86) — ready in Zoom/Meet/Teams/OBS",
            (true, false) => "Registered (x64 only) — register x86 for 32-bit apps",
            (false, true) => "Registered (x86 only) — register x64 for 64-bit apps",
            _ => "Not registered yet — click Register Camera (Admin)"
        };
        return new VirtualCameraStatus(x64, x86, summary);
    }

    private static bool HasClsid(RegistryView view)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, view);
            using var sub = baseKey.OpenSubKey($@"CLSID\{Protocol.DirectShowClsid}\InprocServer32");
            var path = sub?.GetValue(null) as string;
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    public static string? FindDirectShowDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
        {
            var c1 = Path.Combine(dir.FullName, "directshow");
            if (File.Exists(Path.Combine(c1, "register_camera.bat"))) return c1;
            var c2 = Path.Combine(dir.FullName, "windows", "directshow");
            if (File.Exists(Path.Combine(c2, "register_camera.bat"))) return c2;
        }
        EmbeddedAssets.EnsureExtracted();
        if (File.Exists(Path.Combine(EmbeddedAssets.ExtractedDirectShowDir, "register_camera.bat")))
            return EmbeddedAssets.ExtractedDirectShowDir;
        return null;
    }

    public static Task<(bool Ok, string Message)> RegisterVirtualCameraElevatedAsync() =>
        RunElevatedScriptAsync("register_camera.bat", "Virtual camera registration");

    public static Task<(bool Ok, string Message)> UnregisterVirtualCameraElevatedAsync() =>
        RunElevatedScriptAsync("unregister_camera.bat", "Virtual camera unregistration");

    private static async Task<(bool Ok, string Message)> RunElevatedScriptAsync(string scriptName, string label)
    {
        var dir = FindDirectShowDirectory();
        if (dir is null) return (false, $"{scriptName} not found.");
        var scriptPath = Path.Combine(dir, scriptName);
        if (!File.Exists(scriptPath)) return (false, $"{scriptPath} not found.");

        try
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{scriptPath}\"\"")
            {
                WorkingDirectory = dir,
                UseShellExecute = true,
                Verb = "runas"
            };
            using var p = Process.Start(psi);
            if (p is null) return (false, $"Failed to launch {scriptName}.");
            await p.WaitForExitAsync();
            return p.ExitCode == 0
                ? (true, $"{label} completed. Restart Zoom/Teams/OBS if open.")
                : (false, $"{label} exited with code {p.ExitCode}.");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, "Administrator prompt canceled.");
        }
        catch (Exception ex)
        {
            return (false, $"{label} error: {ex.Message}");
        }
    }

    public static async Task<(bool Ok, string Message)> AddFirewallRulesElevatedAsync()
    {
        var cmd =
            "netsh advfirewall firewall delete rule name=\"PhoneCam Connect Discovery\" >nul 2>&1 & " +
            "netsh advfirewall firewall delete rule name=\"PhoneCam Connect Control & Video\" >nul 2>&1 & " +
            $"netsh advfirewall firewall add rule name=\"PhoneCam Connect Discovery\" dir=in action=allow protocol=UDP localport={Protocol.DiscoveryPort} profile=private && " +
            $"netsh advfirewall firewall add rule name=\"PhoneCam Connect Control & Video\" dir=in action=allow protocol=TCP localport={Protocol.ControlPort},{Protocol.VideoPort} profile=private";
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/c {cmd}")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var p = Process.Start(psi);
            if (p is null) return (false, "Failed to launch firewall update.");
            await p.WaitForExitAsync();
            return p.ExitCode == 0
                ? (true, "Firewall rules added for Private networks (UDP 47810, TCP 47811–47812).")
                : (false, $"Firewall update exited with code {p.ExitCode}.");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, "Administrator prompt canceled.");
        }
        catch (Exception ex)
        {
            return (false, $"Firewall error: {ex.Message}");
        }
    }

    public static string? FindAdb()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var d in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var c = Path.Combine(d.Trim(), "adb.exe");
                if (File.Exists(c)) return c;
            }
            catch { }
        }
        var androidHome = Environment.GetEnvironmentVariable("ANDROID_HOME")
            ?? Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT");
        if (!string.IsNullOrWhiteSpace(androidHome))
        {
            var c = Path.Combine(androidHome, "platform-tools", "adb.exe");
            if (File.Exists(c)) return c;
        }
        const string fallback = @"C:\dev\Android\Sdk\platform-tools\adb.exe";
        return File.Exists(fallback) ? fallback : null;
    }

    public static async Task<(List<AdbDeviceInfo> Devices, string? Error)> ListAdbDevicesAsync()
    {
        var adb = FindAdb();
        if (adb is null) return (new List<AdbDeviceInfo>(), "adb.exe not found on PATH or ANDROID_HOME.");
        try
        {
            var psi = new ProcessStartInfo(adb, "devices")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p is null) return (new List<AdbDeviceInfo>(), "Failed to launch adb.exe.");
            var stdout = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();

            var list = new List<AdbDeviceInfo>();
            foreach (var raw in stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                if (line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase) || line.StartsWith("*"))
                    continue;
                var parts = line.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                    list.Add(new AdbDeviceInfo(parts[0], parts[1]));
            }
            return (list, null);
        }
        catch (Exception ex)
        {
            return (new List<AdbDeviceInfo>(), ex.Message);
        }
    }

    public static async Task<(bool Ok, string Message)> ForwardUsbPortsAsync()
    {
        var adb = FindAdb();
        if (adb is null)
            return (false, "adb.exe not found on PATH or ANDROID_HOME.");

        var (devices, listErr) = await ListAdbDevicesAsync();
        if (!string.IsNullOrEmpty(listErr))
            return (false, $"adb devices failed: {listErr}");

        if (devices.Count == 0)
            return (false, "No USB Android device detected. Enable USB debugging and reconnect the cable (or use Bluetooth / Wi-Fi).");

        var ready = devices.Where(d => d.State == "device").ToList();
        if (ready.Count == 0)
        {
            if (devices.Any(d => d.State == "unauthorized"))
                return (false, "Phone USB debugging is unauthorized — unlock phone and tap Allow on the USB debugging dialog.");
            return (false, $"USB device state is '{devices[0].State}'. Reconnect cable and try again.");
        }

        var serialArg = ready.Count > 1 ? $"-s {ready[0].Serial} " : "";
        foreach (var port in new[] { Protocol.ControlPort, Protocol.VideoPort })
        {
            try
            {
                var psi = new ProcessStartInfo(adb, $"{serialArg}forward tcp:{port} tcp:{port}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var p = Process.Start(psi);
                if (p is null) return (false, "Failed to launch adb.exe.");
                var stdout = await p.StandardOutput.ReadToEndAsync();
                var stderr = await p.StandardError.ReadToEndAsync();
                await p.WaitForExitAsync();
                if (p.ExitCode != 0)
                {
                    var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                    return (false, $"adb forward tcp:{port} failed: {detail.Trim()}");
                }
            }
            catch (Exception ex)
            {
                return (false, $"adb error: {ex.Message}");
            }
        }
        return (true, $"USB ports 47811/47812 forwarded via adb ({ready[0].Serial}).");
    }
}
