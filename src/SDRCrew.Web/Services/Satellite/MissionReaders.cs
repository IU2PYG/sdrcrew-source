using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Instrument readers ported from SatDump's plugins (GPL-3, credited in the program) for missions we have no real recording of in the public archive: EarthCARE MSI and ATLID,
    /// GCOM-W1 AMSR2, Landsat 8/9 TIRS and AIM CIPS. They work on the space packets that <see cref="CcsdsDump"/> writes as <c>vcN_apidM.bin</c>. Raw counts, no calibration.
    /// NOT verified on a real recording (there is none): only on packets built here from the layout read in SatDump's source, so a wrong offset would not show.
    /// </summary>
    public static class MissionReaders
    {
        /// <summary>Big-endian unpacking of <paramref name="bits"/>-bit words (MSB first) from <paramref name="n"/> bytes at <paramref name="at"/>; the same as SatDump's repackBytesTo10/12/17bits.</summary>
        internal static uint[] Unpack(byte[] d, int at, int n, int bits)
        {
            var words = new List<uint>(n * 8 / bits); uint sh = 0; var have = 0; var mask = (1u << bits) - 1;
            for (var i = 0; i < n && at + i < d.Length; i++)
                for (var b = 7; b >= 0; b--)
                {
                    sh = ((sh << 1) | (uint)((d[at + i] >> b) & 1)) & mask;
                    if (++have == bits) { words.Add(sh); have = 0; }
                }
            return words.ToArray();
        }

        private static ushort[] Row(int width) => new ushort[width];

        /// <summary>EarthCARE MSI (virtual channel 5, APID 1100): seven channels of 360 words; a row ends with channel 7. payload = packet bytes after the 6-byte header.</summary>
        public static List<List<ushort[]>> Msi(IEnumerable<byte[]> packets)
        {
            var ch = Enumerable.Range(0, 7).Select(_ => new List<ushort[]>()).ToList(); var lines = 0;
            foreach (var p in packets)
            {
                var pl = p.Length - 6; if (pl < 802) continue;
                var id = p[6 + 19]; if (id < 1 || id > 7) continue;
                foreach (var c in ch) while (c.Count <= lines) c.Add(Row(360));
                var row = ch[id - 1][lines];
                for (var i = 0; i < 360; i++) row[i] = (ushort)((p[6 + 56 + i * 2] << 8) | p[6 + 56 + i * 2 + 1]);
                if (id == 7) lines++;
            }
            foreach (var c in ch) if (c.Count > lines) c.RemoveRange(lines, c.Count - lines);
            return ch;
        }

        /// <summary>EarthCARE ATLID (virtual channel 6, APID 1228): rows of 216 words from payload byte 28, only packets whose byte 23 is 0.</summary>
        public static List<ushort[]> Atlid(IEnumerable<byte[]> packets)
        {
            var rows = new List<ushort[]>();
            foreach (var p in packets)
            {
                if (p.Length - 6 < 460 || p[6 + 23] != 0) continue;   // SatDump tests for 429 but reads up to byte 459
                var row = Row(216); for (var i = 0; i < 216; i++) row[i] = (ushort)((p[6 + 28 + i * 2] << 8) | p[6 + 28 + i * 2 + 1]);
                rows.Add(row);
            }
            return rows;
        }

        /// <summary>GCOM-W1 AMSR2 (virtual channel 17, APID 1576): 20 channels, 243 pixels per scan, 25 pixels per packet, up to 20 packets a scan; the first packet of a group (sequence flag 01) closes the scan, as SatDump counts it.</summary>
        public static List<List<ushort[]>> Amsr2(IEnumerable<byte[]> packets)
        {
            var ch = Enumerable.Range(0, 20).Select(_ => new List<ushort[]>()).ToList(); var lines = 0; var cur = 0;
            foreach (var p in packets)
            {
                if (p.Length - 6 < 1018) continue;
                foreach (var c in ch) while (c.Count <= lines) c.Add(Row(243));
                if (cur < 20)
                    for (var i = 0; i < 25; i++)
                        for (var c = 0; c < 20; c++)
                        {
                            var off = 6 + 10 + 2 * (i * 20 + c); int val = (p[off] << 8) | p[off + 1];
                            var sign = ((val >> 11) & 1) != 0; val &= 0x7FF; if (!sign) val += 2048;
                            var px = cur * 25 + i; if (px < 243) ch[c][lines][px] = (ushort)(val << 4);
                        }
                cur++;
                if ((p[2] >> 6) == 0b01) { lines++; cur = 0; }
            }
            foreach (var c in ch) if (c.Count > lines) c.RemoveRange(lines, c.Count - lines);
            return ch;
        }

        /// <summary>Landsat 8/9 TIRS (virtual channel 5, APIDs 1792-1794): each APID gives three channels of 1280 pixels (two detector columns of 640, interleaved) from 12-bit words starting at payload byte 31.</summary>
        public static List<List<ushort[]>> Tirs(IEnumerable<byte[]> packets)
        {
            var ch = Enumerable.Range(0, 3).Select(_ => new List<ushort[]>()).ToList();
            foreach (var p in packets)
            {
                if (p.Length - 6 < 5848) continue;
                var w = Unpack(p, 6 + 31, 5848 - 31, 12); if (w.Length < 3875) continue;
                var rows = new[] { Row(1280), Row(1280), Row(1280) };
                for (var i = 0; i < 640; i++)
                {
                    rows[0][i * 2] = (ushort)(w[i] << 4); rows[0][i * 2 + 1] = (ushort)(w[1941 + i] << 4);
                    rows[1][i * 2] = (ushort)(w[647 + i] << 4); rows[1][i * 2 + 1] = (ushort)(w[2588 + i] << 4);
                    rows[2][i * 2] = (ushort)(w[1294 + i] << 4); rows[2][i * 2 + 1] = (ushort)(w[3235 + i] << 4);
                }
                for (var c = 0; c < 3; c++) ch[c].Add(rows[c]);
            }
            return ch;
        }

        private static double Root2n(int v, bool optimised)
        {
            const double delta = 510, gamma = 543;
            var limit = optimised ? gamma : delta;
            return v > limit ? Math.Pow(v - delta - 1.0, 2) / 2.0 : v;
        }

        /// <summary>AIM CIPS cameras (virtual channel 1, APIDs 360-363; the first and third are 340 wide, the other two 170). Each packet carries up to 774 ten-bit (square-root compressed) or 455 seventeen-bit pixels from <c>start_pixel</c>; start pixel 0 begins a new picture. Each picture is returned as w*h values.</summary>
        public static List<ushort[]> Cips(IEnumerable<byte[]> packets, int width, int height)
        {
            var images = new List<ushort[]>{ new ushort[width * height] }; var size = width * height;
            foreach (var p0 in packets)
            {
                var p = p0.Length >= 6 + 1018 ? p0 : p0.Concat(new byte[6 + 1018 - p0.Length]).ToArray();
                var start = (p[6 + 13 + 8] << 16) | (p[6 + 13 + 9] << 8) | p[6 + 13 + 10]; var bits = p[6 + 13 + 11]; var scheme = p[6 + 13 + 16] >> 3;
                if (start == 0 && images[^1].Any(v => v != 0)) images.Add(new ushort[size]);
                var img = images[^1];
                if (bits == 10)
                {
                    var w = Unpack(p, 6 + 48, 968, 10);
                    for (int i = start, k = 0; i < size && k < 774 && k < w.Length; i++, k++)
                    { var v = Root2n((int)w[k], scheme == 1) / 2.0; img[i] = (ushort)Math.Clamp((int)v, 0, 65535); }
                }
                else if (bits == 17)
                {
                    var w = Unpack(p, 6 + 48, 968, 17);
                    for (int i = start, k = 0; i < size && k < 455 && k < w.Length; i++, k++)
                    { var v = w[k] / 2.0; img[i] = (ushort)Math.Clamp((int)v, 0, 65535); }
                }
            }
            if (images.Count > 0 && images[^1].All(v => v == 0)) images.RemoveAt(images.Count - 1);
            return images;
        }

        private static IEnumerable<byte[]> Packets(string dir, int vc, params int[] apids) =>
            apids.SelectMany(a => { var f = Path.Combine(dir, $"vc{vc}_apid{a}.bin"); return File.Exists(f) ? ProbaVSband.ReadPacketFile(f) : Enumerable.Empty<byte[]>(); });

        /// <summary>Looks in the folder of packets written by <see cref="CcsdsDump"/> for these missions and writes their pictures under <paramref name="outDir"/>; returns the files.</summary>
        public static IReadOnlyList<string> Decode(string packetDir, string outDir, Action<string>? log = null)
        {
            var files = new List<string>();
            void Save(string name, IReadOnlyList<ushort[]> rows, int minRows = 4)
            { if (rows.Count < minRows) return; Directory.CreateDirectory(outDir); files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, name + ".png"), rows)); }

            var msi = Msi(Packets(packetDir, 5, 1100)); if (msi[0].Count >= 4) { log?.Invoke($"EarthCARE MSI: {msi[0].Count}"); for (var c = 0; c < 7; c++) Save($"msi_{c + 1}", msi[c]); }
            var atl = Atlid(Packets(packetDir, 6, 1228)); if (atl.Count >= 4) { log?.Invoke($"EarthCARE ATLID: {atl.Count}"); Save("atlid", atl); }
            var am = Amsr2(Packets(packetDir, 17, 1576)); if (am[0].Count >= 4) { log?.Invoke($"GCOM-W1 AMSR2: {am[0].Count}"); for (var c = 0; c < 20; c++) Save($"amsr2_{c + 1}", am[c]); }
            for (var g = 0; g < 3; g++)
            {
                var ti = Tirs(Packets(packetDir, 5, 1792 + g)); if (ti[0].Count < 4) continue;
                log?.Invoke($"Landsat TIRS ({1792 + g}): {ti[0].Count}"); for (var c = 0; c < 3; c++) Save($"tirs_{g * 3 + c + 1}", ti[c]);
            }
            for (var k = 0; k < 4; k++)
            {
                var pk = Packets(packetDir, 1, 360 + k).ToList(); if (pk.Count == 0) continue;
                var (w, h) = k % 2 == 0 ? (340, 170) : (170, 340); var imgs = Cips(pk, w, h); var n = 0;
                foreach (var im in imgs)
                {
                    var rows = new List<ushort[]>(); for (var y = 0; y < h; y++) rows.Add(im.AsSpan(y * w, w).ToArray());
                    Directory.CreateDirectory(outDir); files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"cips{k + 1}_{++n}.png"), rows));
                }
                if (n > 0) log?.Invoke($"AIM CIPS {k + 1}: {n}");
            }
            return files;
        }
    }
}
