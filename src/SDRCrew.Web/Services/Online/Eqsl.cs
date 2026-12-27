using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Online
{
    public enum SwlStatus { Pending, Sent, Rejected }

    /// <summary>One listener report: the station heard, who it was working, when and where on the dial.</summary>
    public sealed class SwlReport
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public DateTime Utc { get; set; }
        public double Mhz { get; set; }
        public string Mode { get; set; } = "SSB";
        public string Call { get; set; } = "";
        public string Working { get; set; } = "";
        public string Rst { get; set; } = "59";
        public string Note { get; set; } = "";
        public SwlStatus Status { get; set; } = SwlStatus.Pending;
        public string Answer { get; set; } = "";
        public bool Automatic { get; set; }
    }

    public enum EqslOutcome { Sent, Duplicate, Rejected, BadLogin, Unavailable }

    public sealed record EqslAnswer(EqslOutcome Outcome, string Text);

    /// <summary>Upload of single records to eQSL.cc through its published real-time interface (https://www.eqsl.cc/qslcard/ImportADIF.txt).</summary>
    public static class Eqsl
    {
        public const string UploadUrl = "https://www.eqsl.cc/qslcard/ImportADIF.cfm";

        /// <summary>ADIF MODE and SUBMODE for the mode names used in the program.</summary>
        public static (string Mode, string? Submode) AdifMode(string mode)
        {
            var m = (mode ?? "").Trim().ToUpperInvariant();
            if (m is "USB" or "LSB") return ("SSB", m);
            if (m is "FT4" or "FT2" or "Q65" or "JS8" or "FST4") return ("MFSK", m);
            if (m.StartsWith("Q65-", StringComparison.Ordinal)) return ("MFSK", "Q65");
            if (m.StartsWith("JS8", StringComparison.Ordinal)) return ("MFSK", "JS8");
            if (m.StartsWith("LQ", StringComparison.Ordinal)) return ("MFSK", null);
            if (m.StartsWith("PSK", StringComparison.Ordinal)) return m == "PSK" ? ("PSK", null) : ("PSK", m);
            if (m is "DMR" or "C4FM" or "DSTAR" or "M17") return ("DIGITALVOICE", m);
            return (m, null);
        }

        private static string Ascii(string s) => new string((s ?? "").Normalize(NormalizationForm.FormD).Where(c => c >= ' ' && c < 127).ToArray()).Trim();

        private static string Field(string name, string? value)
        {
            var v = Ascii(value ?? "");
            return v.Length == 0 ? "" : $"<{name}:{v.Length}>{v} ";
        }

        /// <summary>The message printed on the card: it says that this is a listener's report and who the station was working.</summary>
        public static string Message(SwlReport r)
        {
            var sb = new StringBuilder("SWL report: heard ").Append(r.Call.Trim().ToUpperInvariant());
            if (r.Working.Trim().Length > 0) sb.Append(" working ").Append(r.Working.Trim().ToUpperInvariant());
            if (r.Note.Trim().Length > 0) sb.Append(". ").Append(r.Note.Trim());
            sb.Append(". 73");
            var t = Ascii(sb.ToString());
            return t.Length <= 240 ? t : t[..240];
        }

        public static string Record(SwlReport r)
        {
            var (mode, sub) = AdifMode(r.Mode);
            var band = DxCluster.BandOf(r.Mhz * 1000).ToUpperInvariant();
            return Field("CALL", r.Call.ToUpperInvariant())
                + Field("QSO_DATE", r.Utc.ToString("yyyyMMdd", CultureInfo.InvariantCulture))
                + Field("TIME_ON", r.Utc.ToString("HHmm", CultureInfo.InvariantCulture))
                + Field("BAND", band) + Field("FREQ", r.Mhz.ToString("0.000000", CultureInfo.InvariantCulture))
                + Field("MODE", mode) + Field("SUBMODE", sub) + Field("RST_SENT", r.Rst)
                + Field("QSLMSG", Message(r)) + "<EOR>";
        }

        public static string Adif(IEnumerable<SwlReport> reports) =>
            "SDRCrew SWL reports\r\n<ADIF_VER:5>3.1.4 <PROGRAMID:7>SDRCrew <EOH>\r\n" + string.Join("\r\n", reports.Select(Record)) + "\r\n";

        /// <summary>Why a report cannot be sent, or null when it has what eQSL requires.</summary>
        public static string? Check(SwlReport r)
        {
            var call = r.Call.Trim();
            if (call.Length < 3 || call.Length > 13 || !call.Any(char.IsDigit) || !call.Any(char.IsLetter) || call.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '/')))
                return Loc.T("Il nominativo ascoltato non è valido.", "The station heard is not a valid call sign.");
            if (DxCluster.BandOf(r.Mhz * 1000).Length == 0) return Loc.T("La frequenza non è in una banda radioamatoriale.", "The frequency is not in an amateur band.");
            if (r.Mode.Trim().Length == 0) return Loc.T("Manca il modo.", "The mode is missing.");
            if (r.Utc > DateTime.UtcNow.AddMinutes(10)) return Loc.T("La data è nel futuro.", "The date is in the future.");
            return null;
        }

        /// <summary>Reads the reply page of ImportADIF.cfm.</summary>
        public static EqslAnswer ParseAnswer(string html)
        {
            var lines = Regex.Replace(Regex.Replace(html ?? "", "<!--.*?-->", " ", RegexOptions.Singleline), "<[^>]+>", "\n").Split('\n')
                .Select(l => Regex.Replace(l, @"\s+", " ").Trim()).Where(l => l.Length > 0).ToList();
            string? Find(string word) => lines.FirstOrDefault(l => l.Contains(word, StringComparison.OrdinalIgnoreCase));
            if (Find("No match on eQSL_User") is { } login) return new(EqslOutcome.BadLogin, login);
            if (Find("Duplicate") is { } dup) return new(EqslOutcome.Duplicate, dup);
            var result = lines.Select(l => Regex.Match(l, @"Result:\s*(\d+) out of (\d+) records added", RegexOptions.IgnoreCase)).FirstOrDefault(m => m.Success);
            if (result != null && result.Groups[1].Value != "0") return new(EqslOutcome.Sent, Find("Result:")!);
            if (Find("Warning:") is { } warning) return new(EqslOutcome.Rejected, warning);
            if (Find("Error:") is { } error) return new(error.Contains("down", StringComparison.OrdinalIgnoreCase) ? EqslOutcome.Unavailable : EqslOutcome.Rejected, error);
            return new(EqslOutcome.Unavailable, Loc.T("eQSL.cc non ha dato un esito leggibile.", "eQSL.cc gave no readable result."));
        }

        /// <summary>Sends one report with the account of the user. The password travels only to eQSL.cc, over https.</summary>
        public static async Task<EqslAnswer> SendAsync(HttpClient http, string user, string password, SwlReport report, CancellationToken ct = default)
        {
            using var form = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("ADIFData", Adif(new[] { report })),
                new KeyValuePair<string, string>("EQSL_USER", user),
                new KeyValuePair<string, string>("EQSL_PSWD", password),
            });
            try
            {
                using var reply = await http.PostAsync(UploadUrl, form, ct);
                if (!reply.IsSuccessStatusCode) return new(EqslOutcome.Unavailable, "HTTP " + (int)reply.StatusCode);
                return ParseAnswer(await reply.Content.ReadAsStringAsync(ct));
            }
            catch (HttpRequestException e) { return new(EqslOutcome.Unavailable, e.Message); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return new(EqslOutcome.Unavailable, Loc.T("eQSL.cc non risponde.", "eQSL.cc does not answer.")); }
        }
    }

    /// <summary>Which stations get an automatic report: by continent and, if wanted, by CQ zone.</summary>
    public static class SwlZoneFilter
    {
        public static readonly IReadOnlyList<string> Continents = new[] { "EU", "AF", "AS", "NA", "SA", "OC" };

        /// <summary>"3, 4, 14-16" to the set of CQ zones; empty means every zone. Null when the text cannot be read.</summary>
        public static HashSet<int>? ParseZones(string? text)
        {
            var set = new HashSet<int>();
            foreach (var part in (text ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var m = Regex.Match(part, @"^(\d{1,2})(?:-(\d{1,2}))?$");
                if (!m.Success) return null;
                var from = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                var to = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : from;
                if (from < 1 || to > 40 || to < from) return null;
                for (var z = from; z <= to; z++) set.Add(z);
            }
            return set;
        }

        public static bool Allows(string call, IReadOnlyCollection<string> excludedContinents, string? zones)
        {
            var wanted = ParseZones(zones);
            if (wanted == null) return false;   // an unreadable filter sends nothing rather than everything
            if (wanted.Count == 0 && excludedContinents.Count == 0) return true;
            if (CallsignCountry.Zone(call) is not { } z) return false;
            return !excludedContinents.Contains(z.Continent) && (wanted.Count == 0 || wanted.Contains(z.Cq));
        }
    }

    /// <summary>The listener's reports, kept in swl_reports.json.</summary>
    public sealed class SwlLog
    {
        private readonly object _lock = new();
        private readonly string _path;
        private readonly List<SwlReport> _items;

        public SwlLog(string? path = null)
        {
            _path = path ?? Path.Combine(Rtl433SettingsStore.AppDataDir, "swl_reports.json");
            try { _items = File.Exists(_path) ? JsonSerializer.Deserialize<List<SwlReport>>(File.ReadAllText(_path)) ?? new() : new(); }
            catch
            {
                _items = new();
                try { File.Copy(_path, _path + ".damaged", true); } catch { }   // never overwrite a log that could not be read without keeping a copy
            }
        }

        public event Action? Changed;

        public List<SwlReport> All() { lock (_lock) return _items.OrderByDescending(r => r.Utc).ToList(); }

        public void Add(SwlReport r) { lock (_lock) { _items.Add(r); Save(); } Changed?.Invoke(); }
        public void Remove(string id) { lock (_lock) { _items.RemoveAll(r => r.Id == id); Save(); } Changed?.Invoke(); }
        public void Update() { lock (_lock) Save(); Changed?.Invoke(); }

        /// <summary>One automatic report for each station, band and mode, and no more than <paramref name="perDay"/> a day (0 = no limit).</summary>
        public bool AddAutomatic(SwlReport r, int perDay)
        {
            lock (_lock)
            {
                if (Eqsl.Check(r) != null) return false;
                var band = DxCluster.BandOf(r.Mhz * 1000);
                if (_items.Any(x => x.Call.Equals(r.Call, StringComparison.OrdinalIgnoreCase) && x.Mode.Equals(r.Mode, StringComparison.OrdinalIgnoreCase) && DxCluster.BandOf(x.Mhz * 1000) == band)) return false;
                if (perDay > 0 && _items.Count(x => x.Automatic && x.Utc.Date == r.Utc.Date) >= perDay) return false;
                r.Automatic = true;
                _items.Add(r);
                Save();
            }
            Changed?.Invoke();
            return true;
        }

        private void Save()
        {
            try
            {
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_items));
                File.Move(tmp, _path, true);
            }
            catch { /* best effort: the next change saves again */ }
        }
    }
}
