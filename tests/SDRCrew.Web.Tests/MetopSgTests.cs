using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    /// <summary>Layouts ported from SatDump's metopsg_support, with synthetic packets (see the real-file check in the roadmap).</summary>
    public class MetopSgTests
    {
        private static byte[] Packet(int apid, int payloadBytes, int seconds = 1000)
        {
            var p = new byte[6 + payloadBytes]; p[0] = (byte)(apid >> 8); p[1] = (byte)apid;
            // CUC time at payload byte 3: one coarse byte, then four seconds bytes and three fraction bytes
            p[6 + 4] = (byte)(seconds >> 24); p[6 + 5] = (byte)(seconds >> 16); p[6 + 6] = (byte)(seconds >> 8); p[6 + 7] = (byte)seconds;
            return p;
        }

        [Fact]
        public void Cuc_time_counts_from_its_epoch()
        {
            var p = Packet(1105, 3400, 10);
            Assert.Equal(10 + 3657.0 * 24 * 3600, MetopSg.Cuc(p), 3);
        }

        [Fact]
        public void Mws_channels_are_signed_and_put_on_the_same_lines()
        {
            var a = Packet(1105, 3400, 100); a[6 + 28] = 0x80; a[6 + 29] = 0x05;        // 0x8005 - 32768 = 5, first pixel of channel 1
            var b = Packet(1105, 3400, 103);
            var c = Packet(1108, 300, 103); c[6 + 28] = 0x80; c[6 + 29] = 0x09;          // channel 17 has a line only at the second time
            var pics = MetopSg.MwsPictures(MetopSg.Mws(new[] { a, b, c }));
            Assert.Equal(2, pics[0].Count); Assert.Equal(2, pics[16].Count);
            Assert.Equal(1520, pics[0][0].Length); Assert.Equal(95, pics[16][0].Length);
            Assert.Equal(5, pics[0][0][1519]);                                           // mirrored: the first pixel is the last column
            Assert.Equal(0, pics[16][0].Max());                                          // channel 17 missed the first time
            Assert.Equal(9, pics[16][1][94]);
        }

        [Fact]
        public void Three_mi_picture_needs_nine_packets_and_lays_out_both_halves()
        {
            var pk = Enumerable.Range(1, 9).Select(m => { var p = Packet(1217, 60636 - 6, 0); p[6 + 21] = (byte)m; return p; }).ToList();
            pk[0][6 + 534 + 2] = 0x01; pk[0][6 + 534 + 3] = 0x02;                          // word 0x0102 = first half, pixel 0
            pk[0][6 + 534 + 4] = 0x03; pk[0][6 + 534 + 5] = 0x04;                          // word 0x0304 = second half, pixel 0
            var pics = MetopSg.ThreeMi(pk);
            Assert.Single(pics);
            Assert.Equal(0x0102, pics[0][0]);
            Assert.Equal(0x0304, pics[0][519]);                                            // the second half is mirrored: its pixel 0 is the last column
            Assert.Empty(MetopSg.ThreeMi(pk.Take(8)));
        }

        [Fact]
        public void Bzip2_reader_matches_a_reference_stream_and_the_message_gives_its_orbit()
        {
            var raw = System.Convert.FromBase64String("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");
            var xml = System.Text.Encoding.UTF8.GetString(Bzip2Reader.Decompress(raw));
            Assert.StartsWith("<multi-mission-administrative-message>", xml);
            Assert.Contains("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", xml);
            var tle = Assert.Single(MetopSg.TlesOf(xml[..(xml.IndexOf("</multi-mission-administrative-message>") + 39)]));
            Assert.Equal(65159, tle.Norad); Assert.StartsWith("1 65159U", tle.L1); Assert.StartsWith("2 65159", tle.L2);
        }

        [Fact]
        public void Sentinel5_joins_the_packets_of_a_line_and_drops_the_two_check_bytes()
        {
            // stream 141/11: 16 bits, data from byte 42, one packet of 128 payload bytes = 42 header + 84 data bytes (42 words) + 2 check
            var pk = new byte[6 + 128]; pk[0] = 0x05; pk[1] = 0x31; pk[2] = 0xC0;           // APID 1329, sequence flag 3 (a whole line)
            pk[6 + 15] = 141; pk[6 + 29] = 11; pk[6 + 42] = 0x12; pk[6 + 43] = 0x34; pk[6 + 42 + 82] = 0xAB; pk[6 + 42 + 83] = 0xCD;
            var ch = MetopSg.Sentinel5(new[] { pk, pk }).First(c => c.Mkr == 141 && c.Mkr2 == 11);
            Assert.Equal(2, ch.Lines); Assert.Equal(2 * 42, ch.Img.Count);
            Assert.Equal(0x1234, ch.Img[0]); Assert.Equal(0xABCD, ch.Img[41]);
        }
    }
}
