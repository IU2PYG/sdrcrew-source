using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace SDRCrew.Web.Services.Online
{
    /// <summary>One DX cluster spot. Latitude and longitude are north and east positive; NaN when the source gives none.</summary>
    public sealed record DxSpot(DateTime Utc, double Khz, string DxCall, string Country, string Spotter, string Info, double Lat, double Lon,
        double SpotterLat = double.NaN, double SpotterLon = double.NaN)
    {
        public string Band => DxCluster.BandOf(Khz);
        public string Mode => DxCluster.GuessMode(Khz, Info);
    }

    /// <summary>One headline of a DX news feed.</summary>
    public sealed record NewsItem(string Source, string Title, DateTime Utc, string Summary, string Link, bool Swl = false);
    public sealed record KpPoint(DateTime Utc, double Kp, bool Predicted);

    /// <summary>One cell of the hamqsl band table, e.g. "30m-20m", day, "Good".</summary>
    public sealed record BandCondition(string Bands, bool Day, string Condition);

    /// <summary>The solar and band data published by N0NBH at hamqsl.com; a value is "" when the feed has none.</summary>
    public sealed record PropagationData(string Updated, string Sfi, string Sunspots, string A, string K, string Xray, string SolarWind, string Bz,
        string Aurora, string ProtonFlux, string GeomagField, string Noise, string Muf, IReadOnlyList<BandCondition> Bands, IReadOnlyList<(string Name, string State)> Vhf);

    internal static class Http
    {
        private static readonly HttpClient Client = Create();

        private static HttpClient Create()
        {
            var c = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 8 * 1024 * 1024 };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew");
            return c;
        }

        public static Task<string> GetAsync(string url, CancellationToken ct) => Client.GetStringAsync(url, ct);
        public static Task<byte[]> GetBytesAsync(string url, CancellationToken ct) => Client.GetByteArrayAsync(url, ct);
    }

    /// <summary>The spots of DXSummit (dxsummit.fi), read only: no login and no call sign needed, so a short-wave listener can use them too.</summary>
    public static class DxCluster
    {
        public static readonly IReadOnlyList<(string Name, double Lo, double Hi)> Bands = new (string, double, double)[]
        {
            ("160m", 1800, 2000), ("80m", 3500, 4000), ("60m", 5250, 5450), ("40m", 7000, 7300), ("30m", 10100, 10150), ("20m", 14000, 14350),
            ("17m", 18068, 18168), ("15m", 21000, 21450), ("12m", 24890, 24990), ("10m", 28000, 29700), ("6m", 50000, 54000), ("4m", 70000, 70500),
            ("2m", 144000, 148000), ("70cm", 430000, 440000),
        };

        public static string BandOf(double khz) => Bands.FirstOrDefault(b => khz >= b.Lo && khz <= b.Hi).Name ?? "";

        private static readonly (double Khz, string Mode)[] DigitalDials =
        {
            (1840, "FT8"), (3573, "FT8"), (7074, "FT8"), (10136, "FT8"), (14074, "FT8"), (18100, "FT8"), (21074, "FT8"), (24915, "FT8"), (28074, "FT8"), (50313, "FT8"), (144174, "FT8"),
            (7047.5, "FT4"), (10140, "FT4"), (14080, "FT4"), (18104, "FT4"), (21140, "FT4"), (24919, "FT4"), (28180, "FT4"),
        };

        // Upper edge of the CW segment of each HF band (IARU Region 1 plan)
        private static readonly (double Lo, double Hi)[] CwSegments =
        {
            (1800, 1840), (3500, 3570), (7000, 7040), (10100, 10130), (14000, 14070), (18068, 18095), (21000, 21070), (24890, 24915), (28000, 28070), (50000, 50100), (144000, 144150),
        };

        /// <summary>The mode written in the comment of the spot; otherwise the one the band plan suggests (a guess).</summary>
        public static string GuessMode(double khz, string? info)
        {
            var m = Regex.Match(info ?? "", @"\b(FT8|FT4|FT2|CW|SSB|USB|LSB|RTTY|PSK\d*|AM|FM|SSTV|JT65|MSK144|Q65)\b", RegexOptions.IgnoreCase);
            if (m.Success) { var v = m.Value.ToUpperInvariant(); return v is "USB" or "LSB" ? "SSB" : v; }
            foreach (var (dial, mode) in DigitalDials) if (khz >= dial && khz < dial + 3) return mode;
            foreach (var (lo, hi) in CwSegments) if (khz >= lo && khz <= hi) return "CW";
            return khz >= 1800 && khz <= 440000 ? khz >= 144000 ? "FM" : "SSB" : "";
        }

        /// <summary>The text command that tunes the receiver to a spot.</summary>
        public static string TuneCommand(DxSpot s)
        {
            var mode = s.Mode switch { "CW" => "cw", "AM" => "am", "FM" => "fm", "SSB" => s.Khz < 10000 ? "lsb" : "usb", _ => "usb" };
            return "tune " + (s.Khz / 1000).ToString("0.0000", CultureInfo.InvariantCulture) + " mhz " + mode;
        }

        public static List<DxSpot> Parse(string json)
        {
            var list = new List<DxSpot>();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                string S(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                double N(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : double.NaN;
                var call = S("dx_call");
                var khz = N("frequency");
                if (call.Length == 0 || double.IsNaN(khz)) continue;
                if (!DateTime.TryParse(S("time"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)) continue;
                var spotter = S("de_call");
                var cut = spotter.IndexOf("-@", StringComparison.Ordinal);
                if (cut > 0) spotter = spotter[..cut];
                list.Add(new DxSpot(t, khz, call, S("dx_country"), spotter, S("info").Trim(), N("dx_latitude"), -N("dx_longitude"), N("de_latitude"), -N("de_longitude")));   // DXSummit counts west longitudes as positive
            }
            return list;
        }

        public static async Task<List<DxSpot>> FetchAsync(int limit = 200, CancellationToken ct = default) =>
            Parse(await Http.GetAsync("https://dxsummit.fi/api/v1/spots?limit=" + limit.ToString(CultureInfo.InvariantCulture), ct));
    }

    /// <summary>Headlines from the public RSS feeds of DX-World and ARRL: title, date, a short opening and the link to the full article on their site.</summary>
    public static class DxNews
    {
        public static readonly IReadOnlyList<(string Name, string Url)> Feeds = new (string, string)[]
        {
            ("DX-World", "https://www.dx-world.net/feed/"),
            ("ARRL", "https://www.arrl.org/news/rss"),
            ("Amateur Radio Newsline", "https://www.arnewsline.org/news?format=rss"),
            ("OnAllBands", "https://www.onallbands.com/feed/"),
            ("SWLing Post", "https://swling.com/blog/feed/"),
            ("Mount Shortwave", "https://mt-shortwave.blogspot.com/feeds/posts/default?alt=rss"),
        };

        // the feeds for short-wave listeners; the others are amateur radio news
        public static bool IsSwl(string source) => source is "SWLing Post" or "Mount Shortwave";

        // so that a feed with a long history does not crowd out the others
        private const int PerFeed = 25;

        // the picture may sit on the image server of the platform the site is written with
        private static bool PictureHostOf(Uri page, Uri picture)
        {
            static string Site(Uri u) => u.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? u.Host[4..].ToLowerInvariant() : u.Host.ToLowerInvariant();
            static bool Under(string host, string domain) => host == domain || host.EndsWith("." + domain, StringComparison.Ordinal);
            string at = Site(page), from = Site(picture);
            if (at == from) return true;
            if (from is "i0.wp.com" or "i1.wp.com" or "i2.wp.com") return picture.AbsolutePath.Contains("/" + page.Host + "/", StringComparison.OrdinalIgnoreCase);
            if (at.EndsWith(".blogspot.com", StringComparison.Ordinal)) return Under(from, "googleusercontent.com") || Under(from, "bp.blogspot.com");
            return at == "arnewsline.org" && from == "static1.squarespace.com";
        }

        public static List<NewsItem> Parse(string source, string xml)
        {
            var list = new List<NewsItem>();
            using var reader = XmlReader.Create(new System.IO.StringReader(xml.TrimStart()), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            var doc = XDocument.Load(reader);
            foreach (var item in doc.Descendants("item"))
            {
                var title = Plain(item.Element("title")?.Value ?? "", 200);
                var link = (item.Element("link")?.Value ?? "").Trim();
                if (title.Length == 0 || !Uri.TryCreate(link, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps)) continue;
                var raw = (item.Element("pubDate")?.Value ?? "").Trim();
                var date = DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.UtcDateTime : DateTime.MinValue;
                var summary = item.Element("description")?.Value ?? "";
                var footer = summary.IndexOf("The post <a", StringComparison.Ordinal);
                if (footer > 0) summary = summary[..footer];
                list.Add(new NewsItem(source, title, date, Plain(summary, 260), u.AbsoluteUri, IsSwl(source)));
            }
            return list;
        }

        /// <summary>The picture of an article page: ARRL's own news thumbnail when there is one, otherwise the page's preview picture (og:image).
        /// Only pictures of the same site, over https; null when the page has none.</summary>
        public static string? PictureOf(string pageUrl, string html)
        {
            var found = Regex.Match(html, "<img[^>]+src=\"([^\"]*/img/[^\"]*/News/[^\"]+)\"", RegexOptions.IgnoreCase);
            if (!found.Success) found = Regex.Match(html, "<meta[^>]+property=\"og:image\"[^>]+content=\"([^\"]+)\"", RegexOptions.IgnoreCase);
            if (!found.Success || !Uri.TryCreate(pageUrl, UriKind.Absolute, out var page) || !Uri.TryCreate(page, WebUtility.HtmlDecode(found.Groups[1].Value), out var picture)) return null;
            if ((picture.Scheme != Uri.UriSchemeHttp && picture.Scheme != Uri.UriSchemeHttps) || !PictureHostOf(page, picture)) return null;
            return "https://" + picture.Host + picture.PathAndQuery;
        }

        /// <summary>Downloads the picture of an article; null when it has none or it cannot be read.</summary>
        public static async Task<byte[]?> FetchPictureAsync(string link, CancellationToken ct = default)
        {
            try
            {
                if (link.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) link = "https://" + link[7..];
                var picture = PictureOf(link, await Http.GetAsync(link, ct));
                return picture == null ? null : await Http.GetBytesAsync(picture, ct);
            }
            catch (Exception) { return null; }
        }

        /// <summary>HTML to one line of text, cut to <paramref name="max"/> characters.</summary>
        public static string Plain(string html, int max)
        {
            var t = WebUtility.HtmlDecode(Regex.Replace(WebUtility.HtmlDecode(html), "<[^>]+>", " "));
            t = Regex.Replace(t, @"\s+", " ").Replace("[…]", "…").Trim();
            return t.Length <= max ? t : t[..max].TrimEnd() + "…";
        }

        /// <summary>All feeds together, newest first. A feed that cannot be read is skipped; throws only when none answers.</summary>
        public static async Task<List<NewsItem>> FetchAsync(CancellationToken ct = default)
        {
            Exception? last = null;
            var tasks = Feeds.Select(async f =>
            {
                try { return Parse(f.Name, await Http.GetAsync(f.Url, ct)).OrderByDescending(x => x.Utc).Take(PerFeed).ToList(); }
                catch (Exception e) { last = e; return new List<NewsItem>(); }
            }).ToList();
            var all = (await Task.WhenAll(tasks)).SelectMany(x => x).OrderByDescending(x => x.Utc).ToList();
            if (all.Count == 0 && last != null) throw last;
            return all;
        }
    }

    public static class Propagation
    {
        /// <summary>NOAA's planetary K index, three hours a step: the last days as measured and the forecast.</summary>
        public static List<KpPoint> ParseKp(string json)
        {
            var list = new List<KpPoint>();
            using var doc = JsonDocument.Parse(json);
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("time_tag", out var time) || !e.TryGetProperty("kp", out var kp) || kp.ValueKind != JsonValueKind.Number) continue;
                if (!DateTime.TryParse(time.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc)) continue;
                var predicted = e.TryGetProperty("observed", out var o) && o.GetString() == "predicted";
                list.Add(new KpPoint(utc, kp.GetDouble(), predicted));
            }
            return list;
        }

        public static async Task<List<KpPoint>> FetchKpAsync(CancellationToken ct = default) =>
            ParseKp(await Http.GetAsync("https://services.swpc.noaa.gov/products/noaa-planetary-k-index-forecast.json", ct));

        public static PropagationData Parse(string xml)
        {
            using var reader = XmlReader.Create(new System.IO.StringReader(xml.TrimStart()), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            var d = XDocument.Load(reader).Root?.Element("solardata") ?? throw new FormatException("solardata");
            string V(string n) { var v = (d.Element(n)?.Value ?? "").Trim(); return v is "NoRpt" or "No Report" ? "" : v; }
            var bands = d.Element("calculatedconditions")?.Elements("band")
                .Select(b => new BandCondition((string?)b.Attribute("name") ?? "", (string?)b.Attribute("time") == "day", b.Value.Trim())).ToList() ?? new List<BandCondition>();
            var vhf = d.Element("calculatedvhfconditions")?.Elements("phenomenon")
                .Select(p => (((string?)p.Attribute("name") ?? "") + " " + ((string?)p.Attribute("location") ?? "").Replace('_', ' '), p.Value.Trim())).ToList() ?? new List<(string, string)>();
            return new PropagationData(V("updated"), V("solarflux"), V("sunspots"), V("aindex"), V("kindex"), V("xray"), V("solarwind"), V("magneticfield"),
                V("aurora"), V("protonflux"), V("geomagfield"), V("signalnoise"), V("muf"), bands, vhf);
        }

        public static async Task<PropagationData> FetchAsync(CancellationToken ct = default) => Parse(await Http.GetAsync("https://www.hamqsl.com/solarxml.php", ct));
    }

    /// <summary>Where the sun is, for the day and night map (low precision solar position, good to a fraction of a degree).</summary>
    public static class SunPosition
    {
        /// <summary>Latitude and longitude (east positive) of the point with the sun overhead.</summary>
        public static (double Lat, double Lon) SubSolar(DateTime utc)
        {
            var n = (utc - new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc)).TotalDays;
            double Rad(double a) => a * Math.PI / 180;
            double Mod(double a) => ((a % 360) + 360) % 360;
            var meanLon = Mod(280.460 + 0.9856474 * n);
            var anomaly = Rad(Mod(357.528 + 0.9856003 * n));
            var ecliptic = Rad(meanLon + 1.915 * Math.Sin(anomaly) + 0.020 * Math.Sin(2 * anomaly));
            var tilt = Rad(23.439 - 0.0000004 * n);
            var declination = Math.Asin(Math.Sin(tilt) * Math.Sin(ecliptic));
            var rightAscension = Math.Atan2(Math.Cos(tilt) * Math.Sin(ecliptic), Math.Cos(ecliptic)) * 180 / Math.PI;
            var sidereal = Mod(280.46061837 + 360.98564736629 * n);
            var lon = Mod(rightAscension - sidereal + 180) - 180;
            return (declination * 180 / Math.PI, lon);
        }

        /// <summary>Elevation of the sun in degrees seen from a point, ignoring refraction.</summary>
        public static double Elevation(double lat, double lon, (double Lat, double Lon) sun)
        {
            double Rad(double a) => a * Math.PI / 180;
            var s = Math.Sin(Rad(lat)) * Math.Sin(Rad(sun.Lat)) + Math.Cos(Rad(lat)) * Math.Cos(Rad(sun.Lat)) * Math.Cos(Rad(lon - sun.Lon));
            return Math.Asin(Math.Clamp(s, -1, 1)) * 180 / Math.PI;
        }
    }
}
