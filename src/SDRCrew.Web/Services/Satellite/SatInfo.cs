using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>An Italian/English text pair of the data files.</summary>
    public sealed class SatText
    {
        public string It { get; set; } = ""; public string En { get; set; } = "";
        public string Local => Loc.T(It, En.Length > 0 ? En : It);
    }

    /// <summary>The hand-written part of a satellite's card (sat_info.json): who runs it, who built it, what it does.</summary>
    public sealed class SatInfoEntry
    {
        public int N { get; set; }
        public SatText Op { get; set; } = new(); public string Maker { get; set; } = "";
        public SatText Ms { get; set; } = new(); public SatText Ins { get; set; } = new();
        public SatPhotoInfo? Photo { get; set; }
    }

    /// <summary>A picture of the satellite: file in the program's resources plus the credit that goes under it.</summary>
    public sealed class SatPhotoInfo
    {
        public string File { get; set; } = ""; public string Credit { get; set; } = ""; public string License { get; set; } = ""; public string Page { get; set; } = "";
    }

    /// <summary>The launch facts of a satellite (sat_launch.json, taken from CelesTrak's SATCAT, or fetched on line for satellites that are not in the file).</summary>
    public sealed class SatLaunchInfo
    {
        public string Id { get; set; } = ""; public string Name { get; set; } = ""; public string Owner { get; set; } = ""; public string Date { get; set; } = "";
        public string Site { get; set; } = ""; public string Decay { get; set; } = ""; public string Ops { get; set; } = "";
    }

    /// <summary>Everything the card window shows about one satellite.</summary>
    /// <summary>Shape of an orbit from the two TLE lines: perigee and apogee altitude over the equatorial radius, period, inclination. Used in the satellite card and for the re-entry warning.</summary>
    public sealed record OrbitShape(double PerigeeKm, double ApogeeKm, double PeriodMin, double InclinationDeg)
    {
        /// <summary>Below about 250 km a satellite loses its orbit within days to weeks.</summary>
        public bool ReentrySoon => PerigeeKm < 250;

        public static OrbitShape? FromTle(string line1, string line2)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (line2.Length < 63 || !double.TryParse(line2.AsSpan(8, 8), System.Globalization.NumberStyles.Float, inv, out var inc)
                || !double.TryParse("0." + line2.Substring(26, 7).Trim(), System.Globalization.NumberStyles.Float, inv, out var ecc)
                || !double.TryParse(line2.AsSpan(52, 11), System.Globalization.NumberStyles.Float, inv, out var rev) || rev <= 0) return null;
            const double mu = 398600.4418, re = 6378.137;
            var n = rev * 2 * Math.PI / 86400; var a = Math.Cbrt(mu / (n * n));
            return new OrbitShape(a * (1 - ecc) - re, a * (1 + ecc) - re, 1440 / rev, inc);
        }
    }

    public sealed class SatCard
    {
        public int Norad { get; init; }
        public string Name { get; init; } = "";
        public string DesignatorId { get; init; } = "";
        public string Operator { get; init; } = "";
        public string Country { get; init; } = "";
        public string Maker { get; init; } = "";
        public string LaunchDate { get; init; } = "";
        public string LaunchSite { get; init; } = "";
        public string Status { get; init; } = "";
        public string Mission { get; init; } = "";
        public string Instruments { get; init; } = "";
        public SatPhotoInfo? Photo { get; init; }
        /// <summary>True when the text part was written by hand; false when only the launch facts could be found.</summary>
        public bool Curated { get; init; }
        public string Source { get; init; } = "";
    }

    /// <summary>
    /// The cards of the satellites in the catalogue. Hand-written data (embedded JSON) plus launch facts from CelesTrak's public SATCAT (embedded snapshot, or one
    /// on-line query for a satellite that is not in it). Nothing is invented: a missing fact stays empty and the window leaves it out.
    /// </summary>
    public static class SatInfoData
    {
        private const string Prefix = "SDRCrew.Web.Services.Satellite.Data.";
        private static readonly JsonSerializerOptions Opt = new() { PropertyNameCaseInsensitive = true };
        private sealed class InfoFile { public List<SatInfoEntry> Satellites { get; set; } = new(); }
        private sealed class LaunchFile { public string Source { get; set; } = ""; public Dictionary<string, SatLaunchInfo> Satellites { get; set; } = new(); }
        private static Dictionary<int, SatInfoEntry>? _info; private static LaunchFile? _launch;
        private static readonly Dictionary<int, SatLaunchInfo?> _online = new();

        private static T Load<T>(string file) where T : new()
        {
            try
            {
                using var s = typeof(SatInfoData).Assembly.GetManifestResourceStream(Prefix + file); if (s == null) return new T();
                using var r = new StreamReader(s); return JsonSerializer.Deserialize<T>(r.ReadToEnd(), Opt) ?? new T();
            }
            catch (Exception) { return new T(); }
        }

        private static Dictionary<int, SatInfoEntry> Info => _info ??= Load<InfoFile>("sat_info.json").Satellites.GroupBy(e => e.N).ToDictionary(g => g.Key, g => g.First());
        private static LaunchFile Launch => _launch ??= Load<LaunchFile>("sat_launch.json");

        /// <summary>True when the card has hand-written text (otherwise only launch facts can come from the Internet).</summary>
        public static bool HasEntry(int norad) => norad > 0 && Info.ContainsKey(norad);

        public static IReadOnlyCollection<int> Described => Info.Keys;

        // CelesTrak SATCAT launch-site codes (documented on celestrak.org/satcat/launchsites.php); an unknown code is shown as it is.
        private static readonly Dictionary<string, (string It, string En)> Sites = new()
        {
            ["AFETR"] = ("Cape Canaveral (Florida, USA)", "Cape Canaveral (Florida, USA)"), ["AFWTR"] = ("Vandenberg (California, USA)", "Vandenberg (California, USA)"),
            ["WLPIS"] = ("Wallops Island (Virginia, USA)", "Wallops Island (Virginia, USA)"), ["KODAK"] = ("Kodiak (Alaska, USA)", "Kodiak (Alaska, USA)"),
            ["FRGUI"] = ("Kourou (Guyana francese)", "Kourou (French Guiana)"), ["TYMSC"] = ("Baikonur (Kazakistan)", "Baikonur (Kazakhstan)"),
            ["PLMSC"] = ("Plesetsk (Russia)", "Plesetsk (Russia)"), ["VOSTO"] = ("Vostochny (Russia)", "Vostochny (Russia)"), ["DLS"] = ("Dombarovsky (Russia)", "Dombarovsky (Russia)"),
            ["KYMSC"] = ("Kapustin Yar (Russia)", "Kapustin Yar (Russia)"), ["SVOBO"] = ("Svobodny (Russia)", "Svobodny (Russia)"),
            ["TAISC"] = ("Taiyuan (Cina)", "Taiyuan (China)"), ["XICLF"] = ("Xichang (Cina)", "Xichang (China)"), ["JSC"] = ("Jiuquan (Cina)", "Jiuquan (China)"), ["JJSLA"] = ("Jiuquan (Cina)", "Jiuquan (China)"),
            ["WSC"] = ("Wenchang (Cina)", "Wenchang (China)"), ["SRILR"] = ("Sriharikota (India)", "Sriharikota (India)"),
            ["TANSC"] = ("Tanegashima (Giappone)", "Tanegashima (Japan)"), ["KSCUT"] = ("Uchinoura (Giappone)", "Uchinoura (Japan)"),
            ["RLLB"] = ("Rocket Lab, Mahia (Nuova Zelanda)", "Rocket Lab, Mahia (New Zealand)"), ["RLLC"] = ("Rocket Lab, Mahia (Nuova Zelanda)", "Rocket Lab, Mahia (New Zealand)"),
            ["SEAL"] = ("Sea Launch (Pacifico)", "Sea Launch (Pacific)"), ["NSC"] = ("Naro (Corea del Sud)", "Naro (South Korea)"), ["SMTS"] = ("Shahroud (Iran)", "Shahroud (Iran)"),
            ["ALCLC"] = ("Alcantara (Brasile)", "Alcantara (Brazil)"),
        };

        private static readonly Dictionary<string, (string It, string En)> Owners = new()
        {
            ["US"] = ("Stati Uniti", "United States"), ["CIS"] = ("Russia (ex URSS)", "Russia (ex USSR)"), ["PRC"] = ("Cina", "China"), ["JPN"] = ("Giappone", "Japan"),
            ["ESA"] = ("Europa (ESA)", "Europe (ESA)"), ["EUME"] = ("Europa (EUMETSAT)", "Europe (EUMETSAT)"), ["IND"] = ("India", "India"), ["UK"] = ("Regno Unito", "United Kingdom"),
            ["FR"] = ("Francia", "France"), ["GER"] = ("Germania", "Germany"), ["IT"] = ("Italia", "Italy"), ["CA"] = ("Canada", "Canada"), ["SKOR"] = ("Corea del Sud", "South Korea"),
            ["ARGN"] = ("Argentina", "Argentina"), ["SPN"] = ("Spagna", "Spain"), ["SWED"] = ("Svezia", "Sweden"), ["ROC"] = ("Taiwan", "Taiwan"), ["ISS"] = ("Internazionale", "International"),
            ["SAUD"] = ("Arabia Saudita", "Saudi Arabia"), ["KWT"] = ("Kuwait", "Kuwait"), ["ISRA"] = ("Israele", "Israel"), ["JOR"] = ("Giordania", "Jordan"), ["ORB"] = ("ORBCOMM (societa')", "ORBCOMM (company)"),
            ["AUS"] = ("Australia", "Australia"), ["BRAZ"] = ("Brasile", "Brazil"), ["TURK"] = ("Turchia", "Turkey"), ["UAE"] = ("Emirati Arabi", "United Arab Emirates"), ["NOR"] = ("Norvegia", "Norway"),
            ["NETH"] = ("Paesi Bassi", "Netherlands"), ["BEL"] = ("Belgio", "Belgium"), ["CH"] = ("Svizzera", "Switzerland"), ["POL"] = ("Polonia", "Poland"), ["FIN"] = ("Finlandia", "Finland"),
        };

        // CelesTrak operational-status codes of the SATCAT.
        private static string StatusText(string ops, string decay) => decay.Length > 0
            ? Loc.T("Rientrato in atmosfera il " + decay, "Re-entered on " + decay)
            : ops switch
            {
                "+" => Loc.T("In orbita, operativo", "In orbit, operational"), "-" => Loc.T("In orbita, non piu' operativo", "In orbit, no longer operational"),
                "P" => Loc.T("In orbita, parzialmente operativo", "In orbit, partially operational"), "B" => Loc.T("In orbita, di riserva", "In orbit, backup"),
                "S" => Loc.T("In orbita, di scorta", "In orbit, spare"), "X" => Loc.T("In orbita, missione estesa", "In orbit, extended mission"),
                "D" => Loc.T("Rientrato in atmosfera", "Re-entered"), _ => Loc.T("In orbita, stato non noto", "In orbit, status unknown"),
            };

        private static string SiteText(string code) => Sites.TryGetValue(code, out var s) ? Loc.T(s.It, s.En) : code;
        private static string OwnerText(string code) => Owners.TryGetValue(code, out var s) ? Loc.T(s.It, s.En) : code;

        /// <summary>The launch facts of the embedded snapshot, if the satellite is in it.</summary>
        public static SatLaunchInfo? Snapshot(int norad) => Launch.Satellites.TryGetValue(norad.ToString(CultureInfo.InvariantCulture), out var l) ? l : null;

        /// <summary>Builds the card from what is embedded; call <see cref="FetchLaunchAsync"/> first when the satellite is not described and you want the Internet to fill the launch facts.</summary>
        public static SatCard Build(int norad, string fallbackName)
        {
            Info.TryGetValue(norad, out var e);
            var l = Snapshot(norad) ?? (_online.TryGetValue(norad, out var o) ? o : null);
            var curated = e != null;
            return new SatCard
            {
                Norad = norad,
                Name = l != null && l.Name.Length > 0 ? l.Name : fallbackName,
                DesignatorId = l?.Id ?? "",
                Operator = e?.Op.Local ?? "",
                Country = l != null ? OwnerText(l.Owner) : "",
                Maker = e?.Maker ?? "",
                LaunchDate = l?.Date ?? "",
                LaunchSite = l != null && l.Site.Length > 0 ? SiteText(l.Site) : "",
                Status = l != null ? StatusText(l.Ops, l.Decay) : "",
                Mission = e?.Ms.Local ?? "",
                Instruments = e?.Ins.Local ?? "",
                Photo = e?.Photo,
                Curated = curated,
                Source = l != null ? "CelesTrak SATCAT" : "",
            };
        }

        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

        /// <summary>One query to CelesTrak's SATCAT for a satellite that is not in the embedded snapshot. Returns null when the Internet or the record is missing.</summary>
        public static async Task<SatLaunchInfo?> FetchLaunchAsync(int norad, CancellationToken token = default)
        {
            if (norad <= 0 || Snapshot(norad) != null) return null;
            lock (_online) if (_online.TryGetValue(norad, out var c)) return c;
            SatLaunchInfo? res = null;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"https://celestrak.org/satcat/records.php?CATNR={norad}&FORMAT=json");
                req.Headers.UserAgent.ParseAdd("SDRCrew-satellite-card");
                using var r = await Http.SendAsync(req, token); r.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(token));
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                {
                    var x = doc.RootElement[0];
                    string S(string k) => x.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                    res = new SatLaunchInfo { Id = S("OBJECT_ID"), Name = S("OBJECT_NAME"), Owner = S("OWNER"), Date = S("LAUNCH_DATE"), Site = S("LAUNCH_SITE"), Decay = S("DECAY_DATE"), Ops = S("OPS_STATUS_CODE") };
                }
            }
            catch (Exception) { }
            lock (_online) _online[norad] = res;
            return res;
        }
    }
}
