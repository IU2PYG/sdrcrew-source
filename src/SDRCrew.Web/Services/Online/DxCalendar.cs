using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using System.IO;

namespace SDRCrew.Web.Services.Online
{
    /// <summary>An announced DX operation: who, from where and between which days (UTC, both included).</summary>
    public sealed record DxOperation(string Entity, string Call, string QslVia, string Source, string Info, string Link, DateTime Start, DateTime End)
    {
        public bool IsOn(DateTime day) => day.Date >= Start && day.Date <= End;

        /// <summary>True when a cluster spot is this operation. A short announced call ("OX", "FS") is only the prefix.</summary>
        public bool Matches(string spotted)
        {
            var mine = Call.Trim().ToUpperInvariant();
            var theirs = (spotted ?? "").Trim().ToUpperInvariant();
            if (mine.Length == 0 || theirs.Length == 0) return false;
            if (mine == theirs || theirs.StartsWith(mine + "/", StringComparison.Ordinal) || theirs.EndsWith("/" + mine, StringComparison.Ordinal)) return true;
            return mine.Length <= 2 && theirs.StartsWith(mine, StringComparison.Ordinal);
        }
    }

    /// <summary>The announced DX operations of NG3K (ADXO, by Bill Feidt), read from its RSS feed.</summary>
    public static class DxCalendar
    {
        public const string Url = "https://www.ng3k.com/adxo.xml";
        public const string Page = "https://www.ng3k.com/Misc/adxo.html";

        /// <summary>"Nov 8-Dec 29, 2026", "Nov 26, 2026-Jan 6, 2027", "Jan 1-15, 2027" or "Jan 5, 2027".</summary>
        public static (DateTime Start, DateTime End)? ParseDates(string text)
        {
            var m = Regex.Match((text ?? "").Trim(), @"^([A-Za-z]{3}) (\d{1,2})(?:, (\d{4}))?(?:-(?:([A-Za-z]{3}) )?(\d{1,2}))?, (\d{4})$");
            if (!m.Success) return null;
            var endYear = int.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture);
            DateTime? Day(string month, string day, int year) =>
                DateTime.TryParseExact($"{month} {day} {year}", "MMM d yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
            var startMonth = m.Groups[1].Value;
            var startYear = m.Groups[3].Success ? int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : endYear;
            var start = Day(startMonth, m.Groups[2].Value, startYear);
            var end = m.Groups[5].Success ? Day(m.Groups[4].Success ? m.Groups[4].Value : startMonth, m.Groups[5].Value, endYear) : start;
            return start != null && end != null && end >= start ? (start.Value, end.Value) : null;
        }

        public static List<DxOperation> Parse(string xml)
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
            using var reader = XmlReader.Create(new StringReader(xml.TrimStart()), settings);
            var list = new List<DxOperation>();
            foreach (var item in XDocument.Load(reader).Descendants("item"))
            {
                var lines = ((string?)item.Element("description") ?? "").Split('\n')
                    .Select(l => Regex.Replace(l.Trim(), @"\s*--$", "")).Where(l => l.Length > 0).ToList();
                if (lines.Count < 3 || ParseDates(lines[0]) is not { } dates) continue;
                string Field(string label) => lines.Skip(3).FirstOrDefault(l => l.StartsWith(label, StringComparison.Ordinal))?[label.Length..].Trim() ?? "";
                var info = string.Join(" ", lines.Skip(3).Where(l => !l.StartsWith("QSL:", StringComparison.Ordinal) && !l.StartsWith("Source:", StringComparison.Ordinal)));
                var link = ((string?)item.Element("link") ?? "").Trim();
                if (!link.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !link.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) link = "";
                list.Add(new DxOperation(DxNews.Plain(lines[1], 80), DxNews.Plain(lines[2], 30), DxNews.Plain(Field("QSL:"), 60), DxNews.Plain(Field("Source:"), 60),
                    DxNews.Plain(info, 600), link, dates.Start, dates.End));
            }
            return list.OrderBy(o => o.Start).ThenBy(o => o.Call, StringComparer.Ordinal).ToList();
        }

        public static async Task<List<DxOperation>> FetchAsync(CancellationToken ct = default) => Parse(await Http.GetAsync(Url, ct));
    }
}
