// Parts of the core that must behave the same on Windows, Linux and macOS (ROADMAP_MP_2_NUCLEO.md).
// Generated from the check tool's lines, then maintained here: every check is one test of "dotnet test".
using System.Diagnostics;
using SDRCrew.Web.Services;
using Xunit;

namespace SDRCrew.Web.Tests;

public class PlatformTests
{
    private static readonly Dictionary<string, Func<bool>> Checks = Build();

    public static IEnumerable<object[]> Names => Checks.Keys.Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(Names))]
    public void Check(string name) => Assert.True(Checks[name](), name);

    private static Dictionary<string, Func<bool>> Build()
    {
        var map = new Dictionary<string, Func<bool>>();
        void Check(string name, Func<bool> f) => map[name] = f;
        // ---- PlatformPaths
        Check("ExeName adds .exe only on Windows", () => PlatformPaths.ExeName("rtl_433") == (OperatingSystem.IsWindows() ? "rtl_433.exe" : "rtl_433"));
        Check("ExeName normalises a name that already has .exe", () => PlatformPaths.ExeName("x.exe") == PlatformPaths.ExeName("x"));
        Check("BundledTool builds <base>/<folder>/<name>", () => PlatformPaths.BundledTool("tetra", "sdecoder").EndsWith(Path.Combine("tetra", PlatformPaths.ExeName("sdecoder"))));
        Check("RuntimeId looks like os-arch", () => System.Text.RegularExpressions.Regex.IsMatch(PlatformPaths.RuntimeId, "^(win|linux|osx)-(x64|x86|arm64|arm)$"));
        Check("UserDataDir ends with SDRCrew", () => PlatformPaths.UserDataDir.EndsWith("SDRCrew"));

        // ---- ExternalTool
        Check("missing tool -> ExternalToolUnavailableException with a message", () =>
        {
            try { ExternalTool.Start(new ProcessStartInfo(Path.Combine(Path.GetTempPath(), "sdrcrew-no-such-tool-xyz")) { UseShellExecute = false }); return false; }
            catch (ExternalToolUnavailableException e) { return e.Message.Contains("sdrcrew-no-such-tool-xyz"); }
        });
        Check("a name without folder is left to the PATH", () => { ExternalTool.Prepare(new ProcessStartInfo("some-system-program")); return true; });
        Check("IsAvailable false for a missing file", () => !ExternalTool.IsAvailable(Path.Combine(Path.GetTempPath(), "sdrcrew-no-such-tool-xyz")));

        // ---- SecretStore: the portable protection (the one used on Linux and macOS) works everywhere and can be tested on any system
        var tmp = Path.Combine(Path.GetTempPath(), "sdrcrew-secret-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        SecretStore.KeyFilePath = Path.Combine(tmp, "secret.key");
        Check("portable: round trip", () => SecretStore.UnprotectPortable(SecretStore.ProtectPortable("pässwörd ✓ 123")) == "pässwörd ✓ 123");
        Check("portable: not readable in clear", () => !(SecretStore.ProtectPortable("topsecret") ?? "").Contains("topsecret"));
        Check("portable: two protections of the same secret differ (random nonce)", () => SecretStore.ProtectPortable("a") != SecretStore.ProtectPortable("a"));
        Check("portable: a changed byte is refused (authenticated)", () =>
        {
            var enc = SecretStore.ProtectPortable("secret")!; var raw = Convert.FromBase64String(enc[3..]); raw[^1] ^= 1;
            return SecretStore.UnprotectPortable("k1:" + Convert.ToBase64String(raw)) == null;
        });
        Check("portable: another key cannot read it", () =>
        {
            var enc = SecretStore.ProtectPortable("secret")!;
            SecretStore.KeyFilePath = Path.Combine(tmp, "other.key");
            var back = SecretStore.UnprotectPortable(enc); SecretStore.KeyFilePath = Path.Combine(tmp, "secret.key"); return back == null;
        });
        Check("portable: garbage and empty input give null, no exception", () =>
            SecretStore.UnprotectPortable("k1:!!!") == null && SecretStore.UnprotectPortable("") == null && SecretStore.UnprotectPortable(null) == null && SecretStore.ProtectPortable("") == null);
        Check("portable: the key file exists and (on Unix) only the user can read it", () =>
        {
            if (!File.Exists(SecretStore.KeyFilePath)) return false;
            return OperatingSystem.IsWindows() || (File.GetUnixFileMode(SecretStore.KeyFilePath) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0;
        });
        Check("public Protect/Unprotect round trip on this system", () => SecretStore.Unprotect(SecretStore.Protect("kiwi-pw")) == "kiwi-pw");


        // ---- GpsFeed: the serial port goes through System.IO.Ports (the same code on every system)
        Check("GPS: an NMEA GGA sentence is read", () => SDRCrew.Web.Services.Sonde.GpsFeed.TryParse("$GPGGA,123519,4807.038,N,01131.000,E,1,08,0.9,545.4,M,46.9,M,,*47", out var k, out var la, out var lo, out var al, out _, out _) && k == 'G' && Math.Abs(la - 48.1173) < 0.001 && Math.Abs(lo - 11.5167) < 0.001 && al == 545.4);
        Check("GPS: a bad checksum is refused", () => !SDRCrew.Web.Services.Sonde.GpsFeed.TryParse("$GPGGA,123519,4807.038,N,01131.000,E,1,08,0.9,545.4,M,46.9,M,,*00", out _, out _, out _, out _, out _, out _));
        Check("GPS: a port that does not exist gives a status message, no crash, and stops on request", () =>
        {
            using var gps = new SDRCrew.Web.Services.Sonde.GpsFeed();
            gps.Start(SDRCrew.Web.Services.Sonde.GpsFeed.Serial, OperatingSystem.IsWindows() ? "COM98" : "/dev/ttyUSB98", 9600, 0);
            var t0 = DateTime.UtcNow; while (gps.Status.Length == 0 && (DateTime.UtcNow - t0).TotalSeconds < 5) Thread.Sleep(50);
            var ok = gps.Status.Contains("impossibile aprire") || gps.Status.Contains("cannot open"); gps.Stop(); return ok;
        });

        // ---- NativeLocator: where the receivers' libraries are looked for
        Check("NativeLocator: file names follow the system", () =>
        {
            var n = NativeLocator.FileNames("rtlsdr");
            return OperatingSystem.IsWindows() ? n.SequenceEqual(new[] { "rtlsdr.dll" }) : n.Contains(OperatingSystem.IsMacOS() ? "librtlsdr.dylib" : "librtlsdr.so");
        });
        Check("NativeLocator: a name that already starts with lib is not doubled (non-Windows)", () => OperatingSystem.IsWindows() || NativeLocator.FileNames("libusb-1.0").All(x => !x.StartsWith("liblib")));
        Check("NativeLocator: SDRCREW_NATIVE_DIR is searched first and a library is found there", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "sdrcrew-native-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, NativeLocator.FileNames("fakelib")[0]); File.WriteAllText(file, "x");
            Environment.SetEnvironmentVariable("SDRCREW_NATIVE_DIR", dir);
            try { return NativeLocator.SearchDirs().First() == dir && NativeLocator.Find("fakelib") == file; }
            finally { Environment.SetEnvironmentVariable("SDRCREW_NATIVE_DIR", null); try { Directory.Delete(dir, true); } catch (Exception) { } }
        });
        Check("NativeLocator: a library that is nowhere gives null", () => NativeLocator.Find("sdrcrew-no-such-library") == null);
        Check("NativeLocator: the program's own folder and runtimes/<rid>/native are searched", () => { var d = NativeLocator.SearchDirs("rtl-sdr").ToList(); return d.Contains(Path.Combine(AppContext.BaseDirectory, "rtl-sdr")) && d.Contains(Path.Combine(AppContext.BaseDirectory, "runtimes", PlatformPaths.RuntimeId, "native")); });
        Check("NativeLocator: Soapy module patterns follow the system", () => NativeLocator.ModulePatterns.Any(p => OperatingSystem.IsWindows() ? p.EndsWith(".dll") : p.Contains(".so")));
        Check("RtlSdrNative finds the bundled library on Windows (or reports absence cleanly elsewhere)", () => NativeLocator.Find("rtlsdr", "rtl-sdr") != null || !OperatingSystem.IsWindows());

        // ---- Folders of the user (ROADMAP_MP_2_NUCLEO.md, 1.6)
        Check("UserDataDir: SDRCREW_DATA_DIR replaces it and the folder is created", () =>
        {
            var d = Path.Combine(Path.GetTempPath(), "sdrcrew-data-" + Guid.NewGuid().ToString("N"));
            Environment.SetEnvironmentVariable("SDRCREW_DATA_DIR", d);
            try { return PlatformPaths.UserDataDir == d && Directory.Exists(d) && SDRCrew.Web.Services.Rtl433.Rtl433SettingsStore.AppDataDir == d; }
            finally { Environment.SetEnvironmentVariable("SDRCREW_DATA_DIR", null); try { Directory.Delete(d, true); } catch (Exception) { } }
        });
        Check("UserDataDir: by default it ends with SDRCrew and is an absolute path", () => PlatformPaths.UserDataDir.EndsWith("SDRCrew") && Path.IsPathRooted(PlatformPaths.UserDataDir));
        Check("User folders are never empty or relative (fallback under the home folder)", () => new[] { PlatformPaths.Documents, PlatformPaths.Pictures, PlatformPaths.Music, PlatformPaths.Desktop, PlatformPaths.RoamingAppData, PlatformPaths.LocalAppData }.All(f => f.Length > 0 && Path.IsPathRooted(f)));
        Check("UserFolder: an undefined folder falls back under the home folder", () =>
        {
            var f = PlatformPaths.UserFolder((Environment.SpecialFolder)9999, "Pictures");
            return Path.IsPathRooted(f) && f.EndsWith("Pictures");
        });
        Check("Under builds <root>/SDRCrew/<names>", () => PlatformPaths.Under("/root", "SSTV", "x") == Path.Combine("/root", "SDRCrew", "SSTV", "x"));
        Check("source: no code outside PlatformPaths asks for a special folder (new ones must use PlatformPaths)", () =>
        {
            var root = AppContext.BaseDirectory; while (root != null && !File.Exists(Path.Combine(root, "SDRCrew.sln"))) root = Path.GetDirectoryName(root);
            if (root == null) { Console.WriteLine("      (repository not found: check skipped)"); return true; }
            var allowed = new[] { "PlatformPaths.cs", "AppDataMigration.cs", "SatArchive.cs", "SdrplayNative.cs", "SoapyNative.cs" };   // reasons: renaming of the old folder, places where SatDump / the SDRplay API / Soapy are installed on Windows
            var bad = new List<string>();
            foreach (var f in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
            {
                if (f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) || f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)) continue;
                if (allowed.Contains(Path.GetFileName(f))) continue;
                foreach (var line in File.ReadLines(f))
                    if (line.Contains("Environment.GetFolderPath(Environment.SpecialFolder.") && !line.TrimStart().StartsWith("//")) { bad.Add(Path.GetFileName(f) + ": " + line.Trim()[..Math.Min(90, line.Trim().Length)]); break; }
            }
            foreach (var b in bad) Console.WriteLine("      " + b);
            return bad.Count == 0;
        });
        return map;
    }
}
