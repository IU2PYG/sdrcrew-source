using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// MetOp-SG A direct broadcast (X band, CADU file): the MWS microwave sounder (24 channels), METimage (20 channels, 24 lines per segment) and 3MI (520 x 520 pictures).
    /// Ported from SatDump's <c>metopsg_support</c> plugin (<c>mws_reader</c>, <c>metimage_reader</c>, <c>3mi_reader</c>; GPL-3, credited in the program). Counts are raw, as in SatDump.
    /// Virtual channels: 13 MWS, 14 3MI, 15 Sentinel-5, 16 METimage, 10 administrative messages. Sentinel-5 and the bzip2-packed administrative messages (with their two-line elements) are read too.
    /// </summary>
    public static class MetopSg
    {
        private const int PayloadAt = 6;
        public static readonly int[] Scids = { 0x003, 0x1B, 0x030, 0x042, 0x046, 0x047 };
        public static readonly string[] SatNames = { "MetOp-SG-A1", "MetOp-SG-A2", "MetOp-SG-A3", "MetOp-SG-B1", "MetOp-SG-B2", "MetOp-SG-B3" };

        /// <summary>The METimage channels as SatDump numbers them (VII channel), in the order of its output pictures.</summary>
        public static readonly int[] MetimageChannels = { 30, 28, 26, 25, 23, 24, 22, 4, 12, 8, 17, 15, 16, 20, 40, 39, 37, 34, 35, 33 };
        /// <summary>The ones kept as pictures: those the colour composites of SatDump use (true colour, false colours, infrared, thermal).</summary>
        public static readonly int[] MetimageKeep = { 4, 8, 12, 17, 24, 25, 26, 34, 37, 39 };

        public static int ScidOf(string path)
        {
            if (!File.Exists(path)) return -1;
            using var f = File.OpenRead(path); var b = new byte[1024]; var counts = new Dictionary<int, int>();
            for (var n = 0; n < 6000 && f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length; n++)
            {
                if (b[0] != 0x1A || b[1] != 0xCF || b[2] != 0xFC || b[3] != 0x1D) continue;
                var scid = ((b[4] & 0x3F) << 2) | (b[5] >> 6); var vc = b[5] & 0x3F;
                if (Array.IndexOf(Scids, scid) >= 0 && vc >= 13 && vc <= 16) counts[scid] = counts.GetValueOrDefault(scid) + 1;
            }
            var best = counts.OrderByDescending(kv => kv.Value).FirstOrDefault();
            return best.Value >= 10 ? best.Key : -1;
        }

        public static bool Looks(string path) => ScidOf(path) >= 0;

        private static IEnumerable<byte[]> Vcdus(string path, int scid)
        {
            using var f = new BufferedStream(File.OpenRead(path), 1 << 20); var b = new byte[1024];
            while (f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length)
            {
                if (b[0] != 0x1A || b[1] != 0xCF || b[2] != 0xFC || b[3] != 0x1D || (((b[4] & 0x3F) << 2) | (b[5] >> 6)) != scid) continue;
                yield return b.AsSpan(4, 892).ToArray();
            }
        }

        private static IEnumerable<byte[]> Packets(string path, int scid, int vc) => SpacePackets.Read(Vcdus(path, scid), vc, headerAt: 6, zoneStart: 8);
        private static int Apid(byte[] p) => ((p[0] & 7) << 8) | p[1];

        /// <summary>The CUC time of a packet (seconds since the epoch SatDump uses), or -1.</summary>
        internal static double Cuc(byte[] p)
        {
            var o = PayloadAt + 3;
            double seconds = ((uint)p[o + 1] << 24) | ((uint)p[o + 2] << 16) | ((uint)p[o + 3] << 8) | p[o + 4];
            double fseconds = (p[o + 5] << 16) | (p[o + 6] << 8) | p[o + 7];
            var t = seconds + fseconds / 16777215.0 + 3657.0 * 24 * 3600;
            return t > 0 ? t : -1;
        }

        // ---- MWS ----------------------------------------------------------------------------------------

        public sealed class MwsResult
        {
            public readonly List<ushort>[] Channels = Enumerable.Range(0, 24).Select(_ => new List<ushort>()).ToArray();
            public readonly List<double>[] Times = Enumerable.Range(0, 24).Select(_ => new List<double>()).ToArray();
            public int Lines(int c) => Times[c].Count;
        }

        private static void MwsAdd(MwsResult r, int c, byte[] p, int at, int n, double t)
        {
            for (var i = 0; i < n; i++) r.Channels[c].Add((ushort)(((p[PayloadAt + at + i * 2] << 8) | p[PayloadAt + at + i * 2 + 1]) - 32768));
            r.Times[c].Add(t);
        }

        public static MwsResult Mws(IEnumerable<byte[]> packets)
        {
            var r = new MwsResult();
            foreach (var p in packets)
            {
                if (p.Length < PayloadAt + 11) continue;
                var apid = Apid(p); var t = Cuc(p); var n = p.Length - PayloadAt;
                if (apid == 1105 || apid == 1106) { if (n < 3388) continue; MwsAdd(r, apid - 1105, p, 28, 1680, t); }
                else if (apid == 1107) { if (n < 2968) continue; for (var c = 0; c < 14; c++) MwsAdd(r, 2 + c, p, 28 + c * 105 * 2, 105, t); }
                else if (apid == 1108) { if (n < 238) continue; MwsAdd(r, 16, p, 28, 105, t); }
                else if (apid == 1109) { if (n < 238) continue; MwsAdd(r, 17, p, 28, 105, t); }
                else if (apid == 1110) { if (n < 1078) continue; for (var c = 0; c < 5; c++) MwsAdd(r, 18 + c, p, 28 + c * 105 * 2, 105, t); }
                else if (apid == 1111) { if (n < 238) continue; MwsAdd(r, 23, p, 28, 105, t); }
            }
            return r;
        }

        /// <summary>Puts the 24 channels on the same lines: one line for every scan time seen on any of them (0.01 s apart at least), zero where a channel missed it.</summary>
        public static List<ushort[]>[] MwsPictures(MwsResult r)
        {
            var all = new List<double>();
            for (var c = 0; c < 24; c++) foreach (var t in r.Times[c]) all.Add(t);
            all.Sort(); var times = new List<double>();
            foreach (var t in all) if (times.Count == 0 || Math.Abs(t - times[^1]) >= 0.01) times.Add(t);
            var pics = new List<ushort[]>[24];
            for (var c = 0; c < 24; c++)
            {
                var size = c < 2 ? 1680 : 105; var keep = c < 2 ? 1520 : 95; pics[c] = new List<ushort[]>();
                var src = r.Channels[c].ToArray(); var ts = r.Times[c]; var j = 0;
                foreach (var t in times)
                {
                    while (j < ts.Count && ts[j] < t - 0.01) j++;
                    var row = new ushort[keep];
                    if (j < ts.Count && Math.Abs(ts[j] - t) < 0.01) { for (var x = 0; x < keep; x++) row[keep - 1 - x] = src[j * size + x]; }       // cropped, then mirrored left-right
                    pics[c].Add(row);
                }
            }
            return pics;
        }

        /// <summary><paramref name="count"/> words of <paramref name="bits"/> bits (up to 24), most significant bit first, from byte <paramref name="at"/>; bytes beyond the packet read as zero.</summary>
        internal static uint[] BitWords(byte[] p, int at, int count, int bits)
        {
            var w = new uint[count]; long q = (long)at * 8;
            for (var i = 0; i < count; i++)
            {
                uint v = 0;
                for (var k = 0; k < bits; k++, q++) { var by = q >> 3; v = (v << 1) | (by < p.Length ? (uint)((p[by] >> (7 - (int)(q & 7))) & 1) : 0u); }
                w[i] = v;
            }
            return w;
        }

        // ---- METimage -----------------------------------------------------------------------------------

        private const int SubPkt = 56, PktSeg = 58, LWidth = SubPkt * PktSeg;

        private static readonly Dictionary<int, (int Index, int Depth, bool Rev)> MetimageCfg = new()
        {
            [30] = (0, 18, true), [28] = (1, 18, true), [26] = (2, 18, true), [25] = (3, 17, true), [23] = (4, 17, true), [24] = (5, 17, true), [22] = (6, 17, true),
            [4] = (7, 17, false), [12] = (8, 17, false), [8] = (9, 17, false), [17] = (10, 17, false), [15] = (11, 18, false), [16] = (12, 18, false), [20] = (13, 18, false),
            [40] = (14, 18, false), [39] = (15, 18, false), [37] = (16, 17, false), [34] = (17, 17, false), [35] = (18, 17, false), [33] = (19, 17, false),
        };

        /// <summary>The METimage lines. <paramref name="emit"/> gets, for every kept channel, each of the 24 lines of a segment (3192 pixels); returns the number of segments.</summary>
        public static int Metimage(IEnumerable<byte[]> packets, ICollection<int> keep, Action<int, ushort[]> emit)
        {
            var wip = new ushort[20, 24][]; for (var c = 0; c < 20; c++) for (var l = 0; l < 24; l++) wip[c, l] = new ushort[LWidth];
            var indexOf = MetimageCfg.ToDictionary(kv => kv.Value.Index, kv => kv.Key); var segments = 0;
            foreach (var pk in packets)
            {
                var apid = Apid(pk); if ((apid != 1443 && apid != 1444) || pk.Length - PayloadAt < 21) continue;
                int ch = pk[PayloadAt + 15], offset = (pk[PayloadAt + 19] << 8) | pk[PayloadAt + 20];
                if (offset == 0 && ch == 30)
                {
                    for (var c = 0; c < 20; c++)
                        for (var l = 0; l < 24; l++)
                        {
                            if (keep.Contains(indexOf[c]))
                            {
                                var line = wip[c, l]; Array.Reverse(line); emit(indexOf[c], line[56..]);
                            }
                            Array.Clear(wip[c, l]);
                        }
                    segments++;
                }
                if (!MetimageCfg.TryGetValue(ch, out var cfg) || offset + SubPkt > LWidth) continue;
                var need = PayloadAt + (cfg.Depth == 17 ? 3027 - 6 : 3202 - 6);
                var d = pk; if (d.Length < need) { d = new byte[need]; Array.Copy(pk, d, pk.Length); }
                var bits = cfg.Depth; var vals = BitWords(d, PayloadAt + 44, 1400, bits);
                for (var i = 0; i < SubPkt; i++)
                    for (var l = 0; l < 24; l++)
                        wip[cfg.Index, l][offset + i] = (ushort)(vals[i * 25 + 1 + (cfg.Rev ? 23 - l : l)] >> (bits == 17 ? 1 : 2));
            }
            return segments;
        }

        // ---- 3MI ----------------------------------------------------------------------------------------

        /// <summary>3MI pictures of 520 x 520 words, each made of nine packets (marker 1 to 9 at byte 21); the two interleaved halves are laid side by side, the second mirrored.</summary>
        public static List<ushort[]> ThreeMi(IEnumerable<byte[]> packets)
        {
            var pics = new List<ushort[]>(); var buf = new byte[520 * 520 * 2]; const int Chunk = 60636 - 6 - 534 - 4;
            foreach (var p in packets)
            {
                if (Apid(p) != 1217 || p.Length - PayloadAt < 544) continue;
                var mkr = p[PayloadAt + 21]; if (mkr > 9 || mkr < 1) continue;
                var n = p.Length - PayloadAt - 540 - 4; var at = (mkr - 1) * Chunk;
                if (n <= 0 || at + n > buf.Length) n = Math.Max(0, Math.Min(n, buf.Length - at));
                Array.Copy(p, PayloadAt + 534 + 2, buf, at, n);
                if (mkr == 9)
                {
                    var img = new ushort[520 * 520]; for (var i = 0; i < img.Length; i++) img[i] = (ushort)((buf[i * 2] << 8) | buf[i * 2 + 1]);
                    var o = new ushort[520 * 520];
                    for (var y = 0; y < 520; y++)
                        for (var x = 0; x < 260; x++)
                        {
                            o[y * 520 + x] = img[(y * 260 + x) * 2];                    // first half
                            o[y * 520 + 260 + (259 - x)] = img[(y * 260 + x) * 2 + 1];   // second half, mirrored
                        }
                    pics.Add(o); Array.Clear(buf);
                }
            }
            return pics;
        }


        // ---- Sentinel-5 ---------------------------------------------------------------------------------

        /// <summary>One Sentinel-5 data stream: marker bytes (payload 15 and 29), bits per sample, first data byte, and the payload size of each packet making up a line.</summary>
        public sealed record S5Channel(int Mkr, int Mkr2, int Bits, int Offset, int[] PktSize)
        {
            public List<ushort> Img { get; } = new(); public int Lines;
        }

        public static readonly S5Channel[] S5Table =
        {
            new(140, 1, 17, 54, new[] { 15133 }),
            new(140, 2, 17, 54, new[] { 15133 }),
            new(140, 3, 17, 54, new[] { 15590 }),
            new(140, 4, 19, 54, new[] { 294 }),
            new(140, 5, 19, 54, new[] { 294 }),
            new(140, 6, 19, 54, new[] { 294 }),
            new(140, 7, 19, 54, new[] { 294 }),
            new(141, 1, 16, 42, new[] { 508 }),
            new(141, 2, 16, 42, new[] { 508 }),
            new(141, 11, 16, 42, new[] { 128 }),
            new(141, 12, 16, 42, new[] { 128 }),
            new(145, 1, 17, 54, new[] { 14220 }),
            new(145, 2, 17, 54, new[] { 14220 }),
            new(145, 3, 17, 54, new[] { 15133 }),
            new(145, 4, 19, 54, new[] { 280 }),
            new(145, 5, 19, 54, new[] { 284 }),
            new(145, 6, 19, 54, new[] { 280 }),
            new(145, 7, 19, 54, new[] { 284 }),
            new(146, 1, 16, 42, new[] { 508 }),
            new(146, 2, 16, 42, new[] { 508 }),
            new(146, 3, 16, 42, new[] { 276 }),
            new(146, 4, 16, 42, new[] { 276 }),
            new(146, 11, 16, 42, new[] { 128 }),
            new(146, 12, 16, 42, new[] { 128 }),
            new(150, 1, 18, 54, new[] { 65529, 37616 }),
            new(150, 2, 18, 54, new[] { 65529, 37616 }),
            new(150, 3, 18, 54, new[] { 65529, 37616 }),
            new(150, 4, 19, 54, new[] { 4588 }),
            new(150, 5, 19, 54, new[] { 4588 }),
            new(150, 6, 19, 54, new[] { 4588 }),
            new(150, 7, 19, 54, new[] { 4588 }),
            new(151, 1, 16, 42, new[] { 2820 }),
            new(151, 2, 16, 42, new[] { 2820 }),
            new(151, 3, 16, 42, new[] { 1432 }),
            new(151, 4, 16, 42, new[] { 1432 }),
            new(151, 11, 16, 42, new[] { 132 }),
            new(151, 12, 16, 42, new[] { 132 }),
            new(155, 1, 18, 54, new[] { 65529, 39074 }),
            new(155, 2, 18, 54, new[] { 65529, 39074 }),
            new(155, 3, 18, 54, new[] { 65529, 39074 }),
            new(155, 4, 19, 54, new[] { 4659 }),
            new(155, 5, 19, 54, new[] { 4659 }),
            new(155, 6, 19, 54, new[] { 4659 }),
            new(155, 7, 19, 54, new[] { 4659 }),
            new(156, 1, 16, 42, new[] { 2820 }),
            new(156, 2, 16, 42, new[] { 2820 }),
            new(156, 3, 16, 42, new[] { 1432 }),
            new(156, 4, 16, 42, new[] { 1432 }),
            new(156, 5, 16, 42, new[] { 1432 }),
            new(156, 6, 16, 42, new[] { 1432 }),
            new(156, 11, 16, 42, new[] { 132 }),
            new(156, 12, 16, 42, new[] { 132 }),
            new(160, 1, 18, 54, new[] { 33104 }),
            new(160, 2, 18, 54, new[] { 33104 }),
            new(160, 3, 18, 54, new[] { 33590 }),
            new(160, 4, 19, 54, new[] { 1510 }),
            new(160, 5, 19, 54, new[] { 1524 }),
            new(160, 6, 19, 54, new[] { 1510 }),
            new(160, 7, 19, 54, new[] { 1524 }),
            new(161, 1, 16, 42, new[] { 2820 }),
            new(161, 2, 16, 42, new[] { 2820 }),
            new(161, 3, 16, 42, new[] { 1432 }),
            new(161, 4, 16, 42, new[] { 1432 }),
            new(161, 5, 16, 42, new[] { 1432 }),
            new(161, 11, 16, 42, new[] { 132 }),
            new(161, 12, 16, 42, new[] { 132 }),
            new(165, 1, 18, 54, new[] { 42824 }),
            new(165, 2, 16, 54, new[] { 65530, 65530, 65530, 10034 }),
            new(165, 3, 16, 54, new[] { 65530, 65530, 65530, 10034 }),
            new(165, 4, 19, 54, new[] { 1823 }),
            new(165, 5, 19, 54, new[] { 1823 }),
            new(165, 6, 19, 54, new[] { 1823 }),
            new(165, 7, 19, 54, new[] { 1823 }),
            new(166, 1, 16, 42, new[] { 2820 }),
            new(166, 2, 16, 42, new[] { 2820 }),
            new(166, 3, 16, 42, new[] { 1432 }),
            new(166, 4, 16, 42, new[] { 1432 }),
            new(166, 5, 16, 42, new[] { 1432 }),
            new(166, 6, 16, 42, new[] { 1432 }),
            new(166, 7, 16, 42, new[] { 1432 }),
            new(166, 8, 16, 42, new[] { 1432 }),
            new(166, 11, 16, 42, new[] { 132 }),
            new(166, 12, 16, 42, new[] { 132 }),
            new(170, 1, 16, 54, new[] { 65530, 65530, 2596 }),
            new(170, 2, 16, 54, new[] { 65530, 65530, 2596 }),
            new(170, 3, 16, 54, new[] { 65530, 65530, 3028 }),
            new(170, 4, 19, 54, new[] { 9974 }),
            new(170, 5, 19, 54, new[] { 9974 }),
            new(170, 6, 19, 54, new[] { 9974 }),
            new(170, 7, 19, 54, new[] { 9974 }),
            new(171, 3, 16, 42, new[] { 1028 }),
            new(171, 4, 16, 42, new[] { 1028 }),
            new(171, 5, 16, 42, new[] { 1028 }),
            new(171, 6, 16, 42, new[] { 1028 }),
            new(171, 7, 16, 42, new[] { 1028 }),
            new(171, 8, 16, 42, new[] { 1028 }),
            new(171, 11, 16, 42, new[] { 124 }),
            new(171, 12, 16, 42, new[] { 124 }),
            new(180, 1, 16, 54, new[] { 65530, 62022 }),
            new(180, 2, 16, 54, new[] { 65530, 62022 }),
            new(180, 3, 16, 54, new[] { 65530, 62886 }),
            new(180, 4, 19, 54, new[] { 9526 }),
            new(180, 5, 19, 54, new[] { 9547 }),
            new(180, 6, 19, 54, new[] { 9526 }),
            new(180, 7, 19, 54, new[] { 9547 }),
            new(181, 3, 16, 42, new[] { 1028 }),
            new(181, 4, 16, 42, new[] { 1028 }),
            new(181, 5, 16, 42, new[] { 1028 }),
            new(181, 6, 16, 42, new[] { 1028 }),
            new(181, 7, 16, 42, new[] { 1028 }),
            new(181, 8, 16, 42, new[] { 1028 }),
            new(181, 11, 16, 42, new[] { 124 }),
            new(181, 12, 16, 42, new[] { 124 }),
        };

        private static void S5Line(S5Channel ch, byte[] pk, int size)
        {
            var d = new byte[PayloadAt + size]; Array.Copy(pk, d, Math.Min(pk.Length, d.Length));
            if (ch.Bits >= 17)
            {
                var len = (size - ch.Offset) * 8 / ch.Bits; var filled = Math.Max(0, (size - ch.Offset - 2) * 8 / ch.Bits);
                var v = BitWords(d, PayloadAt + ch.Offset, filled, ch.Bits);
                for (var i = 0; i < len; i++) ch.Img.Add(i < filled ? (ushort)(v[i] >> (ch.Bits - 16)) : (ushort)0);
            }
            else
            {
                var len = (size - ch.Offset - 2) / 2;
                for (var i = 0; i < len; i++) ch.Img.Add((ushort)((d[PayloadAt + ch.Offset + i * 2] << 8) | d[PayloadAt + ch.Offset + i * 2 + 1]));
            }
        }

        /// <summary>Sentinel-5: lines are rebuilt from the packets of every data stream (several packets per line for the big ones, joined by the sequence flags).</summary>
        public static S5Channel[] Sentinel5(IEnumerable<byte[]> packets)
        {
            var channels = S5Table.Select(c => new S5Channel(c.Mkr, c.Mkr2, c.Bits, c.Offset, c.PktSize)).ToArray();
            var open = new Dictionary<int, List<byte[]>>();
            void Line(List<byte[]> pkts)
            {
                var p0 = pkts[0]; if (p0.Length - PayloadAt <= 30) return;
                int mkr = p0[PayloadAt + 15], mkr2 = p0[PayloadAt + 29];
                foreach (var ch in channels)
                {
                    if (mkr != ch.Mkr || mkr2 != ch.Mkr2) continue;
                    if (pkts.Count < ch.PktSize.Length) return;
                    for (var i = 0; i < ch.PktSize.Length; i++) S5Line(ch, pkts[i], ch.PktSize[i]);
                    ch.Lines++; return;
                }
            }
            foreach (var pk in packets)
            {
                var apid = Apid(pk); if (apid == 2047 || apid == 1328) continue;
                var flag = pk[2] >> 6;
                if (flag == 3) Line(new List<byte[]> { pk });
                else if (flag == 1) open[apid] = new List<byte[]> { pk };
                else
                {
                    if (!open.TryGetValue(apid, out var l)) continue;                // a middle or last piece without a start: lost
                    l.Add(pk); if (flag == 2) Line(l);
                }
            }
            return channels;
        }

        /// <summary>Histogram equalisation of 16-bit words to 8 bits (zero stays zero: nothing received).</summary>
        internal static byte[] Equalize8(IReadOnlyList<ushort> v)
        {
            var h = new long[65536]; foreach (var x in v) h[x]++;
            long total = v.Count - h[0]; var map = new byte[65536]; long acc = 0;
            for (var i = 1; i < 65536; i++) { acc += h[i]; map[i] = total == 0 ? (byte)0 : (byte)Math.Clamp((int)Math.Round(acc * 255.0 / total), 1, 255); }
            var o = new byte[v.Count]; for (var i = 0; i < o.Length; i++) o[i] = map[v[i]];
            return o;
        }

        // ---- administrative messages --------------------------------------------------------------------

        /// <summary>The administrative messages (virtual channel 10, APID 577): bzip2 compressed XML from byte 39. Returns each message with its sequence number.</summary>
        public static List<(int Seq, string Xml)> AdminMessages(IEnumerable<byte[]> packets)
        {
            var list = new List<(int, string)>(); var seen = new HashSet<int>();
            foreach (var p in packets)
            {
                if (Apid(p) != 577 || p.Length - PayloadAt <= 39) continue;
                var seq = ((p[2] & 0x3F) << 8) | p[3];
                try
                {
                    var raw = new byte[p.Length - PayloadAt - 39]; Array.Copy(p, PayloadAt + 39, raw, 0, raw.Length);
                    var xml = System.Text.Encoding.UTF8.GetString(Bzip2Reader.Decompress(raw));
                    if (seen.Add(xml.GetHashCode())) list.Add((seq, xml));
                }
                catch (Exception) { }
            }
            return list;
        }

        /// <summary>The two-line elements inside an administrative message: (satellite number, name, line 1, line 2).</summary>
        public static List<(int Norad, string Name, string L1, string L2)> TlesOf(string xml)
        {
            var r = new List<(int, string, string, string)>();
            try
            {
                var doc = System.Xml.Linq.XDocument.Parse(xml);
                foreach (var m in doc.Descendants().Where(e => e.Name.LocalName == "message"))
                {
                    var lines = m.Descendants().Where(e => e.Name.LocalName is "line-1" or "line-2").Select(e => e.Value.Trim()).ToList();
                    int.TryParse((string?)m.Attribute("satellite-number"), out var norad);
                    for (var i = 0; i + 1 < lines.Count; i += 2) r.Add((norad, (string?)m.Attribute("satellite") ?? "", lines[i], lines[i + 1]));
                }
            }
            catch (Exception) { }
            return r;
        }

        // ---- the whole file -----------------------------------------------------------------------------

        /// <summary>The pictures of MWS, METimage and 3MI found in a file of CADUs; the files written.</summary>
        public static IReadOnlyList<string> Decode(string path, string outDir, Action<string>? log = null)
        {
            var files = new List<string>(); var scid = ScidOf(path); if (scid < 0) return files;
            Directory.CreateDirectory(outDir);
            log?.Invoke($"{SatNames[Array.IndexOf(Scids, scid)]}: MWS, METimage, 3MI, Sentinel-5 e messaggi amministrativi");
            try
            {
                var m = MwsPictures(Mws(Packets(path, scid, 13))); var lines = m[0].Count;
                if (lines > 2)
                {
                    for (var c = 0; c < 24; c++) files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"mws_{c + 1}.png"), m[c]));
                    log?.Invoke($"MWS: {lines} righe, 24 canali (conteggi grezzi)");
                }
            }
            catch (Exception ex) { log?.Invoke("MWS non riuscito: " + ex.Message); }
            try
            {
                // two passes over the file: the first for the 1st and 99th percentile of every channel, the second to write 8-bit pictures (the channels are wide: 3192 pixels)
                var hist = MetimageKeep.ToDictionary(c => c, _ => new long[65536]);
                var segments = Metimage(Packets(path, scid, 16), MetimageKeep, (c, line) => { var h = hist[c]; foreach (var v in line) h[v]++; });
                if (segments > 2)
                {
                    var lo = new Dictionary<int, int>(); var hi = new Dictionary<int, int>();
                    foreach (var c in MetimageKeep)
                    {
                        var h = hist[c]; long total = 0; for (var v = 1; v < 65536; v++) total += h[v];       // zero is "nothing received"
                        long acc = 0; int a = 1, b = 65535; var gotLo = false;
                        for (var v = 1; v < 65536; v++) { acc += h[v]; if (!gotLo && acc >= total / 100) { a = v; gotLo = true; } if (acc >= total - total / 100) { b = v; break; } }
                        lo[c] = a; hi[c] = Math.Max(a + 1, b);
                    }
                    var width0 = LWidth - 56; var pix = MetimageKeep.ToDictionary(c => c, _ => new byte[(long)segments * 24 * width0]); var fill = MetimageKeep.ToDictionary(c => c, _ => 0L);
                    Metimage(Packets(path, scid, 16), MetimageKeep, (c, line) =>
                    {
                        var l = pix[c]; var a = lo[c]; var s = 255.0 / (hi[c] - a); var at = fill[c];
                        if (at + line.Length > l.Length) return;
                        foreach (var v in line) l[at++] = v == 0 ? (byte)0 : (byte)Math.Clamp((int)Math.Round((v - a) * s), 1, 255);
                        fill[c] = at;
                    });
                    var width = LWidth - 56; var rows = segments * 24 - 24;       // the first flush is the empty segment before the first scan
                    var chans = new Dictionary<string, byte[]>();
                    foreach (var c in MetimageKeep)
                    {
                        var all = pix[c]; var useRows = (int)(fill[c] / width); if (useRows * width != all.Length) all = all.AsSpan(0, useRows * width).ToArray(); if (useRows < 24) continue;
                        var png = Path.Combine(outDir, $"metimage_{c}.png"); PngWriter.Save(png, all, width, useRows, 1); files.Add(png); chans["ch" + c] = all; rows = Math.Min(rows, useRows);
                    }
                    log?.Invoke($"METimage: {segments} segmenti, {MetimageKeep.Length} canali (conteggi grezzi)");
                    if (chans.Count > 0 && rows >= 24)
                    {
                        foreach (var k in chans.Keys.ToList()) if (chans[k].Length != width * rows) chans[k] = chans[k].AsSpan(0, width * rows).ToArray();
                        files.AddRange(SatDumpComposites.Save(SatDumpComposites.Metimage, chans, width, rows, outDir, "metimage"));
                    }
                }
            }
            catch (Exception ex) { log?.Invoke("METimage non riuscito: " + ex.Message); }
            GC.Collect(2, GCCollectionMode.Forced, true);
            try
            {
                var t = ThreeMi(Packets(path, scid, 14)); var n = 0;
                foreach (var img in t)
                {
                    var px = new byte[img.Length]; ushort mn = ushort.MaxValue, mx = 0;
                    foreach (var v in img) { if (v < mn) mn = v; if (v > mx) mx = v; }
                    for (var i = 0; i < px.Length; i++) px[i] = (byte)((img[i] - mn) * 255 / Math.Max(1, mx - mn));
                    var png = Path.Combine(outDir, $"3mi_{++n}.png"); PngWriter.Save(png, px, 520, 520, 1); files.Add(png);
                }
                if (n > 0) log?.Invoke($"3MI: {n} immagini");
            }
            catch (Exception ex) { log?.Invoke("3MI non riuscito: " + ex.Message); }
            try
            {
                var chs = Sentinel5(Packets(path, scid, 15)); var n = 0;
                foreach (var c in chs)
                {
                    if (c.Lines < 3) continue;
                    var w = c.Img.Count / c.Lines; if (w < 8) continue;
                    var png = Path.Combine(outDir, $"sentinel5_{c.Mkr}_{c.Mkr2}.png"); PngWriter.Save(png, Equalize8(c.Img.GetRange(0, w * c.Lines)), w, c.Lines, 1); files.Add(png); n++;
                    c.Img.Clear(); c.Img.TrimExcess(); if (n % 20 == 0) GC.Collect(2, GCCollectionMode.Forced, true);
                }
                if (n > 0) log?.Invoke($"Sentinel-5: {n} flussi di dati (equalizzati)");
            }
            catch (Exception ex) { log?.Invoke("Sentinel-5 non riuscito: " + ex.Message); }
            GC.Collect(2, GCCollectionMode.Forced, true);
            try
            {
                var msgs = AdminMessages(Packets(path, scid, 10)); var tles = new List<string>();
                foreach (var (seq, xml) in msgs)
                {
                    var f = Path.Combine(outDir, $"admin_{seq}.xml"); File.WriteAllText(f, xml); files.Add(f);
                    foreach (var t in TlesOf(xml)) tles.Add($"{t.Name}\n{t.L1}\n{t.L2}");
                }
                if (tles.Count > 0) { var f = Path.Combine(outDir, "admin_tle.txt"); File.WriteAllText(f, string.Join("\n", tles.Distinct()) + "\n"); files.Add(f); }
                if (msgs.Count > 0) log?.Invoke($"Messaggi amministrativi: {msgs.Count}, elementi orbitali: {tles.Distinct().Count()}");
            }
            catch (Exception ex) { log?.Invoke("Messaggi amministrativi non riusciti: " + ex.Message); }
            return files;
        }
    }
}
