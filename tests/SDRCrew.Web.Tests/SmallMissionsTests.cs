using System;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class SmallMissionsTests
    {
        private static string[] Run(int size, int frames, Action<int, byte[]> fill)
        {
            var dir = Path.Combine(Path.GetTempPath(), "small_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "a.cadu");
            using (var f = File.Create(file))
                for (var i = 0; i < frames; i++)
                {
                    var b = new byte[size];
                    b[0] = 0x1A; b[1] = 0xCF; b[2] = 0xFC; b[3] = 0x1D;
                    fill(i, b);
                    f.Write(b);
                }
            try
            {
                Assert.Equal(size, SmallMissions.CaduBytes(file));
                return SmallMissions.Decode(file, Path.Combine(dir, "out")).Select(p => Path.GetFileName(p)!).ToArray();
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void Angels_spectrum_from_five_pieces_a_line() =>
            Assert.Equal(new[] { "argos_fft.png" }, Run(1024, 50, (i, b) => { b[5] = 1; b[15] = 17; b[32] = (byte)(i % 5 + 1); }));

        [Fact]
        public void Saral_argos_packets_are_saved() =>
            Assert.Equal(new[] { "argos.ccsds" }, Run(1024, 10, (i, b) =>
            {
                b[5] = 1; b[8] = (byte)i;                     // counter; the packet starts at the beginning of each frame
                b[14 + 1] = 36; b[14 + 4] = (876 - 1) >> 8; b[14 + 5] = (876 - 1) & 255;
            }));

        [Fact]
        public void Cryosat_echo_lines() =>
            Assert.Equal(new[] { "siral.png" }, Run(1279, 10, (i, b) =>
            {
                b[5] = 4 << 1; b[7] = (byte)i;
                b[14 + 1] = 19; b[14 + 4] = 1; b[14 + 5] = 0;   // 263-byte packet
                for (var k = 0; k < 243; k++) b[14 + 20 + k] = (byte)(k * 7);
                b[14 + 263] = 0x07; b[14 + 263 + 1] = 0xFF; b[14 + 263 + 4] = 3; b[14 + 263 + 5] = 0x3F;   // idle fill to the end of the zone
            }));

        [Fact]
        public void Uvsq_picture_pieces_and_bluewalker_jpeg()
        {
            Assert.Equal(new[] { "uvsq_7.jpg" }, Run(259, 6, (i, b) => { b[15] = 202; b[34] = 7; b[36] = (byte)(i + 3); }));
            Assert.Equal(new[] { "bluewalker3_001.jpg" }, Run(1223, 4, (i, b) =>
            {
                b[5] = 217;
                var end = i == 2 ? 100 : 198;
                b[19] = (byte)end;
                if (i == 0) { b[21 + 8] = 0xFF; b[21 + 9] = 0xD8; b[21 + 10] = 0xFF; b[21 + 11] = 0xE0; }
            }));
        }

        [Fact]
        public void Elektro_particle_tables()
        {
            Assert.Equal(new[] { "ggak_skl.csv", "ggak_skif.csv" }, Run(224, 4, (i, b) =>
            {
                b[4] = (byte)(i % 2 == 0 ? 48 : 32);
                var sum = 0; for (var k = 0; k < 222; k++) sum += b[k];
                b[222] = (byte)(sum >> 8); b[223] = (byte)sum;
            }));
            Assert.Equal("SKIF_1", SmallMissions.SkifValue(10, 3, 0).Channel);
            Assert.Equal("E1", SmallMissions.SkifValue(193, 10, 1).Channel);
            Assert.Equal(17710, SmallMissions.SkifValue(193, 10, 1).Value);
            Assert.Equal("P10", SmallMissions.SkifValue(9, 2, 0).Channel);
        }

        [Fact]
        public void Cluster_wide_band_sound()
        {
            // one packet per frame, holding minor frames of 1096 bytes back to back
            var stream = new byte[1096 * 8];
            for (var n = 0; n < 8; n++) { var at = n * 1096; stream[at] = 0xFA; stream[at + 1] = 0xF3; stream[at + 2] = 0x34; stream[at + 3] = (byte)n; }
            Assert.Equal(new[] { "cluster_wbd_Ez.wav" }, Run(1279, 10, (i, b) =>
            {
                b[5] = 5 << 1; b[7] = (byte)i;
                b[10] = 0; b[11] = 1; b[14] = (1095 - 1) >> 8 & 255; b[15] = (1095 - 1) & 255;
                if (i * 1095 < stream.Length) Array.Copy(stream, i * 1095, b, 16, Math.Min(1095, stream.Length - i * 1095));
            }));
        }

        private sealed class Packet
        {
            private readonly System.Collections.Generic.List<int> _bits = new();
            private long _sum;
            public Packet(int number) { Write(number, 11); Write(0, 14); }
            public void Write(int value, int width) { for (var k = width - 1; k >= 0; k--) _bits.Add((value >> k) & 1); _sum += width + value; }
            public byte[] Close()
            {
                var words = (_bits.Count + 4 + 15) / 16;
                var sum = _sum;
                var check = (int)(15 & (sum + (sum >> 4) + (sum >> 8) + (sum >> 12)));
                for (var k = 3; k >= 0; k--) _bits.Add((check >> k) & 1);
                var bytes = new byte[words * 2];
                for (var i = 0; i < _bits.Count; i++) bytes[i / 8] |= (byte)(_bits[i] << (7 - i % 8));
                for (var k = 0; k < 14; k++) { var i = 11 + k; if (((words >> (13 - k)) & 1) != 0) bytes[i / 8] |= (byte)(1 << (7 - i % 8)); }
                return bytes;
            }
        }

        [Fact]
        public void Stereo_rice_picture()
        {
            var header = new Packet(2045);
            header.Write(1, 3); header.Write(0, 6); header.Write(0, 6); header.Write(0, 6); header.Write(0, 6);
            header.Write(200, 16); header.Write(0, 8); header.Write(0, 1); header.Write(0, 4); header.Write(0, 1);
            for (var k = 0; k < 12; k++) header.Write(1 << k, k + 1);
            var block = new Packet(0);
            block.Write(100, 8); block.Write(77, 7); block.Write(0, 4); block.Write(0, 3);   // every pixel is the prediction of its neighbours
            var picture = StereoSecchi.Rice(header.Close().Concat(block.Close()).ToArray());
            Assert.NotNull(picture);
            Assert.Equal(64, picture!.Value.Width);
            Assert.All(picture.Value.Pixels, v => Assert.Equal(77, v));
        }

        [Fact]
        public void Falcon_video_and_gps_messages()
        {
            var files = Run(1279, 4, (i, b) =>
            {
                void Packet(int at, ulong marker, int length)
                {
                    b[at] = (byte)((length - 2) >> 8); b[at + 1] = (byte)(length - 2);
                    for (var k = 0; k < 8; k++) b[at + 2 + k] = (byte)(marker >> (56 - 8 * k));
                }
                Packet(8, 0x01123201042E1403, 1000);
                Packet(8 + 1000, 0x0117FE0800320303, 60);
                for (var k = 0; k < 10; k++) b[8 + 1000 + 25 + k] = (byte)'A';
                // the rest of the data zone is fill: a zero length ends it
            });
            Assert.Equal(new[] { "camera.mxf", "gps_debug.txt" }, files.OrderBy(x => x).ToArray());
        }

        [Fact]
        public void Nothing_from_frames_of_other_missions() => Assert.Empty(Run(1264, 5, (i, b) => b[5] = 1));
    }
}
