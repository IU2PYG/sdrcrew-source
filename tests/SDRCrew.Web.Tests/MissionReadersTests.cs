using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    /// <summary>Layouts ported from SatDump (EarthCARE, GCOM-W1, Landsat TIRS, AIM CIPS): synthetic packets, no real recording exists.</summary>
    public class MissionReadersTests
    {
        private static byte[] Packet(int payloadBytes, int seqFlag = 3) { var p = new byte[6 + payloadBytes]; p[2] = (byte)(seqFlag << 6); return p; }

        [Fact]
        public void Unpack_reads_msb_first_words()
        {
            var w10 = MissionReaders.Unpack(new byte[] { 0xFF, 0xC0, 0x00, 0x00, 0x01 }, 0, 5, 10);
            Assert.Equal(new uint[] { 1023, 0, 0, 1 }, w10);
            var w12 = MissionReaders.Unpack(new byte[] { 0xAB, 0xCD, 0xEF }, 0, 3, 12);
            Assert.Equal(new uint[] { 0xABC, 0xDEF }, w12);
            Assert.Equal(new uint[] { 0x1FFFF }, MissionReaders.Unpack(new byte[] { 0xFF, 0xFF, 0x80 }, 0, 3, 17));
        }

        [Fact]
        public void Msi_closes_a_row_with_channel_seven()
        {
            var pk = new System.Collections.Generic.List<byte[]>();
            for (var id = 1; id <= 7; id++) { var p = Packet(802); p[6 + 19] = (byte)id; p[6 + 56] = 0x01; p[6 + 57] = (byte)id; pk.Add(p); }
            var ch = MissionReaders.Msi(pk);
            Assert.Equal(1, ch[0].Count); Assert.Equal(256 + 3, ch[2][0][0]); Assert.Equal(360, ch[6][0].Length);
        }

        [Fact]
        public void Atlid_takes_only_id_zero()
        {
            var a = Packet(460); a[6 + 23] = 0; a[6 + 28] = 0x12; a[6 + 29] = 0x34;
            var b = Packet(460); b[6 + 23] = 5;
            var rows = MissionReaders.Atlid(new[] { a, b });
            Assert.Single(rows); Assert.Equal(0x1234, rows[0][0]); Assert.Equal(216, rows[0].Length);
        }

        [Fact]
        public void Amsr2_sign_bit_and_pixel_position()
        {
            var a = Packet(1018, 0b01); a[6 + 10] = 0x08; a[6 + 11] = 0x05;      // sign set, value 5 -> 5 (<<4)
            a[6 + 10 + 2 * 20] = 0x00; a[6 + 10 + 2 * 20 + 1] = 0x07;            // pixel 1 channel 0: sign clear -> 2048 + 7
            var ch = MissionReaders.Amsr2(new[] { a });
            Assert.Equal(1, ch[0].Count);
            Assert.Equal(5 << 4, ch[0][0][0]); Assert.Equal((2048 + 7) << 4, ch[0][0][1]); Assert.Equal(243, ch[19][0].Length);
        }

        [Fact]
        public void Tirs_splits_three_channels_with_two_columns_each()
        {
            var p = Packet(5848); var at = 6 + 31;
            void Put(int word, int v) { var bit = word * 12; for (var b = 0; b < 12; b++) if (((v >> (11 - b)) & 1) != 0) p[at + (bit + b) / 8] |= (byte)(0x80 >> ((bit + b) % 8)); }
            Put(0, 100); Put(1941, 200); Put(647, 300); Put(2588, 400); Put(1294, 500); Put(3235, 600);
            var ch = MissionReaders.Tirs(new[] { p });
            Assert.Equal(100 << 4, ch[0][0][0]); Assert.Equal(200 << 4, ch[0][0][1]); Assert.Equal(300 << 4, ch[1][0][0]);
            Assert.Equal(400 << 4, ch[1][0][1]); Assert.Equal(500 << 4, ch[2][0][0]); Assert.Equal(600 << 4, ch[2][0][1]);
        }

        [Fact]
        public void Cips_ten_bit_root_compression_and_new_picture_at_pixel_zero()
        {
            var p = Packet(1018); p[6 + 13 + 11] = 10;                            // 10 bits, start pixel 0
            p[6 + 48] = 0xFF; p[6 + 49] = 0xC0;                                    // first word = 1023: (1023 - 511)^2 / 2 / 2 = 65536 -> clamped
            var imgs = MissionReaders.Cips(new[] { p }, 340, 170);
            Assert.Single(imgs);
            Assert.Equal(65535, imgs[0][0]);
        }

        [Fact]
        public void Cips_seventeen_bit_pixels_are_halved()
        {
            var p = Packet(1018); p[6 + 13 + 11] = 17; p[6 + 48] = 0x00; p[6 + 49] = 0x01; p[6 + 50] = 0x00;   // first 17-bit word = 0x00010 ... 
            var imgs = MissionReaders.Cips(new[] { p }, 340, 170);
            var w = MissionReaders.Unpack(p, 6 + 48, 968, 17)[0];
            Assert.Equal((int)(w / 2), imgs[0][0]);
        }
    }
}
