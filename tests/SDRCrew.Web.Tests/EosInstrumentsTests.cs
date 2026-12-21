using System;
using System.Collections.Generic;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    /// <summary>Layouts ported from SatDump's eos_support; checked on real Aqua and Aura files against SatDump's own pictures (CERES identical, AMSU-A1, AIRS HD and OMI over 95 %).</summary>
    public class EosInstrumentsTests
    {
        private static byte[] Packet(int apid, int payloadBytes)
        {
            var p = new byte[6 + payloadBytes]; p[0] = (byte)(apid >> 8); p[1] = (byte)apid; p[4] = (byte)((payloadBytes - 1) >> 8); p[5] = (byte)(payloadBytes - 1); return p;
        }

        [Fact]
        public void Bit_words_are_read_most_significant_bit_first()
        {
            var w = EosInstruments.Words(new byte[] { 0xFF, 0xFC, 0x00 }, 0, 3, 14 - 4);       // 10-bit words
            Assert.Equal(new ushort[] { 0x3FF, 0x3C0, 0 }, new ushort[] { w[0], (ushort)(w[1] & 0x3FF), w[2] });
            Assert.Equal(new ushort[] { 0xF, 0xF }, EosInstruments.Words(new byte[] { 0xFF }, 0, 2, 4));
            Assert.Equal(new ushort[] { 0xD, 0xF }, EosInstruments.Words(new byte[] { 0x6F, 0xF0 }, 1, 2, 4));     // skipping one bit
        }

        [Fact]
        public void Ceres_samples_and_the_two_picture_lines_of_a_scan()
        {
            var p = Packet(141, 6988);
            var o = 6 + 18;                                              // the first of 660 ten-byte records
            p[o + 1] = 0x05; p[o + 2] = 0x12;                            // longwave = 0x125 (12 bits)
            p[o + 3] = 0x34; p[o + 4] = 0x5A; p[o + 5] = 0xB0;           // shortwave = 0x345, total = 0xA<<8 | 0xB<<4
            var img = EosInstruments.Ceres(new[] { p });
            Assert.Equal(2, img[0].Count);                               // two lines per scan
            Assert.Equal(206, img[0][0].Length);
            Assert.Equal(0, img[0][0][0]);                               // the picture is cropped from column 64: the first record is cut out
            var q = Packet(141, 6988); for (var i = 0; i < 660; i++) { q[6 + 18 + 10 * i + 2] = 0x01; }      // longwave 0x010 everywhere
            Assert.Equal(0x100, EosInstruments.Ceres(new[] { q })[0][0][0]);
        }

        /// <summary>The 1750A float of the value, as the spacecraft would send it: 24-bit mantissa, 8-bit exponent, then 16 more mantissa bits.</summary>
        private static byte[] Epfp(double v)
        {
            if (v == 0) return new byte[6];
            var neg = v < 0; var a = Math.Abs(v); var e = (int)Math.Ceiling(Math.Log2(a));          // a = m * 2^e with 0.5 <= m < 1
            var m = (long)Math.Round(a / Math.Pow(2, e) * (1L << 39));                              // 39 fractional bits
            if (neg) m = -m;
            var hi = (int)(m >> 16) & 0xFFFFFF; var lo = (int)(m & 0xFFFF);
            return new[] { (byte)(hi >> 16), (byte)(hi >> 8), (byte)hi, (byte)e, (byte)(lo >> 8), (byte)lo };
        }

        [Theory]
        [InlineData(6998123.456)]
        [InlineData(-1234567.891)]
        [InlineData(7123.5)]
        [InlineData(-0.75)]
        public void The_1750A_extended_float_is_read_back(double v)
        {
            var p = Epfp(v);
            Assert.Equal(v, EosInstruments.Mil1750Epfp(p, 0), 3);
        }

        [Fact]
        public void Gbad_packet_gives_position_and_velocity_in_km()
        {
            var p = Packet(957, 120); var q = 6;
            uint coarse = 1_000_000_000; p[q + 2] = (byte)(coarse >> 24); p[q + 3] = (byte)(coarse >> 16); p[q + 4] = (byte)(coarse >> 8); p[q + 5] = (byte)coarse;
            var vals = new[] { 6998123.456, -1234567.0, 2345678.0, 1500.5, -2500.25, 7000.0 };       // metres, metres per second
            for (var i = 0; i < 6; i++) Array.Copy(Epfp(vals[i]), 0, p, q + 8 + 6 * i, 6);
            var e = EosInstruments.Gbad(new[] { p, Packet(957, 100), Packet(958, 120) });
            var one = Assert.Single(e);
            Assert.Equal(-378694800.0 + 1_000_000_000 + 3600, one.Timestamp, 3);
            Assert.Equal(6998.123, one.X, 3); Assert.Equal(-1234.567, one.Y, 3); Assert.Equal(7.0, one.Vz, 3);
            var bad = Packet(957, 120); Array.Copy(Epfp(9e9), 0, bad, q + 8, 6);                   // an impossible position: dropped
            Assert.Empty(EosInstruments.Gbad(new[] { bad }));
        }

        [Fact]
        public void Packets_of_the_wrong_size_or_apid_are_ignored()
        {
            Assert.Empty(EosInstruments.Ceres(new[] { Packet(141, 6000), Packet(142, 6988) })[0]);
            Assert.Equal(0, EosInstruments.Airs(new[] { Packet(404, 100) }).Lines);
        }

        [Fact]
        public void Amsu_a1_first_part_of_a_scan_fills_twenty_pixels_from_the_right()
        {
            var p = Packet(261, 704); var buf = new List<int>();
            for (var i = 0; i < 340; i++) { p[6 + 22 + 2 * i] = (byte)(i >> 8); p[6 + 23 + 2 * i] = (byte)i; }
            var img = EosInstruments.AmsuA1(new[] { p, p });
            Assert.Equal(2, img[0].Count);
            Assert.Equal(0 * 17 + 0, img[0][0][29]);                      // pixel 0 of channel 1 goes to the last column
            Assert.Equal(1 * 17 + 0, img[0][0][28]);
            Assert.Equal(0, img[0][0][0]);                               // the ten last pixels come with the second part
        }
    }
}
