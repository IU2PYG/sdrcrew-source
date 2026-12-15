// Robustness of the ISS data layer (calendar parsing incl. time zones and DST, malformed input, data files).
// Generated from the check tool's lines, then maintained here: every check is one test of "dotnet test".
using SDRCrew.Web.Services.Satellite.Iss;
using Xunit;

namespace SDRCrew.Web.Tests;

public class IssTests
{
    private static readonly Dictionary<string, Func<bool>> Checks = Build();

    public static IEnumerable<object[]> Names => Checks.Keys.Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(Names))]
    public void Check(string name) => Assert.True(Checks[name](), name);

    private static Dictionary<string, Func<bool>> Build()
    {
        var map = new Dictionary<string, Func<bool>>();
        void Check(string name, Func<bool> f) => map[name] = f;
        var from = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc); var to = new DateTime(2027, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        string Ev(string start, string extra = "") => "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:t1\r\n" + start + "\r\nDTEND:20261116T210000Z\r\nSUMMARY:SSTV Series 35\r\n" + extra + "END:VEVENT\r\nEND:VCALENDAR\r\n";
        Check("empty string", () => IssEventParser.ParseIcs("", from, to).Count == 0);
        Check("garbage text", () => IssEventParser.ParseIcs("hello\0\0 world <html>", from, to).Count == 0);
        Check("truncated event (no END)", () => IssEventParser.ParseIcs("BEGIN:VEVENT\nDTSTART:20261116T200000Z\nSUMMARY:x", from, to).Count == 0);
        Check("event without DTSTART", () => IssEventParser.ParseIcs("BEGIN:VEVENT\nSUMMARY:x\nEND:VEVENT", from, to).Count == 0);
        Check("bad date", () => IssEventParser.ParseIcs(Ev("DTSTART:notadate"), from, to).Count == 0);
        Check("UTC date", () => IssEventParser.ParseIcs(Ev("DTSTART:20261116T200000Z"), from, to) is { Count: 1 } l && l[0].StartUtc == new DateTime(2026, 11, 16, 20, 0, 0, DateTimeKind.Utc));
        Check("TZID winter (Rome, +1h): 20:00 local = 19:00 UTC", () => IssEventParser.ParseIcs(Ev("DTSTART;TZID=Europe/Rome:20261116T200000"), from, to) is { Count: 1 } l && l[0].StartUtc.Hour == 19);
        Check("TZID summer (Rome, +2h): 20:00 local = 18:00 UTC", () => IssEventParser.ParseIcs(Ev("DTSTART;TZID=Europe/Rome:20260715T200000").Replace("DTEND:20261116T210000Z", "DTEND:20260715T230000Z"), from, to) is { Count: 1 } l && l[0].StartUtc.Hour == 18);
        Check("TZID inside DST gap (Rome 2026-03-29 02:30) does not crash", () => IssEventParser.ParseIcs(Ev("DTSTART;TZID=Europe/Rome:20260329T023000").Replace("DTEND:20261116T210000Z", "DTEND:20260329T040000Z"), from, to).Count <= 1);
        Check("unknown TZID does not crash", () => IssEventParser.ParseIcs(Ev("DTSTART;TZID=Mars/Olympus:20261116T200000"), from, to).Count <= 1);
        Check("folded lines + escapes", () => IssEventParser.ParseIcs("BEGIN:VEVENT\r\nDTSTART:20261116T200000Z\r\nSUMMARY:SSTV Ser\r\n ies 35, test\r\nEND:VEVENT\r\n", from, to).Count == 1);
        Check("huge description (200 kB) is trimmed", () => IssEventParser.ParseIcs("BEGIN:VEVENT\nDTSTART:20261116T200000Z\nSUMMARY:SSTV\nDESCRIPTION:" + new string('a', 200000) + "\nEND:VEVENT", from, to) is { Count: 1 } l && l[0].Description.Length < 500);
        Check("event outside the window is dropped", () => IssEventParser.ParseIcs(Ev("DTSTART:20301116T200000Z").Replace("20261116T210000Z", "20301116T210000Z"), from, to).Count == 0);
        Check("AMSAT: empty", () => IssEventParser.ParseAmsat("").Blocks.Count == 0);
        Check("AMSAT: garbage", () => { IssEventParser.ParseAmsat("<<<>>> \0 \u00ff random 123 456"); return true; });
        Check("Merge with empty lists", () => IssEventParser.Merge(new(), new List<IssEventParser.AmsatBlock>()).Count == 0);
        Check("orbit: empty TLE -> null", () => IssOrbitCalc.From("", "", null) == null);
        Check("orbit: garbage TLE does not crash", () => { IssOrbitCalc.From("1 xxxx", "2 yyyy", null); return true; });
        Check("frequency table loads, all rows have id+source", () => { var t = IssFrequencyTable.Load(); return t.Entries.Count >= 10 && t.Entries.All(e => e.Id.Length > 0 && e.SourceUrl.StartsWith("http")); });
        Check("frequency ids unique", () => { var t = IssFrequencyTable.Load(); return t.Entries.Select(e => e.Id).Distinct().Count() == t.Entries.Count; });
        Check("modules: ids unique", () => { var m = IssInfoData.Modules; return m.Modules.Select(x => x.Id).Distinct().Count() == m.Modules.Count; });
        Check("history sorted by date", () => { var d = IssInfoData.History.Events.Select(e => e.Date).Where(x => x.Length == 10).ToList(); return d.SequenceEqual(d.OrderBy(x => x, StringComparer.Ordinal)); });
        Check("sun altitude sane (noon equator equinox ~ +90)", () => { var a = IssVisibilityCalc.SunAltitudeDeg(new DateTime(2026, 3, 20, 12, 0, 0, DateTimeKind.Utc), 0, 0); return a > 80; });
        Check("sun altitude sane (midnight equator ~ -90)", () => { var a = IssVisibilityCalc.SunAltitudeDeg(new DateTime(2026, 3, 20, 0, 0, 0, DateTimeKind.Utc), 0, 0); return a < -80; });
        return map;
    }
}
