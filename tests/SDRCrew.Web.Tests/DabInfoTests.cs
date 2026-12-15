using System.Linq;
using System;
using System.Collections.Generic;
using System.Text;
using SDRCrew.Web.Models.Dab;
using SDRCrew.Web.Services.Dab;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class DabInfoTests
    {
        private static void Put(List<bool> bits, long value, int count)
        {
            for (var i = count - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0);
        }

        private static byte[] Bytes(List<bool> bits)
        {
            var b = new byte[(bits.Count + 7) / 8];
            for (var i = 0; i < bits.Count; i++) if (bits[i]) b[i / 8] |= (byte)(0x80 >> (i % 8));
            return b;
        }

        private static byte[] Fig(int type, byte header, byte[] body)
        {
            var f = new byte[body.Length + 2];
            f[0] = (byte)((type << 5) | (body.Length + 1));
            f[1] = header;
            body.CopyTo(f, 2);
            return f;
        }

        [Fact]
        public void TimeOffsetGenreAndAccentedLabelAreRead()
        {
            var ensemble = new DabEnsembleInfo();
            var services = new Dictionary<uint, DabServiceInfo> { [0x5201] = new DabServiceInfo { SId = 0x5201 } };

            var time = new List<bool>();
            Put(time, 0, 1); Put(time, 61388, 17); Put(time, 0, 2); Put(time, 1, 1); // 14 December 2026, long form
            Put(time, 13, 5); Put(time, 45, 6); Put(time, 30, 6); Put(time, 0, 10);
            DabFigParser.ParseFib(Fig(0, 10, Bytes(time)), ensemble, services);
            DabFigParser.ParseFib(Fig(0, 9, new byte[] { 0x02, 0xE0 }), ensemble, services); // +1 h, ECC E0
            DabFigParser.ParseFib(Fig(0, 17, new byte[] { 0x52, 0x01, 0x00, 0x0A }), ensemble, services);

            var label = new byte[20];
            label[0] = 0x52; label[1] = 0x01;
            Encoding.ASCII.GetBytes("Radio Citt").CopyTo(label, 2);
            label[12] = 0x81; // EBU Latin "à"
            DabFigParser.ParseFib(Fig(1, 0x01, label), ensemble, services);

            Assert.Equal(new DateTime(2026, 12, 14, 13, 45, 30), ensemble.UtcTime);
            Assert.Equal(60, ensemble.LocalOffsetMinutes);
            Assert.Equal(10, services[0x5201].ProgrammeType);
            Assert.Equal("Radio Città", services[0x5201].Label);
        }

        [Fact]
        public void OtherFrequenciesAreReadAndTheNextConfigurationIsLeftAlone()
        {
            var ensemble = new DabEnsembleInfo();
            var services = new Dictionary<uint, DabServiceInfo>();
            var subChannels = new Dictionary<int, DabSubChannelInfo>();
            // as received on 5D: ensemble 0x501E also on 227.360 MHz; then an FM list for the programme 0x5201 on 98.1 MHz
            DabFigParser.ParseFib(Fig(0, 21, new byte[] { 0x00, 0x06, 0x50, 0x1E, 0x0B, 0x10, 0x37, 0x82 }), ensemble, services);
            DabFigParser.ParseFib(Fig(0, 21, new byte[] { 0x00, 0x04, 0x52, 0x01, 0x81, 106 }), ensemble, services);
            Assert.Contains((0x501E, false, 227360), ensemble.Frequencies);
            Assert.Contains((0x5201, true, 98100), ensemble.Frequencies);

            var organisation = new byte[] { 0x04, 0x00, 0x80, 0x30 }; // sub-channel 1, long form EEP, 48 capacity units
            DabFigParser.ParseFib(Fig(0, 0x81, organisation), ensemble, services, subChannels); // C/N: next configuration
            Assert.Empty(subChannels);
            DabFigParser.ParseFib(Fig(0, 0x01, organisation), ensemble, services, subChannels);
            Assert.Single(subChannels);
        }

        [Fact]
        public void ServiceInformationGivesTheLogosOfEachStation()
        {
            static byte[] E(byte tag, params byte[][] parts)
            {
                var body = parts.SelectMany(p => p).ToArray();
                return new[] { tag, (byte)body.Length }.Concat(body).ToArray();
            }
            // as broadcast on 7D: bearer (0x29) with ECC, EId and SId, then the pictures of the station
            var bearer = E(0x29, E(0x80, new byte[] { 0x40, 0xE0, 0x50, 0x09, 0x51, 0xCC }));
            var small = E(0x13, E(0x2B, E(0x82, Encoding.ASCII.GetBytes("t15bn")), E(0x83, new byte[] { 0x04 })));
            var large = E(0x13, E(0x2B, E(0x82, Encoding.ASCII.GetBytes("je94h")), E(0x83, new byte[] { 0x02 }), E(0x84, new byte[] { 0x01, 0x40 }), E(0x85, new byte[] { 0x00, 0xF0 })));
            var si = E(0x03, E(0x26, E(0x28, bearer, small, large)));

            var found = DabDataCarousel.ReadServiceInformation(si);

            Assert.Equal(new[] { ("t15bn", 32), ("je94h", 320) }, found[0x51CC]);
        }

        // one X-PAD dynamic label data group: prefix, field and two CRC bytes (not checked by the handler)
        private static void Send(DabPadHandler handler, byte prefix0, byte prefix1, byte[] field)
        {
            var group = new byte[field.Length + 4];
            group[0] = prefix0; group[1] = prefix1;
            field.CopyTo(group, 2);
            var method = typeof(DabPadHandler).GetMethod("DynamicLabel", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            method.Invoke(handler, new object[] { group, group.Length, (byte)2 });
        }

        [Fact]
        public void DlPlusMarksTitleAndArtist()
        {
            string? label = null, title = null, artist = null;
            var handler = new DabPadHandler
            {
                OnDynamicLabel = t => label = t,
                OnItem = (t, a) => { title = t; artist = a; },
            };
            var text = Encoding.ASCII.GetBytes("Volare - Modugno");
            Send(handler, (byte)(0x60 | (text.Length - 1)), 0x00, text); // first and last segment
            // DL Plus tags: item running, 2 tags; title at 0 for 6, artist at 9 for 7 (length field = length - 1)
            var command = new byte[] { 0x05, 1, 0, 5, 4, 9, 6 };
            Send(handler, 0x72, (byte)(command.Length - 1), command);

            Assert.Equal("Volare - Modugno", label);
            Assert.Equal("Volare", title);
            Assert.Equal("Modugno", artist);

            command[0] = 0x01; // item no longer running
            Send(handler, 0x72, (byte)(command.Length - 1), command);
            Assert.Null(title);
            Assert.Null(artist);
        }
    }
}

namespace SDRCrew.Web.Tests
{
    public class DabTiiTests
    {
        [Fact]
        public void FindsTheTransmittersInNoisyNullSymbols()
        {
            var tii = new SDRCrew.Web.Services.Dab.DabTii();
            var rnd = new Random(3);
            // pattern 0 is groups 4-7 (00001111), pattern 69 is groups 0-3 (11110000)
            var sent = new (int[] groups, int comb, double level)[] { (new[] { 4, 5, 6, 7 }, 3, 3.0), (new[] { 0, 1, 2, 3 }, 11, 1.5) };
            for (var frame = 0; frame < 30; frame++)
            {
                var fft = new System.Numerics.Complex[2048];
                for (var i = 0; i < 2048; i++) fft[i] = new System.Numerics.Complex(rnd.NextDouble() - 0.5, rnd.NextDouble() - 0.5);
                if (frame % 2 == 0)
                    foreach (var (groups, comb, level) in sent)
                        foreach (var group in groups)
                            foreach (var start in new[] { 2048 - 768, 2048 - 384, 1, 385 })
                            {
                                var bin = start + 2 * (comb + 24 * group);
                                var carrier = System.Numerics.Complex.FromPolarCoordinates(level, rnd.NextDouble() * 6.28);
                                fft[bin] += carrier;
                                fft[bin + 1] += carrier;
                            }
                tii.Add(fft);
            }

            var found = tii.Detect();
            Assert.Equal(2, found.Count);
            Assert.Equal((0, 3), (found[0].MainId, found[0].SubId));
            Assert.Equal((69, 11), (found[1].MainId, found[1].SubId));
        }
    }
}
