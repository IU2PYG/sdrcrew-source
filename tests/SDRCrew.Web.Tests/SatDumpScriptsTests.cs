using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class SatDumpScriptsTests
    {
        [Fact]
        public void Every_embedded_composite_parses_and_renders_when_all_channels_exist()
        {
            var failures = new List<string>();
            var total = 0;
            var data = Enumerable.Range(0, 16).Select(i => i / 15f).ToArray();
            var kelvin = Enumerable.Range(0, 16).Select(i => 200f + i * 8).ToArray();
            // seen from the Meteosat position at noon
            var place = new GeoRef { Width = 4, Height = 4, Utc = new DateTime(2026, 6, 21, 12, 0, 0, DateTimeKind.Utc), Geos = new(0, 13642337.0 / 1000, 13642337.0 / 1000, 3, 3) };
            var any = new SatDumpScripts.Channel { Width = 4, Height = 4, Raw = () => data, Kelvin = () => kelvin, Radiance = () => data, Geo = place, Wavenumber = 930 };
            foreach (var (instrument, list) in SatDumpScripts.Composites)
                foreach (var (name, expression) in list)
                {
                    total++;
                    var channels = Regex.Matches(expression, @"\bc?ch(\w+)|=\s*\(\s*(\w+)\s*,")
                        .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Distinct().ToDictionary(c => c, _ => any);
                    try { if (SatDumpScripts.Render(expression, channels) == null) failures.Add($"{instrument}/{name}: nothing"); }
                    catch (Exception e) { failures.Add($"{instrument}/{name}: {e.Message}"); }
                }
            Assert.True(total > 300, total.ToString());
            Assert.True(failures.Count == 0, $"{failures.Count}/{total}: " + string.Join(" | ", failures.Take(8)));
        }

        [Fact]
        public void Channel_pictures_of_a_folder_become_composites()
        {
            var dir = Path.Combine(Path.GetTempPath(), "comp_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                for (var c = 1; c <= 9; c++)
                    PngWriter.Save(Path.Combine(dir, $"virr_ch{c}.png"), Enumerable.Range(0, 64).Select(i => (byte)(i * 4 + c)).ToArray(), 8, 8, 1);
                var files = SatDumpScripts.ApplyToFolder(dir);
                Assert.NotEmpty(files);
                Assert.All(files, f => Assert.True(File.Exists(f)));
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void Geostationary_positions_go_back_and_forth()
        {
            var g = new GeoRef { Width = 3712, Height = 3712, Geos = new(9.5, 13642337, 13642337, 1856, 1856) };
            var centre = g.Inverse(1855, 1855)!.Value;
            Assert.Equal(0, centre.Lat, 6);
            Assert.Equal(9.5, centre.Lon, 6);
            foreach (var (lat, lon) in new[] { (45.0, 9.0), (-33.9, 18.4), (60.0, -20.0) })
            {
                var p = g.Forward(lat, lon)!.Value;
                var back = g.Inverse(p.Column, p.Line)!.Value;
                Assert.Equal(lat, back.Lat, 2);
                Assert.Equal(lon, back.Lon, 2);
            }
            // Rome is north of the centre (smaller line) and east of it (larger column)
            var rome = g.Forward(41.9, 12.5)!.Value;
            Assert.True(rome.Line < 1855 && rome.Column > 1855);
            Assert.Null(g.Forward(0, 189.5));       // the far side of the Earth
            Assert.Null(g.Inverse(0, 0));           // the corner looks into space
        }

        [Fact]
        public void The_navigation_header_of_an_HRIT_file_is_read()
        {
            var header = new byte[48];
            System.Text.Encoding.ASCII.GetBytes("GEOS(+140.70)".PadRight(32)).CopyTo(header, 0);
            void Put(int at, int v) { header[at] = (byte)(v >> 24); header[at + 1] = (byte)(v >> 16); header[at + 2] = (byte)(v >> 8); header[at + 3] = (byte)v; }
            Put(32, 20466275); Put(36, 20466275); Put(40, 2750); Put(44, -200);
            var g = GeoRef.FromXritNavigation(header, 5500, 550, null)!.Geos!;
            Assert.Equal((140.7, 20466275.0, 2750.0, -200.0), (g.SubLon, g.Cfac, g.Coff, g.Loff));
            Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 1, DateTimeKind.Utc), GeoRef.XritTime(new byte[] { 0x40, 0x61, 0x05, 0, 0, 3, 0xE8 }));
        }

        [Fact]
        public void A_geostationary_picture_becomes_a_map()
        {
            var dir = Path.Combine(Path.GetTempPath(), "geo_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var g = new GeoRef { Width = 464, Height = 464, Geos = new(0, 13642337.0 / 8, 13642337.0 / 8, 232, 232) };
                var png = g.ToMap(Enumerable.Repeat((byte)100, 464 * 464).ToArray(), 464, 464, 1, Path.Combine(dir, "m.png"))!;
                var map = PngReader.Read(File.ReadAllBytes(png));
                Assert.InRange((double)map.Width / map.Height, 0.9, 1.1);
                Assert.Equal(100 / 255.0, map.Samples[(map.Height / 2 * map.Width + map.Width / 2 + 7) * 3], 2);
                Assert.True(File.Exists(Path.ChangeExtension(png, ".tif")));
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void Sun_angle_radiance_and_map_follow_the_place_and_the_hour()
        {
            // one pixel straight below a satellite on the Greenwich meridian, on the equator
            SatDumpScripts.Channel At(int hour) => new()
            {
                Width = 1, Height = 1, Raw = () => new[] { 0.5f }, Radiance = () => new[] { 10f }, Kelvin = () => new[] { 300f }, Wavenumber = 930,
                Geo = new GeoRef { Width = 1, Height = 1, Utc = new DateTime(2026, 3, 20, hour, 0, 0, DateTimeKind.Utc), Geos = new(0, 13642337, 13642337, 1, 1) },
            };
            double Value(string expression, int hour) => SatDumpScripts.Render(expression, new Dictionary<string, SatDumpScripts.Channel> { ["1"] = At(hour) })!.Value.Pixels[0] / 255.0;
            Assert.InRange(Value("s=(1, sun_angle, 0, 90); s", 12), 0.95, 1.0);
            Assert.Equal(0, Value("s=(1, sun_angle, 0, 90); s", 0));
            Assert.Equal(0.5, Value("a=(1, reflective_radiance, 0, 20); a", 0), 2);
            Assert.InRange(Value("a=(1, sun_angle_compensated_reflective_radiance, 0, 20); a", 12), 0.49, 0.52);
            Assert.Equal(0, Value("a=(1, sun_angle_compensated_reflective_radiance, 0, 20); a", 0));
            // a body at 300 K radiates about 117 mW/m²/sr/cm⁻¹ at 930 cm⁻¹
            Assert.Equal(117.0 / 200, Value("e=(1, emissive_radiance, 0, 200); e", 0), 1);
            // the night map at 0° N 0° E is dark sea
            Assert.True(Value("c=(1, sun_angle, 0, 90); bm=equp(maps/nasa_night.jpg); bm(2) + c * 0", 0) < 0.3);
        }
    }
}
