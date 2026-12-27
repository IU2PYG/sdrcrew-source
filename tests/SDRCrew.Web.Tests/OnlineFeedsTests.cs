using System;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Assistant;
using SDRCrew.Web.Services.Online;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class OnlineFeedsTests
    {
        private static SwlReport Report() => new()
        {
            Utc = new DateTime(2026, 12, 27, 7, 30, 0, DateTimeKind.Utc), Mhz = 14.0755, Mode = "FT8", Call = "K1ABC", Working = "G4XYZ", Rst = "-12",
        };

        [Fact]
        public void Contest_periods_are_read_with_the_right_year()
        {
            var today = new System.DateTime(2026, 12, 27);
            var one = Assert.Single(ContestCalendar.ParsePeriods("0000Z-2359Z, Dec 27", today));
            Assert.Equal(new System.DateTime(2026, 12, 27, 23, 59, 0), one.End);
            var long_ = Assert.Single(ContestCalendar.ParsePeriods("1800Z, Jan 2 to 2400Z, Jan 3", today));
            Assert.Equal(new System.DateTime(2027, 1, 2, 18, 0, 0), long_.Start);
            Assert.Equal(new System.DateTime(2027, 1, 4), long_.End);
            var two = ContestCalendar.ParsePeriods("1400Z-1700Z, Jan 1 (144) and 1700Z-1800Z, Jan 1 (432)", today);
            Assert.Equal(new[] { "144", "432" }, new[] { two[0].Note, two[1].Note });
            var night = Assert.Single(ContestCalendar.ParsePeriods("2300Z-0100Z, Dec 31", today));
            Assert.Equal(new System.DateTime(2027, 1, 1, 1, 0, 0), night.End);
            var over = Assert.Single(ContestCalendar.ParsePeriods("1200Z, Dec 31 to 1200Z, Jan 1", today));
            Assert.Equal(new System.DateTime(2027, 1, 1, 12, 0, 0), over.End);
        }

        [Fact]
        public void A_preview_picture_may_sit_on_the_platform_of_the_site()
        {
            static string Meta(string url) => "<meta property=\"og:image\" content=\"" + url + "\">";
            Assert.NotNull(DxNews.PictureOf("https://mt-shortwave.blogspot.com/a.html", Meta("https://blogger.googleusercontent.com/img/x.jpg")));
            Assert.NotNull(DxNews.PictureOf("https://swling.com/a/", Meta("https://i0.wp.com/swling.com/blog/x.jpg")));
            Assert.Null(DxNews.PictureOf("https://swling.com/a/", Meta("https://i0.wp.com/other.example/x.jpg")));
        }

        [Fact]
        public void Cluster_spot_is_read_with_east_positive_longitude()
        {
            var s = Assert.Single(DxCluster.Parse("[{\"dx_call\":\"KB1EFS\",\"frequency\":7074.0,\"time\":\"2026-12-27T07:16:16\",\"de_call\":\"F5NTV-@\",\"info\":null,\"dx_country\":\"United States\",\"dx_latitude\":42.38,\"dx_longitude\":71.65}]"));
            Assert.Equal(("40m", "FT8", "F5NTV"), (s.Band, s.Mode, s.Spotter));
            Assert.Equal(-71.65, s.Lon, 2);
            var command = CommandParser.Parse(DxCluster.TuneCommand(s));
            Assert.Equal(CommandKind.Tune, command.Kind);
            Assert.Equal(7_074_000, command.FrequencyHz);
        }

        [Theory]
        [InlineData(14025, "", "CW")]
        [InlineData(14200, "", "SSB")]
        [InlineData(3773, "tnx SSB", "SSB")]
        [InlineData(14074.5, "", "FT8")]
        public void Mode_is_taken_from_comment_or_band_plan(double khz, string info, string mode) => Assert.Equal(mode, DxCluster.GuessMode(khz, info));

        [Fact]
        public void News_item_is_plain_text_and_keeps_only_web_links()
        {
            var items = DxNews.Parse("x", "<rss><channel><item><title>A &amp; B</title><link>https://example.org/a</link><pubDate>Thu, 24 Dec 2026 08:17:00 -0600</pubDate><description>&lt;p&gt;Hello  &lt;b&gt;world&lt;/b&gt;&lt;/p&gt;</description></item><item><title>bad</title><link>file:///c:/x</link></item></channel></rss>");
            var i = Assert.Single(items);
            Assert.Equal(("A & B", "Hello world"), (i.Title, i.Summary));
            Assert.Equal(14, i.Utc.Hour);
        }

        [Fact]
        public void Article_picture_is_taken_only_from_the_same_site()
        {
            Assert.Equal("https://www.dx-world.net/a.jpg", DxNews.PictureOf("https://www.dx-world.net/x/", "<meta property=\"og:image\" content=\"https://www.dx-world.net/a.jpg\" />"));
            Assert.Equal("https://www.arrl.org/img/130x97/exact/News/a%20b.jpg", DxNews.PictureOf("https://www.arrl.org/news/view/x", "<img src=\"/img/130x97/exact/News/a b.jpg\">"));
            Assert.Null(DxNews.PictureOf("https://www.dx-world.net/x/", "<meta property=\"og:image\" content=\"https://tracker.example/a.jpg\">"));
        }

        [Fact]
        public void Dx_calendar_reads_dates_and_operations()
        {
            Assert.Equal((new System.DateTime(2026, 11, 26), new System.DateTime(2027, 1, 6)), DxCalendar.ParseDates("Nov 26, 2026-Jan 6, 2027"));
            Assert.Equal((new System.DateTime(2027, 1, 1), new System.DateTime(2027, 1, 15)), DxCalendar.ParseDates("Jan 1-15, 2027"));
            Assert.Equal((new System.DateTime(2026, 11, 8), new System.DateTime(2026, 12, 29)), DxCalendar.ParseDates("Nov 8-Dec 29, 2026"));
            Assert.Null(DxCalendar.ParseDates("soon"));
            var xml = "<?xml version=\"1.0\" ?><rss><channel><item><description>\nNov 8-Dec 29, 2026 --\nUganda --\n5X7W --\nQSL: LoTW --\nSource: TDDX (Oct 26, 2026) --\nBy SM0HPL; 80-10m\n</description><link>https://www.qrz.com/db/5X7W</link></item></channel></rss>";
            var op = Assert.Single(DxCalendar.Parse(xml));
            Assert.Equal(("5X7W", "Uganda", "LoTW", "By SM0HPL; 80-10m"), (op.Call, op.Entity, op.QslVia, op.Info));
            Assert.True(op.Matches("5x7w/p"));
            Assert.False(op.Matches("5X1Q"));
            Assert.True((op with { Call = "OX" }).Matches("OX3LX"));
        }

        [Fact]
        public void Kp_forecast_tells_measured_from_predicted()
        {
            var kp = Propagation.ParseKp("[{\"time_tag\":\"2026-12-27T00:00:00\",\"kp\":1.33,\"observed\":\"observed\"},{\"time_tag\":\"2026-12-28T00:00:00\",\"kp\":5,\"observed\":\"predicted\"}]");
            Assert.Equal(2, kp.Count);
            Assert.False(kp[0].Predicted);
            Assert.True(kp[1].Predicted);
            Assert.Equal(5, kp[1].Kp);
        }

        [Fact]
        public void Propagation_data_and_band_table_are_read()
        {
            var d = Propagation.Parse("<?xml version=\"1.0\"?><solar><solardata><solarflux>92</solarflux><kindex> 1</kindex><muf>NoRpt</muf><calculatedconditions><band name=\"80m-40m\" time=\"day\">Fair</band><band name=\"80m-40m\" time=\"night\">Good</band></calculatedconditions></solardata></solar>");
            Assert.Equal(("92", "1", ""), (d.Sfi, d.K, d.Muf));
            Assert.Equal(2, d.Bands.Count);
            Assert.False(d.Bands[1].Day);
        }

        [Fact]
        public void Sun_is_over_the_southern_tropic_at_the_december_solstice()
        {
            var sun = SunPosition.SubSolar(new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc));
            Assert.InRange(sun.Lat, -23.5, -23.3);
            Assert.InRange(sun.Lon, -1.5, 1.5);
            Assert.True(SunPosition.Elevation(-23.4, 0, sun) > 85);
        }

        [Fact]
        public void Adif_record_carries_what_eqsl_requires()
        {
            var r = Eqsl.Record(Report());
            foreach (var part in new[] { "<CALL:5>K1ABC", "<QSO_DATE:8>20261227", "<TIME_ON:4>0730", "<BAND:3>20M", "<MODE:3>FT8", "<RST_SENT:3>-12", "<EOR>" }) Assert.Contains(part, r);
            Assert.Contains("SWL report: heard K1ABC working G4XYZ", r);
            Assert.Equal(("MFSK", "FT4"), Eqsl.AdifMode("FT4"));
            Assert.Null(Eqsl.Check(Report()));
            var wrong = Report(); wrong.Call = "CQ";
            Assert.NotNull(Eqsl.Check(wrong));
        }

        [Theory]
        [InlineData("<!-- Reply form eQSL.cc ADIF Real-time Interface -->\r\n<BODY>Result: 1 out of 1 records added<BR></BODY>", EqslOutcome.Sent)]
        [InlineData("<BODY>Warning: Y=2026 M=12 D=27 Bad record: Duplicate<BR>Result: 0 out of 1 records added<BR></BODY>", EqslOutcome.Duplicate)]
        [InlineData("<BODY>Error: No match on eQSL_User/eQSL_Pswd<BR></BODY>", EqslOutcome.BadLogin)]
        [InlineData("<BODY>Warning: Y=2026 M=12 D=27 Bad Mode: XYZ<BR>Result: 0 out of 1 records added</BODY>", EqslOutcome.Rejected)]
        [InlineData("<BODY>Error: The system is down until 10</BODY>", EqslOutcome.Unavailable)]
        [InlineData("<html>?</html>", EqslOutcome.Unavailable)]
        public void Eqsl_reply_is_understood(string html, EqslOutcome outcome) => Assert.Equal(outcome, Eqsl.ParseAnswer(html).Outcome);

        [Fact]
        public void Zone_filter_selects_by_continent_and_cq_zone()
        {
            var none = System.Array.Empty<string>();
            Assert.Equal((15, "EU"), SDRCrew.Web.Services.CallsignCountry.Zone("IK2ABC"));
            Assert.Equal((25, "AS"), SDRCrew.Web.Services.CallsignCountry.Zone("JA1XYZ"));
            Assert.True(SwlZoneFilter.Allows("JA1XYZ", none, ""));
            Assert.False(SwlZoneFilter.Allows("JA1XYZ", new[] { "AS" }, ""));
            Assert.True(SwlZoneFilter.Allows("JA1XYZ", none, "14-15, 25"));
            Assert.False(SwlZoneFilter.Allows("IK2ABC", none, "25"));
            Assert.False(SwlZoneFilter.Allows("IK2ABC", none, "abc"));
            Assert.Null(SwlZoneFilter.ParseZones("41"));
        }

        [Fact]
        public void Automatic_reports_are_one_per_station_band_mode_and_capped()
        {
            var path = Path.Combine(Path.GetTempPath(), "swl_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var log = new SwlLog(path);
                SwlReport At(string call) { var r = Report(); r.Call = call; r.Utc = DateTime.UtcNow.AddMinutes(-1); return r; }
                Assert.True(log.AddAutomatic(At("K1ABC"), 2));
                Assert.False(log.AddAutomatic(At("K1ABC"), 2));
                Assert.True(log.AddAutomatic(At("K2ABC"), 2));
                Assert.False(log.AddAutomatic(At("K3ABC"), 2));
                Assert.Equal(2, new SwlLog(path).All().Count);
            }
            finally { File.Delete(path); }
        }
    }
}
