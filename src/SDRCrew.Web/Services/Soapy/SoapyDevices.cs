using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Soapy
{
    /// <summary>One receiver (Airspy, HackRF, SDRplay...) found through SoapySDR.</summary>
    internal sealed record SoapyDeviceInfo(int Index, string Driver, string Label, string Args);

    /// <summary>
    /// Finds the receivers that SoapySDR can drive and gives each a stable index (100, 101...) that the rest of the app uses like the
    /// index of an RTL-SDR dongle (the RTL-SDRs keep 0, 1...). Only the drivers listed here are offered: the RTL-SDR is handled by
    /// its own, better tested path.
    /// </summary>
    internal static class SoapyDevices
    {
        public const int IndexBase = 100;
        // SDRCREW_SOAPY_DRIVERS=rtlsdr (comma separated) adds drivers for testing: an RTL-SDR through SoapySDR exercises the same code as the other receivers
        // Every SoapySDR driver that finds a receiver is offered (bladeRF, LimeSDR, ADALM-Pluto, UHD/USRP, SoapyRemote... when their module is there),
        // except the RTL-SDR (it has its own, better tested path, unless SDRCREW_SOAPY_DRIVERS=rtlsdr is set for testing) and the ones that are no radio.
        // (sdrplay: the SoapySDR module of 2021 reads the SDRplay API 3.15 with the wrong structures; the RSPs are driven by Sdrplay/SdrplayServer)
        private static readonly string[] Excluded = new[] { "audio", "null", "rtlsdr", "sdrplay" };
        private static string? _lastSdrplayProblem;
        private static readonly string[] ForceInclude = (Environment.GetEnvironmentVariable("SDRCREW_SOAPY_DRIVERS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        private static bool Offered(string driver) => driver.Length > 0 && (ForceInclude.Contains(driver) || !Excluded.Contains(driver));

        private static readonly object Lock = new();
        private static readonly Dictionary<string, int> IndexByKey = new();
        private static readonly Dictionary<int, SoapyDeviceInfo> Known = new();
        private static DateTime _lastScan = DateTime.MinValue;

        public static bool IsSoapyIndex(int index) => index >= IndexBase;

        /// <summary>Entries 90-93 of the dongle lists stand for a receiver type that is not connected: they can be picked (like in other SDR programs) and say why it cannot start.</summary>
        public static readonly (int Index, string Driver, string Name)[] Types =
        {
            (90, "airspy", "Airspy"), (91, "airspyhf", "Airspy HF+"), (92, "hackrf", "HackRF"), (93, "sdrplay", "SDRplay RSP"),
        };

        public static bool IsPlaceholder(int index) => index >= 90 && index < IndexBase;
        public static string PlaceholderName(int index) => Types.FirstOrDefault(t => t.Index == index).Name ?? "?";

        /// <summary>The types with nothing of that kind connected, as dongle list entries (empty if SoapySDR is not there at all).</summary>
        public static List<(int Index, string Name)> NotConnected(IEnumerable<SoapyDeviceInfo> present)
        {
            var res = new List<(int, string)>();
            var soapyOk = SoapyNative.IsAvailable;
            foreach (var t in Types)
                if ((soapyOk || t.Driver == "sdrplay") && !present.Any(p => p.Driver == t.Driver))
                    res.Add((t.Index, t.Name + Loc.T("  (non collegato)", "  (not connected)")));
            return res;
        }

        public static string? ArgsFor(int index)
        {
            lock (Lock) { if (Known.TryGetValue(index, out var d)) return d.Args; }
            Enumerate(null);
            lock (Lock) { return Known.TryGetValue(index, out var d) ? d.Args : null; }
        }

        /// <summary>Every receiver SoapySDR finds, whatever its driver ("driver · label"): for the diagnostics.</summary>
        public static unsafe List<string> EnumerateAll()
        {
            var res = new List<string>();
            if (!SoapyNative.IsAvailable) return res;
            SoapyNative.EnsureModules();
            nuint n = 0;
            var list = SoapyNative.SoapySDRDevice_enumerate(null, &n);
            for (nuint i = 0; i < n; i++)
            {
                var kw = list + i;
                res.Add(SoapyNative.KwargsGet(kw, "driver") + " · " + SoapyNative.KwargsGet(kw, "label"));
            }
            SoapyNative.SoapySDRKwargsList_clear(list, n);
            return res;
        }

        public static string? DriverFor(int index) { lock (Lock) { return Known.TryGetValue(index, out var d) ? d.Driver : null; } }

        public static string? LabelFor(int index) { lock (Lock) { return Known.TryGetValue(index, out var d) ? d.Label : null; } }

        /// <summary>The receivers present now. <paramref name="busy"/>: indices a module holds open - they cannot be probed and are reported from memory.</summary>
        public static unsafe List<SoapyDeviceInfo> Enumerate(IReadOnlySet<int>? busy)
        {
            var result = new List<SoapyDeviceInfo>();
            var soapyOk = SoapyNative.IsAvailable;
            try
            {
                if (soapyOk) SoapyNative.EnsureModules();
                // a scan opens the devices for a moment: not more than once every few seconds, and not while one of them is in use
                var recent = (DateTime.UtcNow - _lastScan).TotalSeconds < 5;
                var inUse = busy != null && busy.Any(IsSoapyIndex);
                if (!recent && !inUse)
                {
                    _lastScan = DateTime.UtcNow;
                    var found = new List<(string Driver, string Label, string Args)>();
                    if (soapyOk)
                    {
                        nuint n = 0;
                        var list = SoapyNative.SoapySDRDevice_enumerate(null, &n);
                        for (nuint i = 0; i < n; i++)
                        {
                            var kw = list + i;
                            var driver = SoapyNative.KwargsGet(kw, "driver");
                            if (!Offered(driver)) continue;
                            var label = SoapyNative.KwargsGet(kw, "label");
                            var serial = SoapyNative.KwargsGet(kw, "serial");
                            if (label.Length == 0) label = driver + (serial.Length > 0 ? " " + serial : "");
                            // the arguments that identify this very receiver
                            var args = "driver=" + driver + (serial.Length > 0 ? ",serial=" + serial : "");
                            found.Add((driver, label, args));
                        }
                        SoapyNative.SoapySDRKwargsList_clear(list, n);
                    }
                    // the SDRplay RSPs go through the SDRplay API directly (not through a SoapySDR module)
                    string? sdrplayProblem;
                    foreach (var (serial, model) in Sdrplay.SdrplayNative.List(out sdrplayProblem))
                    {
                        Sdrplay.SdrplayOptions.NoteModel(Sdrplay.SdrplayNative.HwVerOf(model));
                        found.Add(("sdrplay", "SDRplay " + model + " " + serial, "driver=sdrplay,serial=" + serial));
                    }
                    if (sdrplayProblem != null && sdrplayProblem != _lastSdrplayProblem) { _lastSdrplayProblem = sdrplayProblem; AppLog.Write("SDRplay", sdrplayProblem); }
                    lock (Lock)
                    {
                        foreach (var f in found.OrderBy(x => x.Driver).ThenBy(x => x.Args, StringComparer.Ordinal))
                        {
                            if (!IndexByKey.TryGetValue(f.Args, out var idx)) { idx = IndexBase + IndexByKey.Count; IndexByKey[f.Args] = idx; }
                            Known[idx] = new SoapyDeviceInfo(idx, f.Driver, f.Label, f.Args);
                        }
                        // the ones that were not seen are gone, unless something has them open
                        var seen = found.Select(f => IndexByKey[f.Args]).ToHashSet();
                        result.AddRange(Known.Values.Where(d => seen.Contains(d.Index) || (busy?.Contains(d.Index) ?? false)));
                    }
                    return result.OrderBy(d => d.Index).ToList();
                }
                lock (Lock) { result.AddRange(Known.Values); }
            }
            catch (Exception ex) { AppLog.Write("Soapy", "elenco dispositivi: " + ex.Message); }
            return result.OrderBy(d => d.Index).ToList();
        }
    }
}
