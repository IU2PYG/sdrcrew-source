using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace SDRCrew.Web.Services.Soapy
{
    // Minimal P/Invoke surface over SoapySDR 0.8 (the C API): enough to list the receivers, open one, set the tuner and read
    // IQ from it. SoapySDR itself drives the real hardware through its modules (airspySupport, HackRFSupport, sdrPlaySupport...),
    // which are loaded from tools\soapysdr\ (bundled) or, failing that, from an installed PothosSDR. See tools/soapysdr/README-soapysdr.txt.
    internal static unsafe class SoapyNative
    {
        private const string Lib = "SoapySDR";
        public const int Rx = 1;
        public const int Timeout = -1, Overflow = -4;

        [StructLayout(LayoutKind.Sequential)]
        public struct Kwargs { public nuint Size; public byte** Keys; public byte** Vals; }

        [StructLayout(LayoutKind.Sequential)]
        public struct Range { public double Minimum, Maximum, Step; }

        private static string? _libDir, _moduleDir;
        public static string? LoadedFrom => _libDir;
        /// <summary>What happened to each module when it was loaded (for the diagnostics).</summary>
        public static readonly List<string> ModuleLog = new();
        private static bool _modulesLoaded;
        private static readonly object ModuleLock = new();

        static SoapyNative()
        {
            NativeResolver.Register(Lib, Load);
        }

        /// <summary>Folders searched for SoapySDR.dll, bundled one first, then an installed PothosSDR.</summary>
        private static IEnumerable<(string Dll, string Modules)> Candidates()
        {
            var bundled = Path.Combine(AppContext.BaseDirectory, "soapysdr");
            yield return (bundled, Path.Combine(bundled, "modules"));
            if (!OperatingSystem.IsWindows())
            {
                // Linux and macOS: the packages of the system (SoapySDR puts its modules in lib/SoapySDR/modules0.8)
                foreach (var d in NativeLocator.SearchDirs().Skip(1)) yield return (d, Path.Combine(d, "SoapySDR", "modules0.8"));
                yield break;
            }
            foreach (var pf in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetEnvironmentVariable("ProgramW6432") ?? "" })
            {
                if (string.IsNullOrEmpty(pf)) continue;
                var root = Path.Combine(pf, "PothosSDR");
                yield return (Path.Combine(root, "bin"), Path.Combine(root, "lib", "SoapySDR", "modules0.8"));
            }
        }

        private static IntPtr Load()
        {
            foreach (var (dll, modules) in Candidates())
            {
                var path = NativeLocator.FileNames("SoapySDR").Select(n => Path.Combine(dll, n)).FirstOrDefault(File.Exists);
                if (path == null) continue;
                // the modules' own libraries (airspy.dll, hackrf.dll, libusb...) are found through PATH on Windows; on Linux and macOS the system loader finds them next to the module or in its standard folders
                if (OperatingSystem.IsWindows())
                {
                    var extra = dll + ";" + modules + ";" + (Environment.GetEnvironmentVariable("SDRPLAY_API_DIR") ?? "");
                    Environment.SetEnvironmentVariable("PATH", extra + Environment.GetEnvironmentVariable("PATH"));
                }
                _libDir = dll; _moduleDir = modules;
                return NativeLibrary.Load(path);
            }
            return IntPtr.Zero;
        }

        public static bool IsAvailable
        {
            get
            {
                try { SoapySDRDevice_lastError(); return true; }
                catch (DllNotFoundException) { return false; }
                catch (EntryPointNotFoundException) { return false; }
            }
        }

        /// <summary>Loads the bundled hardware modules once (the ones that cannot load, e.g. SDRplay without its API, are skipped).</summary>
        public static void EnsureModules()
        {
            lock (ModuleLock)
            {
                if (_modulesLoaded) return;
                _modulesLoaded = true;
                if (_moduleDir == null || !Directory.Exists(_moduleDir)) return;
                // a PothosSDR root is searched by SoapySDR itself; only the bundled layout needs explicit loading
                if (_libDir != null && Directory.Exists(Path.Combine(_libDir, "..", "lib", "SoapySDR"))) return;
                // the user's own modules (SoapyPlutoSDR, SoapyBladeRF, SoapyLMS7, SoapyUHD...): drop the "*Support.dll" files, with the libraries they need, in %APPDATA%\SDRCrew\soapy-modules
                var userDir = Path.Combine(SDRCrew.Web.Services.Rtl433.Rtl433SettingsStore.AppDataDir, "soapy-modules");
                var files = NativeLocator.ModulePatterns.SelectMany(pat => Directory.EnumerateFiles(_moduleDir, pat)).Distinct().ToList();
                if (Directory.Exists(userDir))
                {
                    if (OperatingSystem.IsWindows())
                    {
                        var existing = Environment.GetEnvironmentVariable("PATH") ?? "";
                        if (!existing.Contains(userDir, StringComparison.OrdinalIgnoreCase)) Environment.SetEnvironmentVariable("PATH", userDir + ";" + existing);
                    }
                    files.AddRange(NativeLocator.ModulePatterns.SelectMany(pat => Directory.EnumerateFiles(userDir, pat)));
                }
                foreach (var f in files)
                {
                    try
                    {
                        var err = SoapySDR_loadModule(f);
                        var msg = err == null ? "" : Marshal.PtrToStringAnsi((IntPtr)err) ?? "";
                        ModuleLog.Add(msg.Length == 0 ? $"✔ {Path.GetFileName(f)}" : $"✘ {Path.GetFileName(f)}: {msg}");
                        if (msg.Length > 0) AppLog.Write("Soapy", $"modulo {Path.GetFileName(f)} non caricato: {msg}");
                    }
                    catch (Exception ex) { AppLog.Write("Soapy", $"modulo {Path.GetFileName(f)}: {ex.Message}"); }
                }
            }
        }

        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern byte* SoapySDR_loadModule(string path);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern void SoapySDR_free(void* ptr);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern byte* SoapySDRDevice_lastError();
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern Kwargs* SoapySDRDevice_enumerate(Kwargs* args, nuint* length);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern void SoapySDRKwargsList_clear(Kwargs* args, nuint length);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern byte* SoapySDRKwargs_toString(Kwargs* args);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr SoapySDRDevice_makeStrArgs(string args);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int SoapySDRDevice_unmake(IntPtr dev);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern Range* SoapySDRDevice_getSampleRateRange(IntPtr dev, int dir, nuint ch, nuint* length);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int SoapySDRDevice_setSampleRate(IntPtr dev, int dir, nuint ch, double rate);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int SoapySDRDevice_setFrequency(IntPtr dev, int dir, nuint ch, double freq, Kwargs* args);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SoapySDRDevice_hasGainMode(IntPtr dev, int dir, nuint ch);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int SoapySDRDevice_setGainMode(IntPtr dev, int dir, nuint ch, [MarshalAs(UnmanagedType.I1)] bool automatic);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int SoapySDRDevice_setGain(IntPtr dev, int dir, nuint ch, double value);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern Range SoapySDRDevice_getGainRange(IntPtr dev, int dir, nuint ch);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern byte** SoapySDRDevice_listGains(IntPtr dev, int dir, nuint ch, nuint* length);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern void SoapySDRStrings_clear(byte*** elems, nuint length);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int SoapySDRDevice_setGainElement(IntPtr dev, int dir, nuint ch, string name, double value);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern Range SoapySDRDevice_getGainElementRange(IntPtr dev, int dir, nuint ch, string name);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int SoapySDRDevice_writeSetting(IntPtr dev, string key, string value);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool SoapySDRDevice_hasFrequencyCorrection(IntPtr dev, int dir, nuint ch);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int SoapySDRDevice_setFrequencyCorrection(IntPtr dev, int dir, nuint ch, double ppm);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr SoapySDRDevice_setupStream(IntPtr dev, int dir, string format, nuint* channels, nuint numChans, Kwargs* args);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int SoapySDRDevice_activateStream(IntPtr dev, IntPtr stream, int flags, long timeNs, nuint numElems);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int SoapySDRDevice_deactivateStream(IntPtr dev, IntPtr stream, int flags, long timeNs);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int SoapySDRDevice_closeStream(IntPtr dev, IntPtr stream);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern nuint SoapySDRDevice_getStreamMTU(IntPtr dev, IntPtr stream);
        [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int SoapySDRDevice_readStream(IntPtr dev, IntPtr stream, void** buffs, nuint numElems, int* flags, long* timeNs, long timeoutUs);

        public static string LastError()
        {
            try { var p = SoapySDRDevice_lastError(); return p == null ? "" : Marshal.PtrToStringAnsi((IntPtr)p) ?? ""; }
            catch { return ""; }
        }

        public static string KwargsToString(Kwargs* kw)
        {
            var p = SoapySDRKwargs_toString(kw);
            if (p == null) return "";
            try { return Marshal.PtrToStringAnsi((IntPtr)p) ?? ""; }
            finally { try { SoapySDR_free(p); } catch { } }
        }

        public static string KwargsGet(Kwargs* kw, string key)
        {
            for (nuint i = 0; i < kw->Size; i++)
                if (Marshal.PtrToStringAnsi((IntPtr)kw->Keys[i]) == key) return Marshal.PtrToStringAnsi((IntPtr)kw->Vals[i]) ?? "";
            return "";
        }
    }
}
