using System;
using System.Collections.Generic;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class AeroCTests
    {
        // A frame built backwards from its description: this checks the chain against itself; the real check was on JAERO's sample
        [Fact]
        public void A_simulated_frame_gives_back_its_units_and_voice()
        {
            var rnd = new Random(1);
            var bits = Enumerable.Range(0, 2730).Select(_ => (byte)rnd.Next(2)).ToArray();
            var unit = new byte[] { 0x30, 0x48, 0xD8, 0x52, 0x90, 1, 2, 3, 4, 5, 0, 0 };
            var crc = 0xFFFF;
            for (var i = 0; i < 10; i++) { crc ^= unit[i]; for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x8408 : crc >> 1; }
            crc ^= 0xFFFF; unit[10] = (byte)crc; unit[11] = (byte)(crc >> 8);
            for (var k = 0; k < 96; k++) bits[k / 12 * 109 + 97 + k % 12] = (byte)((unit[k / 8] >> (k % 8)) & 1);
            var voice = Enumerable.Range(0, 96).Select(k => bits[1 + k]).ToArray();

            var st = new[] { 1, 1, 0, 1, 0, 0, 1, 0, 1, 0, 1, 1, 0, 0, 1 };
            var scrambled = (byte[])bits.Clone();
            for (var i = 0; i < scrambled.Length; i++) { var fb = st[0] ^ st[14]; scrambled[i] ^= (byte)fb; for (var k = 14; k > 0; k--) st[k] = st[k - 1]; st[0] = fb; }
            var symbols = Ccsds.Conv.Encode(scrambled);
            var kept = symbols.Select((s, i) => (byte)(s ^ (i & 1))).Where((_, i) => i % 4 != 3).ToArray();
            var coded = new byte[4096];
            var n = 0;
            for (var block = 0; block < 16; block++)
                for (var j = 0; j < 4; j++)
                    for (var i = 0; i < 64 && n < 4095; i++) coded[block * 256 + (27 * i % 64) * 4 + j] = kept[n++];

            var x0 = new List<float>(); var x1 = new List<float>();
            for (var k = 51; k >= 0; k--) { x0.Add(((216866263330005UL >> k) & 1) != 0 ? 1 : -1); x1.Add(((3012071630031408UL >> k) & 1) != 0 ? -1 : 1); }
            for (var k = 0; k < 2048; k++) { x0.Add(coded[2 * k] != 0 ? 1 : -1); x1.Add(coded[2 * k + 1] != 0 ? -1 : 1); }   // second branch inverted
            x0.AddRange(new float[4]); x1.AddRange(new float[4]);

            var frame = Assert.Single(AeroC.Decode(x0, x1));
            Assert.Equal(unit, Assert.Single(frame.Units));
            for (var k = 0; k < 96; k++) Assert.Equal(voice[k], (byte)((frame.Voice[0][k / 8] >> (k % 8)) & 1));
            Assert.Contains("AES 48D852 GES 90  avanzamento chiamata", Assert.Single(AeroC.Report(new[] { frame })));
        }
    }
}
