using System;
using System.Buffers.Binary;
using System.IO;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class GeoCalibrationTests
    {
        [Fact]
        public void Gvar_temperature_tables_of_the_three_imagers()
        {
            Assert.Null(Gvar.TemperatureTable(12));
            foreach (var satellite in new[] { 13, 14, 15 })
            {
                var t = Gvar.TemperatureTable(satellite)!;
                Assert.Equal(4096, t.Length);
                Assert.InRange(t[500], 317.0f, 320.0f);            // 3.9 um, count 500: about 318 K
                Assert.InRange(t[2 * 1024 + 500], 180.0f, 340.0f); // 10.7 um
            }
        }

        [Fact]
        public void Svissr_calibration_is_rebuilt_by_majority_from_the_repeated_groups()
        {
            var block = new byte[25 * 1024];
            for (var i = 0; i < 64; i++) BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(256 + i * 4), (uint)(i * 1_500_000));
            for (var c = 0; c < 4; c++)
                for (var i = 0; i < 1024; i++) BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(1280 + 4096 * c + i * 4), (uint)((180 + c + i * 0.1) * 1000));

            var calibration = new Svissr.Calibration();
            var noise = new Random(1);
            for (var copy = 0; copy < 5; copy++)
                for (var g = 0; g < 25; g++)
                {
                    Assert.Null(copy == 0 ? calibration.Tables() : null);   // not all groups yet
                    var frame = new byte[Svissr.FrameBytes];
                    frame[193] = (byte)g;
                    block.AsSpan(g * 1024, 1024).CopyTo(frame.AsSpan(196 + 894));
                    if (copy < 2) for (var k = 0; k < 50; k++) frame[196 + 894 + noise.Next(1024)] ^= 0x10;   // two damaged copies of five
                    calibration.Push(frame);
                }

            var tables = calibration.Tables();
            Assert.NotNull(tables);
            var (visible, kelvin) = tables!.Value;
            Assert.Equal(0.15f, visible[10], 4);
            Assert.Equal(180f, kelvin[0][0], 2);
            Assert.Equal(183f + 100f, kelvin[3][1000], 2);
        }

        [Fact]
        public void Gvar_sounder_blocks_become_nineteen_pictures()
        {
            var sounder = new Gvar.Sounder();
            var files = new System.Collections.Generic.List<string>();
            var dir = Path.Combine(Path.GetTempPath(), "sounder_" + Guid.NewGuid().ToString("N"));
            try
            {
                for (var n = 0; n < 40; n++)
                {
                    var f = new byte[32786];
                    f[8 + 90 + 2] = 35;
                    for (var y = 0; y < 4; y++) BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(6112 + y * 2), (ushort)(100 + y));
                    for (var x = 0; x < 11; x++) BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(6120 + x * 2), (ushort)(1 + n * 11 + x));
                    for (var k = 0; k < 19 * 44; k++) BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(6466 + k * 2), 500);
                    sounder.Push(f, dir, files);
                }
                sounder.Save(dir, files);
                Assert.Equal(19, files.Count);
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        }

        [Fact]
        public void Iasi_imager_black_body_views_become_the_black_body_temperature()
        {
            var packet = new byte[800]; packet[1] = 180;
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(28), 290_000);
            Assert.Equal(290.0, MetopIasiImager.BlackBody(packet));

            var views = new System.Collections.Generic.List<MetopIasiImager.View>();
            ushort[] Flat(int v) { var p = new ushort[4096]; Array.Fill(p, (ushort)v); return p; }
            for (var n = 1; n <= 36; n++)
                views.Add(new MetopIasiImager.View(7, n, Flat(n is 35 or 36 ? 100 : n is 32 or 33 ? 3100 : n <= 30 ? 3100 : 0)) { Bbt = 290 });
            var dir = Path.Combine(Path.GetTempPath(), "iasi_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var files = MetopIasiImager.Save(views, dir);
                Assert.Contains(files, f => f.EndsWith("iasi_imager_temperatura.png"));
            }
            finally { Directory.Delete(dir, true); }
        }
    }
}
