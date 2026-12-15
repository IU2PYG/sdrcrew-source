using System;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// Names and places that depend on the operating system, in one spot: the ".exe" suffix exists only on Windows, and the user's data
    /// folder is where each system keeps it. Everything that built a path to a bundled program by hand ("...\foo.exe") goes through here, so the
    /// same code works on Windows, Linux and macOS (see ROADMAP_MP_2_NUCLEO.md).
    /// </summary>
    public static class PlatformPaths
    {
        /// <summary>"rtl_433" -> "rtl_433.exe" on Windows, "rtl_433" elsewhere. A name that already ends in ".exe" is normalised the same way.</summary>
        public static string ExeName(string name)
        {
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            return OperatingSystem.IsWindows() ? name + ".exe" : name;
        }

        /// <summary>A bundled program: <c>&lt;program folder&gt;/&lt;subfolder&gt;/&lt;name&gt;[.exe]</c>.</summary>
        public static string BundledTool(string subfolder, string name) => Path.Combine(AppContext.BaseDirectory, subfolder, ExeName(name));

        /// <summary>The same inside a folder that is already known.</summary>
        public static string ToolIn(string folder, string name) => Path.Combine(folder, ExeName(name));

        /// <summary>
        /// A folder of the user, or a sensible place when the system does not define it: on Linux and macOS (servers, minimal installations)
        /// <c>GetFolderPath</c> can return an empty string for Pictures, Music or Desktop, and <c>Path.Combine("", "SDRCrew")</c> would then be a
        /// folder relative to wherever the program was started. The fallback is a folder of the home directory.
        /// </summary>
        public static string UserFolder(Environment.SpecialFolder folder, params string[] fallbackUnderHome)
        {
            string path;
            try { path = Environment.GetFolderPath(folder); } catch (Exception) { path = ""; }
            if (!string.IsNullOrWhiteSpace(path)) return path;
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home)) home = Environment.GetEnvironmentVariable("HOME") ?? Path.GetTempPath();
            return fallbackUnderHome.Length == 0 ? home : Path.Combine(new[] { home }.Concat(fallbackUnderHome).ToArray());
        }

        public static string Documents => UserFolder(Environment.SpecialFolder.MyDocuments, "Documents");
        public static string Pictures => UserFolder(Environment.SpecialFolder.MyPictures, "Pictures");
        public static string Music => UserFolder(Environment.SpecialFolder.MyMusic, "Music");
        public static string Desktop => UserFolder(Environment.SpecialFolder.Desktop, "Desktop");
        /// <summary>Roaming settings (Windows: %APPDATA%, Linux: ~/.config, macOS: ~/Library/Application Support).</summary>
        public static string RoamingAppData => UserFolder(Environment.SpecialFolder.ApplicationData, ".config");
        /// <summary>Caches and big local files (Windows: %LOCALAPPDATA%, Linux: ~/.local/share, macOS: ~/.local/share).</summary>
        public static string LocalAppData => UserFolder(Environment.SpecialFolder.LocalApplicationData, ".local", "share");

        /// <summary>
        /// Where the program keeps the user's data (Windows: %APPDATA%\SDRCrew, Linux: ~/.config/SDRCrew, macOS: ~/Library/Application Support/SDRCrew).
        /// The environment variable SDRCREW_DATA_DIR replaces it (tests and tools use a folder of their own). The folder is created when asked for.
        /// </summary>
        public static string UserDataDir
        {
            get
            {
                var dir = Environment.GetEnvironmentVariable("SDRCREW_DATA_DIR") is { Length: > 0 } custom ? custom : Path.Combine(RoamingAppData, "SDRCrew");
                try { Directory.CreateDirectory(dir); } catch (Exception) { /* a read-only place: the first write will say so */ }
                return dir;
            }
        }

        /// <summary>A subfolder of the user's folder of this program ("SDRCrew"), created when asked for: <c>Under(Pictures, "SSTV")</c>.</summary>
        public static string Under(string root, params string[] names) => Path.Combine(new[] { root, "SDRCrew" }.Concat(names).ToArray());

        /// <summary>The name of the platform folder for native libraries and tools: "win-x64", "linux-arm64", "osx-arm64"…</summary>
        public static string RuntimeId
        {
            get
            {
                var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
                var arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
                {
                    System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
                    System.Runtime.InteropServices.Architecture.Arm => "arm",
                    System.Runtime.InteropServices.Architecture.X86 => "x86",
                    _ => "x64",
                };
                return os + "-" + arch;
            }
        }
    }
}
