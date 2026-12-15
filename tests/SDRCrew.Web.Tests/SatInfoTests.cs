using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class SatInfoTests
    {
        // Every satellite that the catalogue ships with must have a card: text, launch date and site from the embedded SATCAT snapshot.
        // the catalogue's own list, without the amateur satellites that SatNOGS adds at run time (they vary from one machine to the next)
        private static System.Collections.Generic.IEnumerable<SatTarget> BuiltIn() =>
            SatCatalog.Targets.Except(SatCatalog.DynamicHam).Where(t => t.Norad > 0 && !t.Archive);

        [Fact]
        public void Every_built_in_satellite_has_a_complete_card()
        {
            var targets = BuiltIn().GroupBy(t => t.Norad).Select(g => g.First()).ToList();
            Assert.True(targets.Count >= 55);
            foreach (var t in targets)
            {
                Assert.True(SatInfoData.HasEntry(t.Norad), $"no card text for {t.Name} ({t.Norad})");
                var c = SatInfoData.Build(t.Norad, t.Name);
                Assert.True(c.Mission.Length > 20, $"empty mission for {t.Name}");
                Assert.Matches(@"^\d{4}-\d{2}-\d{2}$", c.LaunchDate);
                Assert.NotEmpty(c.LaunchSite);
                Assert.NotEmpty(c.Country);
            }
        }

        [Fact]
        public void Snapshot_names_match_the_catalogue()
        {
            // the NORAD number in the catalogue must really be the satellite we say it is: the SATCAT name shares its first word with ours
            foreach (var t in BuiltIn())
            {
                var s = SatInfoData.Snapshot(t.Norad); Assert.NotNull(s);
                static string[] Tok(string n) => n.ToUpperInvariant().Split(new[] { ' ', '(', ')', '-', '·', '&', '/' }, System.StringSplitOptions.RemoveEmptyEntries);
                var ours = Tok(t.Name).Where(x => x.Length >= 2 && x != "FT4").ToArray(); var theirs = Tok(s!.Name);
                static string Compact(string n) => new string(n.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
                Assert.True(ours.Any(x => theirs.Contains(x)) || Compact(t.Name).Contains(Compact(s.Name.Split(' ')[0])), $"{t.Name} vs {s.Name} ({t.Norad})");
            }
        }

        [Fact]
        public void Unknown_satellite_has_no_card_and_no_invented_facts()
        {
            var c = SatInfoData.Build(999999, "TEST");
            Assert.False(c.Curated); Assert.Equal("", c.LaunchDate); Assert.Equal("", c.Mission); Assert.Equal("TEST", c.Name);
        }

        [Fact]
        public void Every_photo_exists_and_has_an_allowed_licence()
        {
            var dir = System.AppContext.BaseDirectory;
            while (dir != null && !System.IO.Directory.Exists(System.IO.Path.Combine(dir, "src", "SDRCrew.Desktop", "Assets", "Satellites"))) dir = System.IO.Path.GetDirectoryName(dir);
            Assert.NotNull(dir);
            var assets = System.IO.Path.Combine(dir!, "src", "SDRCrew.Desktop", "Assets", "Satellites");
            var allowed = new[] { "public domain", "cc0", "cc by", "cc-by" };
            int n = 0;
            foreach (var t in BuiltIn())
            {
                var p = SatInfoData.Build(t.Norad, t.Name).Photo; if (p == null) continue; n++;
                Assert.True(System.IO.File.Exists(System.IO.Path.Combine(assets, p.File)), $"missing photo {p.File} ({t.Name})");
                Assert.NotEmpty(p.Credit);
                Assert.True(allowed.Any(a => p.License.ToLowerInvariant().Contains(a)), $"licence '{p.License}' of {t.Name} is not in the allow-list");
            }
            Assert.True(n >= 25, $"only {n} photos");
        }
        [Fact]
        public void Orbit_shape_comes_from_the_tle()
        {
            var iss = SDRCrew.Web.Services.Satellite.OrbitShape.FromTle("1 25544U 98067A   08264.51782528 -.00002182  00000-0 -11606-4 0  2927", "2 25544  51.6416 247.4627 0006703 130.5360 325.0288 15.72125391563537")!;
            Assert.InRange(iss.PerigeeKm, 330, 360); Assert.InRange(iss.ApogeeKm, 340, 370); Assert.InRange(iss.PeriodMin, 91, 92.5); Assert.Equal(51.6416, iss.InclinationDeg, 3);
            Assert.False(iss.ReentrySoon);
            var low = SDRCrew.Web.Services.Satellite.OrbitShape.FromTle("1 99999U 00000A   26340.50000000  .00000000  00000-0  00000-0 0  9999", "2 99999  97.0000 100.0000 0010000  90.0000   0.0000 16.20000000    10")!;
            Assert.True(low.ReentrySoon);
            Assert.Null(SDRCrew.Web.Services.Satellite.OrbitShape.FromTle("x", "y"));
        }
    }
}
