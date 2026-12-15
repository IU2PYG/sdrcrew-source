using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// Facts about the computer and the load of the program, for the "Diagnostics" window: what to ask a user who says
    /// "it stutters". Works on Windows, Linux and macOS. It reads NO personal data: no user or computer name, no position,
    /// no keys, no frequencies.
    /// </summary>
    public static class SystemDiagnostics
    {
        public static string CpuName()
        {
            try
            {
                if (OperatingSystem.IsWindows()) return WindowsCpuName();
                if (OperatingSystem.IsLinux() && File.Exists("/proc/cpuinfo"))
                    return File.ReadLines("/proc/cpuinfo").Where(l => l.StartsWith("model name", StringComparison.Ordinal)).Select(l => l[(l.IndexOf(':') + 1)..].Trim()).FirstOrDefault() ?? "?";
                if (OperatingSystem.IsMacOS()) return RunQuick("sysctl", "-n machdep.cpu.brand_string") ?? "?";
            }
            catch (Exception) { }
            return "?";
        }

        [SupportedOSPlatform("windows")]
        private static string WindowsCpuName() => Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null)?.ToString()?.Trim() ?? "?";

        /// <summary>The video cards the system knows (Windows: from the display-adapter class of the registry).</summary>
        public static IReadOnlyList<string> GpuNames()
        {
            var list = new List<string>();
            try
            {
                if (OperatingSystem.IsWindows()) list.AddRange(WindowsGpus());
                else if (OperatingSystem.IsLinux()) { var s = RunQuick("sh", "-c \"lspci 2>/dev/null | grep -iE 'vga|3d|display'\""); if (!string.IsNullOrWhiteSpace(s)) list.AddRange(s.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim())); }
                else if (OperatingSystem.IsMacOS()) { var s = RunQuick("sh", "-c \"system_profiler SPDisplaysDataType 2>/dev/null | grep 'Chipset Model'\""); if (!string.IsNullOrWhiteSpace(s)) list.AddRange(s.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim())); }
            }
            catch (Exception) { }
            return list;
        }

        [SupportedOSPlatform("windows")]
        private static IEnumerable<string> WindowsGpus()
        {
            var names = new List<string>();
            using var cls = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls == null) return names;
            foreach (var sub in cls.GetSubKeyNames().Where(n => n.Length == 4 && n.All(char.IsDigit)))
            {
                using var k = cls.OpenSubKey(sub); var d = k?.GetValue("DriverDesc")?.ToString(); if (!string.IsNullOrWhiteSpace(d)) names.Add(d.Trim());
            }
            return names;
        }

        private static string? RunQuick(string file, string args)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true });
                if (p == null) return null; var s = p.StandardOutput.ReadToEnd(); if (!p.WaitForExit(3000)) { try { p.Kill(); } catch (Exception) { } return null; } return s.Trim();
            }
            catch (Exception) { return null; }
        }

        public static string FormatBytes(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):0.0} GB" : $"{b / (double)(1L << 20):0} MB";

        /// <summary>Static facts: system, processor, memory, video card, program version.</summary>
        public static string Basic(string version)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"SDRCrew            {version}");
            sb.AppendLine($"Sistema            {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture}), processo {(Environment.Is64BitProcess ? "64" : "32")} bit");
            sb.AppendLine($"Processore         {CpuName()}");
            sb.AppendLine($"Nuclei logici      {Environment.ProcessorCount}");
            sb.AppendLine($"Memoria (RAM)      {FormatBytes(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes)}");
            var gpus = GpuNames();
            sb.AppendLine($"Scheda video       {(gpus.Count == 0 ? "?" : string.Join(" | ", gpus))}");
            sb.AppendLine($".NET               {RuntimeInformation.FrameworkDescription}");
            return sb.ToString();
        }

        /// <summary>The program's own load over a short time: how much of one core and of the whole processor it uses, and its memory.</summary>
        public static async Task<string> LoadAsync(int milliseconds = 4000)
        {
            var p = Process.GetCurrentProcess();
            p.Refresh(); var cpu0 = p.TotalProcessorTime; var t0 = Stopwatch.GetTimestamp(); var gc0 = GC.CollectionCount(0); var gc2 = GC.CollectionCount(2); var pause0 = GC.GetTotalPauseDuration();
            await Task.Delay(milliseconds);
            p.Refresh(); var cpu1 = p.TotalProcessorTime; var secs = Stopwatch.GetElapsedTime(t0).TotalSeconds;
            var oneCore = (cpu1 - cpu0).TotalSeconds / secs * 100; var whole = oneCore / Environment.ProcessorCount;
            var pauses = (GC.GetTotalPauseDuration() - pause0).TotalMilliseconds;
            var sb = new StringBuilder();
            sb.AppendLine($"Carico del programma (misurato su {secs:0.0} s)");
            sb.AppendLine($"  Processore       {oneCore:0}% di un nucleo ({whole:0}% di tutto il processore)");
            sb.AppendLine($"  Memoria          {FormatBytes(p.WorkingSet64)} in uso, {FormatBytes(p.PrivateMemorySize64)} privata");
            sb.AppendLine($"  Thread           {p.Threads.Count}");
            sb.AppendLine($"  Pulizie memoria  {GC.CollectionCount(0) - gc0} (di cui complete {GC.CollectionCount(2) - gc2}), pause totali {pauses:0} ms");
            sb.AppendLine($"  In esecuzione da {(DateTime.Now - p.StartTime):d\\ hh\\:mm\\:ss}");
            return sb.ToString();
        }
    }
}
