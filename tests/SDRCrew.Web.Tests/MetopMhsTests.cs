using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using SDRCrew.Web.Services.Satellite;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests
{
    public class MetopMhsTests
    {
        private readonly ITestOutputHelper _out;
        public MetopMhsTests(ITestOutputHelper o) => _out = o;

        [Fact]
        public void Row_reads_five_channels_and_mirrors_the_scan()
        {
            var p = new byte[MetopMhs.PacketBytes];
            p[71] = 0x12; p[72] = 0x34;                      // first view, H1
            p[71 + 89 * 12 + 8] = 0xAB; p[71 + 89 * 12 + 9] = 0xCD;   // last view, H5
            var r = MetopMhs.Row(p)!;
            Assert.Equal(0x1234, r[0][89]);
            Assert.Equal(0xABCD, r[4][0]);
            Assert.Null(MetopMhs.Row(new byte[100]));
        }

        [Fact]
        public void Amsu_row_skips_the_filler_words()
        {
            var p = new byte[1142];
            p[1] = MetopAmsuA.ApidA2;
            var at = 28;
            void Word(int w) { p[at++] = (byte)(w >> 8); p[at++] = (byte)w; }
            Word(7); Word(7);
            for (var v = 0; v < 30; v++) { Word(1000 + v); Word(1); Word(2000 + v); Word(8); Word(1); Word(8); }
            while (at < p.Length) Word(at < 600 ? 9 : 1);
            var r = MetopAmsuA.Row(p)!.Value;
            Assert.Equal(1, r.FirstChannel);
            Assert.Equal(1000, r.Counts[0][29]); Assert.Equal(2029, r.Counts[1][0]);
            Assert.Null(MetopAmsuA.Row(new byte[1142]));
        }

        [Fact]
        public void Ascat_row_reads_half_precision_singles()
        {
            var p = new byte[660];
            p[1] = 210;
            p[146] = 0x44; p[147] = 0xD9;
            var r = MetopAscat.Row(p)!.Value;
            Assert.Equal(2, r.Beam); Assert.Equal(1736f, r.Power[0]); Assert.Equal(0f, r.Power[255]);
            Assert.Null(MetopAscat.Row(new byte[660]));
        }

        [Fact]
        public void Sem_packet_inverts_the_counts_and_times_the_readings()
        {
            var p = new byte[MetopSem.PacketBytes];
            p[1] = MetopSem.Apid; p[7] = 1; p[11] = 0;
            Array.Fill(p, (byte)0xFF, 21, 640);
            p[21 + 40 + 2] = 0xF0;
            var r = MetopSem.Packet(p)!;
            Assert.Equal(16, r.Length);
            Assert.Equal(15, r[1].Counts[2]);
            Assert.Equal(0, r[0].Counts[0]);
            Assert.Equal(new DateTime(2000, 1, 2, 0, 0, 2, DateTimeKind.Utc), r[1].TimeUtc);
            Assert.Null(MetopSem.Packet(new byte[MetopSem.PacketBytes]));
        }

        [Fact]
        public void Iasi_packet_unpacks_variable_widths_from_the_low_bits_first()
        {
            var p = new byte[MetopIasi.PacketBytes];
            p[1] = 145; p[22] = 3; p[35] = 9;
            p[321] = 0x85;                       // first word 0x0085: the first group has 7-bit samples: sample 0 = 5, sample 1 starts at bit 7
            var r = MetopIasi.Packet(p)!;
            Assert.Equal((9, 3, 0, 0), (r.Line, r.View, r.Row, r.Column));
            Assert.Equal(MetopIasi.Samples, r.Samples.Length);
            Assert.Equal(5 << 9, r.Samples[0]);
            Assert.Equal(1 << 9, r.Samples[1]);
            Assert.Null(MetopIasi.Packet(new byte[MetopIasi.PacketBytes]));
        }

        [Fact]
        public void Gome_row_reads_four_detectors()
        {
            var p = new byte[MetopGome.PacketBytes];
            p[0] = 0x09; p[1] = 0x80;                 // APID 384
            p[2338] = 0x05; p[2339] = 0xE8;
            p[8488 + 2 * 1023] = 0x12; p[8488 + 2 * 1023 + 1] = 0x34;
            var r = MetopGome.Row(p)!;
            Assert.Equal(1512, r[0][0]); Assert.Equal(0x1234, r[3][1023]);
            Assert.Null(MetopGome.Row(new byte[MetopGome.PacketBytes]));
        }

        [Fact]
        public void Iasi_row_unpacks_twelve_bit_pixels()
        {
            var p = new byte[MetopIasiImager.PacketBytes];
            p[1] = MetopIasiImager.Apid; p[22] = 15; p[34] = 0xFC; p[35] = 0xEE;
            p[56] = 0x7B; p[57] = 0x37; p[58] = 0x9C;
            var r = MetopIasiImager.Row(p)!;
            Assert.Equal(15, r.Number); Assert.Equal(0xFCEE, r.Line);
            Assert.Equal(0x7B3, r.Pixels[0]); Assert.Equal(0x79C, r.Pixels[1]);
            Assert.Null(MetopIasiImager.Row(new byte[MetopIasiImager.PacketBytes]));
        }

        // Real MetOp-B frames (Sat Archive, 2024-02-29, receiver Meti); the file is not in the repository
        [Fact]
        public void Real_frames_give_the_reference_counts()
        {
            var dir = AppContext.BaseDirectory;
            while (dir != null && !Directory.Exists(Path.Combine(dir, "research_notes"))) dir = Path.GetDirectoryName(dir);
            var file = dir == null ? null : Path.Combine(dir, "research_notes", "samples", "metop", "metop_ahrpt.cadu");
            if (file == null || !File.Exists(file)) { _out.WriteLine("sample missing: skipped"); return; }
            var outDir = Path.Combine(Path.GetTempPath(), "sdrcrew_mhs_" + Guid.NewGuid().ToString("N"));
            try
            {
                IReadOnlyList<ushort[][]> rows = Array.Empty<ushort[][]>();
                IReadOnlyList<ushort[][]> gome = Array.Empty<ushort[][]>();
                IReadOnlyList<MetopSem.Reading> sem = Array.Empty<MetopSem.Reading>();
                IReadOnlyList<MetopIasi.Pixel> iasi = Array.Empty<MetopIasi.Pixel>();
                IReadOnlyList<(int Beam, float[] Power)> ascat = Array.Empty<(int, float[])>();
                IReadOnlyList<(int FirstChannel, ushort[][] Counts)> amsu = Array.Empty<(int, ushort[][])>();
                var res = AhrptNative.Assemble(MetopMhs.ReadCadu(file), outDir, m => _out.WriteLine(m), mhsSink: r => rows = r, amsuSink: r => amsu = r, ascatSink: r => ascat = r, gomeSink: r => gome = r, semSink: r => sem = r, iasiSink: r => iasi = r);
                Assert.Equal(5, res.Images.Count(i => Path.GetFileName(i).StartsWith("mhs_h")));
                Assert.True(res.AvhrrLines > 1000);

                // all the lines, byte for byte, against the archive's reference pictures MHS-1..5.png (their 4 extra lines are the ones
                // crossed by a gap in the frames, which we drop): row, then channel, then column, big-endian
                Assert.Equal(283, rows.Count);
                var all = rows.SelectMany(r => r).SelectMany(c => c).SelectMany(v => new[] { (byte)(v >> 8), (byte)v }).ToArray();
                Assert.Equal("11CF1027010F3FC4F4386684D562FCF1154B2ED49AB31263C68396CC82FA7EE5", Convert.ToHexString(SHA256.HashData(all)));

                // AMSU-A against AMSU-A-1..15.png: channel, then line, then column. The reference's channel 2 repeats the high byte of the word
                Assert.Equal(15, res.Images.Count(i => Path.GetFileName(i).StartsWith("amsu_a_")));
                var bytes = new List<byte>();
                for (var ch = 1; ch <= 15; ch++)
                {
                    var first = ch < 3 ? 1 : 3;
                    var lines = amsu.Where(l => l.FirstChannel == first).ToList();
                    Assert.Equal(96, lines.Count);
                    foreach (var v in lines.SelectMany(l => l.Counts[ch - first])) { bytes.Add((byte)(v >> 8)); bytes.Add(ch == 2 ? (byte)(v >> 8) : (byte)v); }
                }
                Assert.Equal("1F26F4691634DFC76EB85C1D204F6ED0E4FF803371BEC1278B7B3F7890313C12", Convert.ToHexString(SHA256.HashData(bytes.ToArray())));

                // ASCAT against the reference product: beam, line, sample, big-endian floats. The reference shows samples below 1 as infinite
                Assert.Equal(6, res.Images.Count(i => Path.GetFileName(i).StartsWith("ascat_")));
                Assert.Equal(5440, ascat.Count);
                var echoes = new List<byte>();
                foreach (var v in ascat.GroupBy(r => r.Beam).OrderBy(g => g.Key).SelectMany(g => g).SelectMany(r => r.Power))
                {
                    var b = BitConverter.SingleToInt32Bits(v);
                    if (((b >> 23) & 255) < 127) b = b < 0 ? unchecked((int)0xFF800000) : 0x7F800000;
                    echoes.Add((byte)(b >> 24)); echoes.Add((byte)(b >> 16)); echoes.Add((byte)(b >> 8)); echoes.Add((byte)b);
                }
                Assert.Equal("26AF81DE300D6F43B40728B6D9F87AEF47B2C85FB62EAA147903539D16179265", Convert.ToHexString(SHA256.HashData(echoes.ToArray())));

                // IASI spectra: every sample of every packet, the four pixels one after the other (checked against the reference product)
                Assert.Equal(11580, iasi.Count);
                using (var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256))
                {
                    foreach (var (row, column) in new[] { (1, 1), (0, 1), (1, 0), (0, 0) })
                        foreach (var p in iasi.Where(p => p.Row == row && p.Column == column))
                            sha.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(p.Samples.AsSpan()));
                    Assert.Equal("81A43A71626B65B661501C01BEEF5C28586BC8AC372977FBD365F35B4E4A12F5", Convert.ToHexString(sha.GetHashAndReset()));
                }
                // SEM: every count of the reference product
                Assert.Equal(384, sem.Count);
                Assert.Equal("5B91067E596AAF87B5567789076003541CBD72E7CB21CCEE387A0A14CCAB6A7E", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(sem.SelectMany(r => r.Counts).ToArray())));
                // GOME-2: the packets that could be matched in the reference product (the others lie after its last scan or next to gaps);
                // for each, detector 1 pixels 0..658 and detectors 2, 3, 4, big-endian
                Assert.Equal(4, res.Images.Count(i => Path.GetFileName(i).StartsWith("gome_")));
                Assert.Equal(2035, gome.Count);
                var unmatched = new HashSet<int> { 286, 288, 289, 290, 291, 293, 898, 2020, 2021, 2022, 2023, 2024, 2025, 2026, 2027, 2028, 2029, 2030, 2031, 2032, 2033, 2034 };
                var spectra = new List<byte>();
                for (var n = 0; n < gome.Count; n++)
                {
                    if (unmatched.Contains(n)) continue;
                    for (var d = 0; d < 4; d++)
                        foreach (var v in gome[n][d].Take(d == 0 ? 659 : 1024)) { spectra.Add((byte)(v >> 8)); spectra.Add((byte)v); }
                }
                Assert.Equal("F4C87E56DC4F9CA9ECB07C9348425ACBABEF5EC538572F754C6818181C0F793E", Convert.ToHexString(SHA256.HashData(spectra.ToArray())));

                // IASI imager: compared with the reference by eye and by correlation only (it warps the tiles); here the picture is just produced
                Assert.Single(res.Images, i => Path.GetFileName(i) == "iasi_imager.png");

                // the way the app recognises the file (spacecraft 11 = MetOp-B)
                var rep = CcsdsDump.Analyze(file)!;
                Assert.Equal(11, rep.Scid); Assert.Equal(1024, rep.FrameSize);
            }
            finally { Directory.Delete(outDir, true); }
        }
    }
}
