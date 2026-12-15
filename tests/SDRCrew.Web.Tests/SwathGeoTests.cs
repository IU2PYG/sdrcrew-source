using System;
using System.Collections.Generic;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class SwathGeoTests
    {
        private static string Cs(string l) { var s = 0; foreach (var c in l) { if (char.IsDigit(c)) s += c - '0'; else if (c == '-') s++; } return l + (s % 10); }
        // a Metop-like sun-synchronous orbit (epoch 2026-12-06 12:00 UTC)
        private static (string, string) Tle() => (Cs("1 38771U 12049A   26340.50000000  .00000000  00000-0  00000-0 0  999"), Cs("2 38771  98.7000 100.0000 0001000  90.0000   0.0000 14.21500000    1"));
        private static readonly DateTime Epoch = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

        private static double Km(double la0, double lo0, double la1, double lo1)
        {
            double r = Math.PI / 180, dla = (la1 - la0) * r, dlo = (lo1 - lo0) * r;
            var a = Math.Sin(dla / 2) * Math.Sin(dla / 2) + Math.Cos(la0 * r) * Math.Cos(la1 * r) * Math.Sin(dlo / 2) * Math.Sin(dlo / 2);
            return 2 * 6371 * Math.Asin(Math.Sqrt(a));
        }

        // lines every 8/3 s around the moment the nadir is over Italy
        private static List<DateTime> PassOverItaly()
        {
            var (t1, t2) = Tle();
            var minutes = Enumerable.Range(0, 4320 * 2).Select(m => Epoch.AddSeconds(m * 10.0)).ToList();
            var (lat, lon) = SwathGeo.Locate(minutes, t1, t2, new[] { 0.0 });
            var hit = Enumerable.Range(0, minutes.Count).First(i => lat[i][0] is > 36 and < 52 && lon[i][0] is > -2 and < 24);
            var start = minutes[hit].AddSeconds(-300);
            return Enumerable.Range(0, 225).Select(i => start.AddSeconds(i * 8.0 / 3)).ToList();
        }

        [Fact]
        public void Mhs_swath_is_about_2200_km_wide_and_centred_on_the_ground_track()
        {
            var (t1, t2) = Tle(); var times = PassOverItaly();
            var ang = SwathGeo.Angles(90, 10.0 / 9);                  // MHS: 90 views, 1.111 degrees apart
            var (lat, lon) = SwathGeo.Locate(times, t1, t2, ang);
            var mid = times.Count / 2;
            var width = Km(lat[mid][0], lon[mid][0], lat[mid][89], lon[mid][89]);
            Assert.InRange(width, 2000, 2400);
            // the two middle views straddle the nadir: the subsatellite point is within one view (about 16 km) of their mean
            var nadir = SwathGeo.Locate(new[] { times[mid] }, t1, t2, new[] { 0.0 });
            Assert.True(Km(nadir.Lat[0][0], nadir.Lon[0][0], (lat[mid][44] + lat[mid][45]) / 2, (lon[mid][44] + lon[mid][45]) / 2) < 10);
            // flipping the scan mirrors the swath: the first view is on the other side
            var (lat2, lon2) = SwathGeo.Locate(times, t1, t2, ang, 0, true);
            Assert.True(Km(lat[mid][0], lon[mid][0], lat2[mid][0], lon2[mid][0]) > 2000);
            Assert.True(Km(lat[mid][0], lon[mid][0], lat2[mid][89], lon2[mid][89]) < 5);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Scan_direction_is_recovered_from_the_coastline(bool truth)
        {
            var (t1, t2) = Tle(); var times = PassOverItaly();
            var ang = SwathGeo.Angles(90, 10.0 / 9);
            var (lat, lon) = SwathGeo.Locate(times, t1, t2, ang, 0, truth);
            // synthetic picture: bright where a coastline vertex lies in the same 0.3 degree cell (a land/sea style edge)
            var cells = new HashSet<(int, int)>();
            foreach (var line in SwathGeo.Coastlines()) foreach (var (lo, la) in line) cells.Add(((int)Math.Floor(lo / 0.3), (int)Math.Floor(la / 0.3)));
            var img = new byte[times.Count * 90];
            for (var i = 0; i < times.Count; i++) for (var k = 0; k < 90; k++)
                img[i * 90 + k] = !double.IsNaN(lat[i][k]) && cells.Contains(((int)Math.Floor(lon[i][k] / 0.3), (int)Math.Floor(lat[i][k] / 0.3))) ? (byte)220 : (byte)40;
            var r = SwathGeo.PickFlip(times, img, 90, t1, t2, ang);
            Assert.NotNull(r);
            Assert.Equal(truth, r!.Value.Flip);
            Assert.True(Math.Max(r.Value.ScoreFalse, r.Value.ScoreTrue) > 1.5 * Math.Min(r.Value.ScoreFalse, r.Value.ScoreTrue));
        }

        [Fact]
        public void Metop_packet_time_is_read_from_the_cds_header()
        {
            var p = new byte[20]; p[6] = 0x00; p[7] = 0x10; p[8] = 0; p[9] = 0x01; p[10] = 0x00; p[11] = 0x00;     // day 16, 65536 ms
            Assert.Equal(new DateTime(2000, 1, 17, 0, 1, 5, 536, DateTimeKind.Utc), SwathGeo.MetopTime(p));
            Assert.Null(SwathGeo.MetopTime(new byte[20]));
        }
        [Fact]
        public void Tle_epoch_is_read_from_the_first_line()
        {
            var (l1, _) = Tle();
            Assert.Equal(new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc), SwathGeo.TleEpoch(l1));
            Assert.Null(SwathGeo.TleEpoch("short"));
        }
    }
}
