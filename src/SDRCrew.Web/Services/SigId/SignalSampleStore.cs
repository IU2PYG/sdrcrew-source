using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.SigId
{
    /// <summary>
    /// The user's own collection of labelled signals: 5 s of raw IQ (unsigned 8-bit, 2.048 MS/s, .cu8) plus a .json with the label, frequency and what was measured.
    /// Everything stays in %AppData%\SDRCrew\sigid-samples; nothing is sent anywhere. It is the test set the identification can be checked against.
    /// </summary>
    public static class SignalSampleStore
    {
        public static string? FolderOverride { get; set; }   // tests
        public static string Folder => FolderOverride ?? Path.Combine(Rtl433SettingsStore.AppDataDir, "sigid-samples");

        public sealed record Sample(string Name, string Label, long FrequencyHz, long CenterHz, DateTime UtcTime, SignalMeasurement? Measurement);

        /// <summary>Collects raw IQ blocks until <paramref name="seconds"/> of signal are held, then writes the pair of files.</summary>
        public sealed class Recorder
        {
            private readonly MemoryStream _buf = new();
            private readonly int _bytesWanted;
            public Recorder(double seconds) { _bytesWanted = (int)(seconds * SpectrumEngine.CaptureSampleRateHz) * 2; }
            public bool Full { get { lock (_buf) return _buf.Length >= _bytesWanted; } }
            public double Progress { get { lock (_buf) return Math.Min(1.0, _buf.Length / (double)_bytesWanted); } }
            public void Add(byte[] iq, int samples)
            {
                lock (_buf)
                {
                    var room = _bytesWanted - (int)_buf.Length;
                    if (room > 0) _buf.Write(iq, 0, Math.Min(samples * 2, room));
                }
            }
            public byte[] Bytes() { lock (_buf) return _buf.ToArray(); }
        }

        public static string Save(string label, long frequencyHz, long centerHz, byte[] iq, SignalMeasurement? m)
        {
            Directory.CreateDirectory(Folder);
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var safe = new string(label.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
            var name = $"{stamp}-{(safe.Length > 0 ? safe[..Math.Min(safe.Length, 30)] : "segnale")}";
            File.WriteAllBytes(Path.Combine(Folder, name + ".cu8"), iq);
            var meta = new
            {
                label, frequencyHz, centerHz, sampleRateHz = SpectrumEngine.CaptureSampleRateHz, format = "cu8", utc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                measured = m == null ? null : new
                {
                    snrDb = m.SnrDb, bandwidth99Hz = m.Bandwidth99Hz, bandwidth20dBHz = m.Bandwidth20dBHz, shape = m.Shape,
                    modulation = m.Traits?.ModulationKey, baudHz = m.Traits?.BaudHz, periodSec = m.Traits?.PeriodSec,
                },
            };
            File.WriteAllText(Path.Combine(Folder, name + ".json"), JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            return name;
        }

        public static List<string> Names() =>
            Directory.Exists(Folder) ? Directory.GetFiles(Folder, "*.json").Select(Path.GetFileNameWithoutExtension).OfType<string>().OrderBy(x => x).ToList() : new();

        /// <summary>Runs the measurement again over every saved sample and says whether it still agrees with the label: the quick check of 4.2.
        /// A sample counts as agreeing when the label words appear in the name of one of the first three candidates.</summary>
        public static string Compare()
        {
            var db = SigIdService.Database;
            var names = Names();
            if (names.Count == 0) return Loc.T("Nessun segnale salvato.", "No saved signals.");
            var sb = new StringBuilder(); var ok = 0; var tested = 0;
            foreach (var n in names)
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder, n + ".json")));
                    var r = doc.RootElement;
                    var label = r.GetProperty("label").GetString() ?? "";
                    var f = r.GetProperty("frequencyHz").GetInt64(); var c = r.GetProperty("centerHz").GetInt64();
                    var iq = File.ReadAllBytes(Path.Combine(Folder, n + ".cu8"));
                    var m = new SignalMeasurer(f - c);
                    for (var p = 0; p + 16384 <= iq.Length; p += 16384) m.Add(iq.AsSpan(p, 16384).ToArray(), 8192);
                    var res = m.Result();
                    if (res == null || db == null) { sb.AppendLine($"?   {n}: " + Loc.T("misura o archivio non disponibili", "no measurement or database")); continue; }
                    var hits = SigIdService.Identify(f, res, 3);
                    var agree = hits.Any(h => label.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(w => w.Length >= 3 && h.Signal.Name.Contains(w, StringComparison.OrdinalIgnoreCase)));
                    tested++; if (agree) ok++;
                    sb.AppendLine($"{(agree ? "OK " : "NO ")} {label} → {string.Join(", ", hits.Select(h => h.Signal.Name))}");
                }
                catch (Exception ex) { sb.AppendLine($"!   {n}: {ex.Message}"); }
            }
            sb.AppendLine(Loc.T($"Concordano {ok} su {tested}.", $"{ok} of {tested} agree."));
            return sb.ToString().TrimEnd();
        }
    }
}
