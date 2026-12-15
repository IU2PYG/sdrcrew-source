using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// Finds the native libraries of the receivers (librtlsdr, SoapySDR, the SDRplay API) on Windows, Linux and macOS: the file names change
    /// with the system (rtlsdr.dll, librtlsdr.so, librtlsdr.dylib) and so do the places where they live (next to the program, in the folder of
    /// the right system and architecture, in the system's library folders, in Homebrew's). The environment variable SDRCREW_NATIVE_DIR is
    /// searched first, so a user or a test can point to a library by hand. See ROADMAP_MP_2_NUCLEO.md, 1.5.
    /// </summary>
    public static class NativeLocator
    {
        /// <summary>The file names a library can have on this system: "rtlsdr" -> rtlsdr.dll | librtlsdr.so, librtlsdr.so.0, … | librtlsdr.dylib.</summary>
        public static IReadOnlyList<string> FileNames(string baseName)
        {
            if (OperatingSystem.IsWindows()) return new[] { baseName + ".dll" };
            var lib = baseName.StartsWith("lib", StringComparison.OrdinalIgnoreCase) ? baseName : "lib" + baseName;
            // Linux libraries are often installed with a version number (librtlsdr.so.0, libSoapySDR.so.0.8)
            if (OperatingSystem.IsMacOS()) return new[] { lib + ".dylib", lib + ".so" };
            return new[] { lib + ".so", lib + ".so.0", lib + ".so.2", lib + ".so.0.8" };
        }

        /// <summary>The pattern of the Soapy hardware-module files on this system.</summary>
        public static string[] ModulePatterns => OperatingSystem.IsWindows() ? new[] { "*Support.dll" } : new[] { "lib*Support.so", "*Support.so", "lib*Support.dylib" };

        /// <summary>The folders searched, in order. <paramref name="bundledSubfolders"/> are folders of the program's own directory (for example "soapysdr").</summary>
        public static IEnumerable<string> SearchDirs(params string[] bundledSubfolders)
        {
            var env = Environment.GetEnvironmentVariable("SDRCREW_NATIVE_DIR");
            if (!string.IsNullOrWhiteSpace(env)) foreach (var d in env.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)) yield return d;
            foreach (var sub in bundledSubfolders) yield return Path.Combine(AppContext.BaseDirectory, sub);
            // the standard place of the .NET packages: runtimes/<rid>/native next to the program
            yield return Path.Combine(AppContext.BaseDirectory, "runtimes", PlatformPaths.RuntimeId, "native");
            yield return AppContext.BaseDirectory;
            if (OperatingSystem.IsLinux())
            {
                var arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "aarch64-linux-gnu" : "x86_64-linux-gnu";
                foreach (var d in new[] { "/usr/local/lib", "/usr/lib/" + arch, "/lib/" + arch, "/usr/lib", "/usr/lib64", "/usr/local/lib64" }) yield return d;
            }
            else if (OperatingSystem.IsMacOS())
            {
                foreach (var d in new[] { "/opt/homebrew/lib", "/usr/local/lib", "/opt/local/lib", "/usr/lib" }) yield return d;   // Homebrew (Apple Silicon, Intel), MacPorts
            }
        }

        /// <summary>The full path of a library, or null. The system's own loader is not asked here: this is for libraries we want to find on purpose.</summary>
        public static string? Find(string baseName, params string[] bundledSubfolders)
        {
            var names = FileNames(baseName);
            foreach (var dir in SearchDirs(bundledSubfolders))
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var n in names) { var p = Path.Combine(dir, n); if (File.Exists(p)) return p; }
            }
            return null;
        }

        /// <summary>For a variable such as PATH (Windows) or LD_LIBRARY_PATH (Linux): the separator of this system.</summary>
        public static char ListSeparator => Path.PathSeparator;
    }
}
