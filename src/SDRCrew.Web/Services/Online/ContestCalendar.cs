using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace SDRCrew.Web.Services.Online
{
    /// <summary>One operating period of a contest, in UTC. A contest with two periods gives two of these.</summary>
    public sealed record ContestSlot(string Name, DateTime Start, DateTime End, string Note, string Link);

    /// <summary>The contests of the week from the feed of the WA7BNM Contest Calendar (contestcalendar.com, Bruce Horn).</summary>
    public static class ContestCalendar
    {
        public const string Url = "https://www.contestcalendar.com/calendar.rss";

        // "0000Z-2359Z, Dec 27" or "1500Z, Dec 26 to 1500Z, Dec 27", several joined by "and", sometimes followed by "(144)"
        private static readonly Regex Period = new(
            @"(?<a>\d{4})Z(?:-(?<b>\d{4})Z,\s*(?<d>[A-Z][a-z]{2} \d{1,2})|,\s*(?<d1>[A-Z][a-z]{2} \d{1,2})\s+to\s+(?<b2>\d{4})Z,\s*(?<d2>[A-Z][a-z]{2} \d{1,2}))(?:\s*\((?<note>[^)]*)\))?");

        /// <summary>The periods written in a description. The feed gives no year: it is the one nearest to <paramref name="today"/>.</summary>
        public static List<(DateTime Start, DateTime End, string Note)> ParsePeriods(string text, DateTime today)
        {
            var list = new List<(DateTime, DateTime, string)>();
            foreach (Match m in Period.Matches(text))
            {
                bool oneDay = m.Groups["d"].Success;
                var start = At(m.Groups[oneDay ? "d" : "d1"].Value, m.Groups["a"].Value, today);
                var end = At(m.Groups[oneDay ? "d" : "d2"].Value, m.Groups[oneDay ? "b" : "b2"].Value, today);
                if (start == null || end == null) continue;
                var stop = end.Value;
                if (stop <= start) stop = oneDay ? stop.AddDays(1) : stop.AddYears(1);
                list.Add((start.Value, stop, m.Groups["note"].Value));
            }
            return list;
        }

        private static DateTime? At(string day, string hhmm, DateTime today)
        {
            int hour = int.Parse(hhmm[..2], CultureInfo.InvariantCulture), minute = int.Parse(hhmm[2..], CultureInfo.InvariantCulture);
            if (hour > 24 || minute > 59) return null;
            DateTime? best = null;
            for (var year = today.Year - 1; year <= today.Year + 1; year++)
            {
                if (!DateTime.TryParseExact(day + " " + year.ToString(CultureInfo.InvariantCulture), "MMM d yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) continue;
                if (best == null || Math.Abs((d - today).TotalDays) < Math.Abs((best.Value - today).TotalDays)) best = d;
            }
            return best == null ? null : DateTime.SpecifyKind(best.Value.AddHours(hour).AddMinutes(minute), DateTimeKind.Utc);
        }

        public static List<ContestSlot> Parse(string xml, DateTime today)
        {
            using var reader = XmlReader.Create(new System.IO.StringReader(xml.TrimStart()), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            var list = new List<ContestSlot>();
            foreach (var item in XDocument.Load(reader).Descendants("item"))
            {
                var name = DxNews.Plain(item.Element("title")?.Value ?? "", 120);
                var link = (item.Element("link")?.Value ?? "").Trim();
                if (name.Length == 0) continue;
                if (!link.StartsWith("https://www.contestcalendar.com/", StringComparison.OrdinalIgnoreCase)) link = "https://www.contestcalendar.com/";
                foreach (var (start, end, note) in ParsePeriods(item.Element("description")?.Value ?? "", today))
                    list.Add(new ContestSlot(name, start, end, note, link));
            }
            return list.OrderBy(x => x.Start).ThenBy(x => x.End).ToList();
        }

        public static async Task<List<ContestSlot>> FetchAsync(CancellationToken ct = default) => Parse(await Http.GetAsync(Url, ct), DateTime.UtcNow.Date);
    }
}
