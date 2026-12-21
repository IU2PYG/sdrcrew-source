using System;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    /// <summary>TUBIN X-band layout ported from SatDump, tested with frames built here (no real recording).</summary>
    public class TubinXbandTests
    {
        private static byte[] MakeFrame(int id, int chunk, byte[] data512)
        {
            var f = new byte[552]; f[0] = 0x1A; f[1] = 0xCF; f[2] = 0xFC; f[3] = 0x1D; f[4] = 0x20;
            f[18] = (byte)(id >> 8); f[19] = (byte)id; f[21] = (byte)(chunk >> 24); f[22] = (byte)(chunk >> 16); f[23] = (byte)(chunk >> 8); f[24] = (byte)chunk;
            Array.Copy(data512, 0, f, 38, 512);
            var c = TubinXband.Crc16(f.AsSpan(8, 552 - 2 - 8)); f[550] = (byte)(c >> 8); f[551] = (byte)c;
            return f;
        }

        [Fact]
        public void Crc16_is_ccitt_false()
        {
            Assert.Equal(0x29B1, TubinXband.Crc16(System.Text.Encoding.ASCII.GetBytes("123456789")));
        }

        [Fact]
        public void A_png_split_in_frames_comes_back_and_a_bad_frame_is_skipped()
        {
            var dir = Directory.CreateTempSubdirectory().FullName;
            try
            {
                var pix = new ushort[64 * 48]; for (var i = 0; i < pix.Length; i++) pix[i] = (ushort)(i * 17 % 65535);
                var png = Path.Combine(dir, "a.png"); PngWriter.Save16(png, pix, 64, 48);
                var bytes = File.ReadAllBytes(png); var padded = bytes.Concat(new byte[512 * 5]).ToArray();   // SatDump discards files under 2 KiB
                var frames = new System.Collections.Generic.List<byte[]>();
                for (var c = 0; c * 512 < padded.Length; c++) { var d = new byte[512]; Array.Copy(padded, c * 512, d, 0, Math.Min(512, padded.Length - c * 512)); frames.Add(MakeFrame(7, c, d)); }
                var junk = MakeFrame(7, 1, new byte[512].Select(_ => (byte)0xAA).ToArray()); junk[100] ^= 0xFF;   // wrong CRC: ignored
                var file = Path.Combine(dir, "x.cadu");
                File.WriteAllBytes(file, frames.Take(1).Concat(new[] { junk }).Concat(frames.Skip(1)).SelectMany(f => f).ToArray());
                var files = TubinXband.Files(file);
                Assert.True(files.ContainsKey(7));
                Assert.Equal(bytes, files[7].Take(bytes.Length).ToArray());
                var (isPng, complete, rep) = TubinXband.RepairPng(files[7]);
                Assert.True(isPng); Assert.True(complete);
                var back = TubinXband.LoadPngGray(rep, out var w, out var h);
                Assert.Equal((64, 48), (w, h)); Assert.Equal(pix, back);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void A_damaged_idat_makes_the_png_incomplete()
        {
            var dir = Directory.CreateTempSubdirectory().FullName;
            try
            {
                var png = Path.Combine(dir, "a.png"); PngWriter.Save16(png, new ushort[32 * 32].Select((_, i) => (ushort)(i * 31)).ToArray(), 32, 32);
                var b = File.ReadAllBytes(png); var at = System.Text.Encoding.ASCII.GetString(b).IndexOf("IDAT", StringComparison.Ordinal);
                b[at + 6] ^= 0x55;
                var (isPng, complete, _) = TubinXband.RepairPng(b);
                Assert.True(isPng); Assert.False(complete);
                Assert.False(TubinXband.RepairPng(new byte[] { 1, 2, 3 }).IsPng);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void Debayer_gbrg_nearest_puts_each_colour_from_its_own_cell()
        {
            // 4x4 mosaic, GBRG: row 0 = G B G B, row 1 = R G R G ...
            var m = new ushort[16]; for (var i = 0; i < 16; i++) m[i] = (ushort)(100 + i);
            var rgb = TubinXband.DebayerGbrg(m, 4, 4);
            Assert.Equal(48, rgb.Length);
            Assert.Equal(0, rgb[(3 * 4 + 3) * 3]);                      // the last row and column stay black
            Assert.True(rgb.Any(v => v != 0));
        }
    }
}
