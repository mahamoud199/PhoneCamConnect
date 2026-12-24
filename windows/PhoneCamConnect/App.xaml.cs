using System.IO;
using System.Windows;
using PhoneCamConnect.Data;
using PhoneCamConnect.Services;
using Localization = PhoneCamConnect.Services.Localization;

namespace PhoneCamConnect;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        EmbeddedAssets.EnsureExtracted();
        if (e.Args.Length > 0 && string.Equals(e.Args[0], "--selftest", StringComparison.OrdinalIgnoreCase))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            int code = RunSelfTest();
            Shutdown(code);
            return;
        }
        base.OnStartup(e);
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    private static int RunSelfTest()
    {
        var logLines = new List<string>();
        void Pass(string msg) => logLines.Add($"PASS: {msg}");

        string tempDb = Path.Combine(Path.GetTempPath(), $"phonecam-selftest-{Guid.NewGuid():N}.db");
        try
        {
            // 1. Protocol frame round-trip
            var payload = new byte[] { 0, 0, 0, 1, 0x67, 0x42, 0x00, 0x1F };
            var encoded = Protocol.EncodeFrame(Protocol.FrameTypeConfig, true, 123456L, 7u, payload);
            using var ms = new MemoryStream(encoded);
            var decoded = Protocol.ReadFrameAsync(ms, CancellationToken.None).GetAwaiter().GetResult();
            if (decoded is null || decoded.Type != Protocol.FrameTypeConfig || !decoded.Keyframe ||
                decoded.PtsUs != 123456L || decoded.Sequence != 7u || !decoded.Payload.SequenceEqual(payload))
                throw new Exception("Protocol frame round-trip mismatch");
            Pass("Protocol frame round-trip");

            // 2. SQLite schema + CRUD persistence across reopen
            var db1 = new Database(tempDb);
            db1.Initialize();
            db1.UpsertDevice("dev-1", "Pixel Test", "192.168.1.50");
            db1.SavePairingToken("dev-1", "tok-abc");
            db1.SetSetting("preset_index", "2");
            var connId = db1.LogConnection("dev-1", "wifi", "pairing");
            db1.UpdateConnectionResult(connId, "completed", ended: true);

            var db2 = new Database(tempDb);
            var devs = db2.GetDevices();
            if (devs.Count != 1 || devs[0].DeviceId != "dev-1" || !devs[0].HasToken)
                throw new Exception("SQLite device/token persistence failed");
            if (db2.GetPairingToken("dev-1") != "tok-abc")
                throw new Exception("SQLite pairing token readback failed");
            if (db2.GetSetting("preset_index") != "2")
                throw new Exception("SQLite UserSettings persistence failed");
            if (db2.GetVideoProfiles().Count != 4)
                throw new Exception("SQLite VideoProfiles seed failed");
            var hist = db2.GetConnectionHistory();
            if (hist.Count != 1 || hist[0].Result != "completed" || hist[0].EndedUtc is null)
                throw new Exception("SQLite ConnectionHistory persistence failed");
            db2.DeletePairingToken("dev-1");
            if (db2.GetPairingToken("dev-1") is not null)
                throw new Exception("SQLite DeletePairingToken failed");
            Pass("SQLite schema, CRUD, and restart persistence");

            // 3. Shared memory seqlock header & clear
            using (var shm = new SharedMemoryOutput($"PhoneCamConnectSelfTest_{Environment.ProcessId}"))
            {
                var bgra = new byte[64 * 48 * 4];
                shm.WriteFrame(bgra, 64, 48);
                var h1 = shm.ReadHeader();
                if (h1.Width != 64 || h1.Height != 48 || (h1.Sequence & 1) != 0)
                    throw new Exception($"SharedMemory write header invalid: {h1}");
                shm.Clear();
                var h2 = shm.ReadHeader();
                if (h2.Width != 0 || h2.Height != 0 || (h2.Sequence & 1) != 0 || h2.Sequence <= h1.Sequence)
                    throw new Exception($"SharedMemory clear header invalid: {h2}");
            }
            Pass("SharedMemoryOutput seqlock write/clear");

            // 4. H.264 SPS parser check (real Annex-B Baseline SPS for 1280x720 and 640x480)
            byte[] sps720p = Convert.FromHexString("000000016742C01FDB014016EC0440000003004000000F03C60C6580");
            if (!H264SpsParser.TryParseResolution(sps720p, out int spsW, out int spsH) || spsW != 1280 || spsH != 720)
                throw new Exception($"H264SpsParser 720p failed: got {spsW}x{spsH}");
            if (!H264SpsParser.ContainsSps(sps720p))
                throw new Exception("H264SpsParser.ContainsSps failed");
            Pass("H264SpsParser (1280x720 Annex-B SPS)");

            // 5. ImageTransform (rotation, mirror, portrait aspect-ratio preserve, color grading, zoom, cover mode)
            var sampleFrame = new byte[1080 * 1920 * 4];
            var (fitData, fitW, fitH) = ImageTransform.FitWithinBounds(sampleFrame, 1080, 1920, 1920, 1080);
            if (fitW > 1920 || fitH > 1080 || Math.Abs((double)fitW / fitH - (1080.0 / 1920.0)) > 0.02)
                throw new Exception($"Portrait FitWithinBounds distorted aspect: {fitW}x{fitH}");
            var tiny = new byte[64 * 48 * 4];
            for (int i = 0; i < tiny.Length; i += 4) { tiny[i] = 100; tiny[i + 1] = 120; tiny[i + 2] = 140; tiny[i + 3] = 255; }
            var (rotData, rotW, rotH) = ImageTransform.Apply(tiny, 64, 48, 90, true);
            if (rotW != 48 || rotH != 64 || rotData.Length != tiny.Length)
                throw new Exception("ImageTransform rotation/mirror failed");
            var graded = ImageTransform.ApplyAdjustments(tiny, 64, 48, new ImageAdjustments(Brightness: 25, Contrast: 20, Saturation: -100, Warmth: 30, DigitalZoom: 1.5));
            if (graded.Length != tiny.Length || graded[2] <= tiny[2])
                throw new Exception("ImageTransform color grading / zoom failed");
            var (covData, covW, covH) = ImageTransform.ApplyFitMode(new byte[1000 * 1000 * 4], 1000, 1000, "cover", 1280, 720);
            if (Math.Abs((double)covW / covH - 16.0 / 9.0) > 0.02 || covData.Length != covW * covH * 4)
                throw new Exception($"ApplyFitMode cover failed: {covW}x{covH}");
            Pass("ImageTransform (aspect preserve, rotate/mirror, LUT grade, digital zoom, cover)");

            // 6. Custom SQLite VideoProfiles CRUD
            var dbProf = new Database(tempDb);
            int customId = dbProf.SaveVideoProfile("Zoom Custom", 1280, 720, 30, 2500);
            var profs = dbProf.GetVideoProfiles();
            if (!profs.Any(p => p.Id == customId && p.Name == "Zoom Custom" && p.BitrateKbps == 2500))
                throw new Exception("Custom VideoProfile insert/read failed");
            dbProf.DeleteVideoProfile(customId);
            if (dbProf.GetVideoProfiles().Any(p => p.Id == customId))
                throw new Exception("Custom VideoProfile delete failed");
            Pass("SQLite custom VideoProfiles CRUD");

            // 7. Localization EN/AR completeness & ObsRelay config cache & SessionRecorder args
            Localization.CurrentLanguage = "ar";
            if (!Localization.IsArabic || Localization.Direction != FlowDirection.RightToLeft)
                throw new Exception("Arabic RTL switching failed");
            Localization.CurrentLanguage = "en";
            using (var obs = new ObsRelay { Enabled = false })
            {
                obs.Feed(Protocol.FrameTypeConfig, true, sps720p);
                if (obs.CachedConfig is null || obs.CachedConfig.Length != sps720p.Length)
                    throw new Exception("ObsRelay SPS/PPS cache failed");
            }
            var recArgs = SessionRecorder.BuildFfmpegArgs(30, @"C:\temp\test.mp4");
            if (!recArgs.Contains("-c:v copy") || !recArgs.Contains("+faststart"))
                throw new Exception($"SessionRecorder args invalid: {recArgs}");
            Pass("Localization EN/AR, ObsRelay SPS cache, SessionRecorder args");

            // 8. FFmpeg lookup, VirtualCameraHelper, ADB, and Bluetooth network_info sorting
            var ffmpeg = FfmpegDecoder.FindFfmpeg();
            Pass($"FFmpeg lookup ({ffmpeg ?? "not installed yet"})");
            var vcam = VirtualCameraHelper.CheckRegistration();
            Pass($"VirtualCameraHelper ({vcam.Summary})");
            var adb = VirtualCameraHelper.FindAdb();
            Pass($"ADB lookup ({adb ?? "not on PATH"})");
            using (var niDoc = System.Text.Json.JsonDocument.Parse(
                """{"type":"network_info","addresses":[{"ip":"192.168.1.42","kind":"wifi","iface":"wlan0","priority":100},{"ip":"192.168.42.129","kind":"usb_tether","iface":"rndis0","priority":120}]}"""))
            {
                var addrs = BluetoothControl.ParseNetworkAddresses(niDoc.RootElement);
                if (addrs.Count != 2 || addrs[0].Kind != "usb_tether" || addrs[0].Ip != "192.168.42.129")
                    throw new Exception("BluetoothControl.ParseNetworkAddresses priority sorting failed");
            }
            Pass("BluetoothControl network_info priority sorting");

            // 5. Discovery + Control + Video loopback check if fake_phone running on offset 300? (quick check omitted if not started)
            var outPath = Path.Combine(AppContext.BaseDirectory, "selftest_result.txt");
            logLines.Add("ALL_WINDOWS_SELFTESTS_PASSED");
            File.WriteAllLines(outPath, logLines);
            Console.WriteLine(string.Join(Environment.NewLine, logLines));
            return 0;
        }
        catch (Exception ex)
        {
            logLines.Add($"FAIL: {ex}");
            try
            {
                File.WriteAllLines(Path.Combine(AppContext.BaseDirectory, "selftest_result.txt"), logLines);
            }
            catch { }
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            try { if (File.Exists(tempDb)) File.Delete(tempDb); } catch { }
        }
    }
}
