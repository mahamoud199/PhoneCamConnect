using System.IO;
using System.Reflection;

namespace PhoneCamConnect.Services;

/// Extracts bundled tools (ffmpeg.exe and DirectShow virtual camera filter DLLs)
/// from embedded assembly resources when running as a standalone single-file EXE.
public static class EmbeddedAssets
{
    private static readonly string AppDataRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PhoneCamConnect");

    public static string ExtractedFfmpegPath => Path.Combine(AppDataRoot, "bin", "ffmpeg.exe");
    public static string ExtractedDirectShowDir => Path.Combine(AppDataRoot, "directshow");

    private static readonly (string ResourceName, string RelativePath)[] Assets =
    {
        ("PhoneCamConnect.Assets.ffmpeg.exe", Path.Combine("bin", "ffmpeg.exe")),
        ("PhoneCamConnect.Assets.PhoneCamConnectFilter.x64.dll", Path.Combine("directshow", "x64", "PhoneCamConnectFilter.dll")),
        ("PhoneCamConnect.Assets.PhoneCamConnectFilter.x86.dll", Path.Combine("directshow", "x86", "PhoneCamConnectFilter.dll")),
        ("PhoneCamConnect.Assets.register_camera.bat", Path.Combine("directshow", "register_camera.bat")),
        ("PhoneCamConnect.Assets.unregister_camera.bat", Path.Combine("directshow", "unregister_camera.bat")),
    };

    private static readonly object ExtractLock = new();

    public static bool HasBundledResources
    {
        get
        {
            var names = Assembly.GetExecutingAssembly().GetManifestResourceNames();
            return names.Contains("PhoneCamConnect.Assets.ffmpeg.exe");
        }
    }

    public static void EnsureExtracted()
    {
        lock (ExtractLock)
        {
            var asm = Assembly.GetExecutingAssembly();
            var available = asm.GetManifestResourceNames();

            foreach (var (resName, relPath) in Assets)
            {
                if (!available.Contains(resName)) continue;
                var target = Path.Combine(AppDataRoot, relPath);
                try
                {
                    using var stream = asm.GetManifestResourceStream(resName);
                    if (stream is null) continue;

                    if (File.Exists(target) && new FileInfo(target).Length == stream.Length)
                        continue;

                    var dir = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                    var tmp = target + ".tmp";
                    using (var fs = File.Create(tmp))
                    {
                        stream.CopyTo(fs);
                    }
                    File.Move(tmp, target, overwrite: true);
                }
                catch
                {
                    // Non-fatal: e.g. DLL currently loaded by another app; keep existing copy.
                }
            }
        }
    }
}
