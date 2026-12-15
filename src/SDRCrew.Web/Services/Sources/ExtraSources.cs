using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Sources
{
    public enum ExtraKind { NetworkRtlTcp, IqFile, NetworkSpyServer }

    /// <summary>A source of IQ that is not a dongle plugged in here: an rtl_tcp server on the network, or a recording.</summary>
    public sealed class ExtraSource
    {
        public ExtraKind Kind { get; set; }
        public string Name { get; set; } = "";
        // network
        public string Host { get; set; } = "";
        public int Port { get; set; } = 1234;
        // file
        public string Path { get; set; } = "";
        /// <summary>cu8, cs8, cs16, cf32 (interleaved I, Q).</summary>
        public string Format { get; set; } = "cu8";
        public double SampleRate { get; set; } = 2_048_000;
        public double CenterMHz { get; set; } = 100;
        public bool Loop { get; set; } = true;
    }

    public sealed class ExtraSourcesSettings
    {
        public List<ExtraSource> Sources { get; set; } = new();
        /// <summary>Full path of the Perseus ExtIO plug-in (ExtIO_Perseus.dll), empty = no Perseus.</summary>
        public string PerseusExtioPath { get; set; } = "";
        /// <summary>The Perseus plug-in delivers I and Q the other way round: the spectrum is mirrored.</summary>
        public bool PerseusSwapIq { get; set; }
        /// <summary>Minutes of raw signal the dongle hub keeps to save later (0 = off).</summary>
        public int TimeMachineMinutes { get; set; }
    }

    /// <summary>
    /// Index ranges: 60-69 recordings (files), 70-79 rtl_tcp servers on the network, 80 the Perseus (through its ExtIO plug-in).
    /// They are served by the hub like any dongle, so every tab can use them.
    /// </summary>
    public static class ExtraSources
    {
        public const int FileBase = 60, NetworkBase = 70, PerseusIndex = 80, Last = 89;
        private static readonly string PathOf = System.IO.Path.Combine(Rtl433SettingsStore.AppDataDir, "extra_sources.json");
        private static readonly object Lock = new();
        private static ExtraSourcesSettings? _cached;

        public static bool IsExtraIndex(int index) => index >= FileBase && index <= Last;
        public static bool IsFile(int index) => index >= FileBase && index < NetworkBase;
        public static bool IsNetwork(int index) => index >= NetworkBase && index < PerseusIndex;
        public static bool IsPerseus(int index) => index == PerseusIndex;

        public static ExtraSourcesSettings Load()
        {
            lock (Lock)
            {
                if (_cached != null) return _cached;
                try { if (File.Exists(PathOf)) _cached = JsonSerializer.Deserialize<ExtraSourcesSettings>(File.ReadAllText(PathOf)); } catch { }
                return _cached ??= new ExtraSourcesSettings();
            }
        }

        public static void Save(ExtraSourcesSettings s)
        {
            lock (Lock)
            {
                _cached = s;
                try { File.WriteAllText(PathOf, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true })); } catch { }
            }
        }

        public static IEnumerable<(int Index, ExtraSource Source)> All()
        {
            var s = Load();
            var files = s.Sources.Where(x => x.Kind == ExtraKind.IqFile).Take(NetworkBase - FileBase).ToList();
            var net = s.Sources.Where(x => x.Kind == ExtraKind.NetworkRtlTcp || x.Kind == ExtraKind.NetworkSpyServer).Take(PerseusIndex - NetworkBase).ToList();
            for (var i = 0; i < files.Count; i++) yield return (FileBase + i, files[i]);
            for (var i = 0; i < net.Count; i++) yield return (NetworkBase + i, net[i]);
        }

        /// <summary>Does an rtl_tcp server answer at host:port? Null if it does, else why not.</summary>
        public static async System.Threading.Tasks.Task<string?> ProbeNetworkAsync(string host, int port, bool spyServer = false)
        {
            try
            {
                if (spyServer) { using var sp = await SpyServerIqServer.OpenAsync(host, port, "test"); LastProbe = sp.Description; return null; }
                using var s = await RemoteRtlServer.OpenAsync(host, port, "test"); LastProbe = ""; return null;
            }
            catch (Exception ex) { return ex.Message; }
        }

        /// <summary>What the last successful probe saw (a SpyServer's device and range), for the status line.</summary>
        public static string LastProbe { get; private set; } = "";

        public static ExtraSource? Get(int index) => All().Where(x => x.Index == index).Select(x => x.Source).FirstOrDefault();

        public static string NameOf(int index)
        {
            if (IsPerseus(index)) return "Perseus";
            var s = Get(index);
            if (s == null) return "?";
            return s.Kind == ExtraKind.NetworkRtlTcp ? Loc.T($"Rete: {s.Name} ({s.Host}:{s.Port})", $"Network: {s.Name} ({s.Host}:{s.Port})") : s.Kind == ExtraKind.NetworkSpyServer ? $"SpyServer: {s.Name} ({s.Host}:{s.Port})" : Loc.T($"File: {s.Name}", $"File: {s.Name}");
        }

        /// <summary>Does this look like a file source whose rate and centre frequency can be read from a SigMF .sigmf-meta?</summary>
        public static ExtraSource? FromSigMf(string metaPath)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
                var root = doc.RootElement;
                var g = root.GetProperty("global");
                var datatype = g.TryGetProperty("core:datatype", out var dt) ? dt.GetString() ?? "" : "";
                var rate = g.GetProperty("core:sample_rate").GetDouble();
                var fmt = datatype switch { "cu8" => "cu8", "ci8" => "cs8", "ci16_le" => "cs16", "cf32_le" => "cf32", _ => "" };
                if (fmt.Length == 0) return null;
                double freq = 0;
                if (root.TryGetProperty("captures", out var caps) && caps.GetArrayLength() > 0 && caps[0].TryGetProperty("core:frequency", out var fq)) freq = fq.GetDouble();
                var data = metaPath.EndsWith(".sigmf-meta", StringComparison.OrdinalIgnoreCase) ? metaPath[..^".sigmf-meta".Length] + ".sigmf-data" : metaPath;
                return new ExtraSource { Kind = ExtraKind.IqFile, Name = System.IO.Path.GetFileNameWithoutExtension(data), Path = data, Format = fmt, SampleRate = rate, CenterMHz = freq / 1e6 };
            }
            catch { return null; }
        }
    }
}
