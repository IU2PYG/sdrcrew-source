using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Three more instruments of FengYun-3D (spacecraft 52) from its AHRPT frames: the MWRI microwave radiometer (virtual channel 10, 10 channels of 266
    /// samples per line), the MWTS-2 temperature sounder (virtual channel 12, APID 7, 16 channels of 90 samples per scan) and the WAI wide-angle aurora imager
    /// (virtual channel 5, 832 x 832 images). Layouts as documented by SatDump's readers (facts only), checked on one real recording against the Sat Archive's
    /// pictures. Raw counts: no calibration, no geolocation.
    /// </summary>
    public static class Fy3dInstruments
    {
        private const int Scid = 52, MwriBits = 60368, MwriChannels = 10, MwriSamples = 266, MwtsChannels = 16, MwtsSamples = 90, WaiBits = 524336, WaiSide = 832;
        private const ulong MwriSync = 0xEB901ACFFC1DUL, WaiSync = 0x55AA55AA55AAUL, Mask48 = 0xFFFFFFFFFFFFUL;

        public static bool Looks(string path)
        {
            if (!File.Exists(path)) return false;
            using var f = File.OpenRead(path);
            var b = new byte[1024];
            int mwri = 0, mwts = 0;
            for (var n = 0; n < 60000 && f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length; n++)
            {
                if (b[0] != 0x1A || b[1] != 0xCF || b[2] != 0xFC || b[3] != 0x1D || (((b[4] & 0x3F) << 2) | (b[5] >> 6)) != Scid) continue;
                var vc = b[5] & 0x3F;
                if (vc == 10) mwri++; else if (vc == 12) mwts++;
            }
            return mwri >= 20 && mwts >= 20;
        }

        private static IEnumerable<byte[]> Vcdus(string path)
        {
            using var f = new BufferedStream(File.OpenRead(path), 1 << 20);
            var b = new byte[1024];
            while (f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length)
            {
                if (b[0] != 0x1A || b[1] != 0xCF || b[2] != 0xFC || b[3] != 0x1D || (((b[4] & 0x3F) << 2) | (b[5] >> 6)) != Scid) continue;
                yield return b.AsSpan(4, 892).ToArray();
            }
        }

        /// <summary>The data zones (882 bytes after the 10 header bytes) of one virtual channel as a continuous stream; short gaps are filled with zeros.</summary>
        private static byte[] Stream(string path, int virtualChannel)
        {
            var ms = new MemoryStream();
            var last = -1;
            foreach (var v in Vcdus(path))
            {
                if ((v[1] & 0x3F) != virtualChannel) continue;
                var count = (v[2] << 16) | (v[3] << 8) | v[4];
                if (last >= 0)
                {
                    var gap = (count - last - 1) & 0xFFFFFF;
                    if (gap is > 0 and < 200) ms.Write(new byte[882 * gap]);
                }
                last = count;
                ms.Write(v, 10, 882);
            }
            return ms.ToArray();
        }

        /// <summary>The bit positions where a 48-bit pattern starts, at any alignment.</summary>
        private static List<long> Syncs(byte[] data, ulong pattern)
        {
            var found = new List<long>();
            ulong reg = 0;
            long bit = 0;
            foreach (var by in data)
                for (var k = 7; k >= 0; k--)
                {
                    reg = ((reg << 1) | (uint)((by >> k) & 1)) & Mask48;
                    if (bit >= 47 && reg == pattern) found.Add(bit - 47);
                    bit++;
                }
            return found;
        }

        private static byte[]? Bytes(byte[] data, long bitStart, int count)
        {
            var at = (int)(bitStart >> 3); var shift = (int)(bitStart & 7);
            if (at + count + (shift > 0 ? 1 : 0) > data.Length) return null;
            var r = new byte[count];
            for (var i = 0; i < count; i++) r[i] = shift == 0 ? data[at + i] : (byte)((data[at + i] << shift) | (data[at + i + 1] >> (8 - shift)));
            return r;
        }

        /// <summary>MWRI: [channel][line] rows of 266 counts. A frame of 7546 bytes starts at its 48-bit sync; channel c, sample i is the 16-bit little-endian word at 200 + 727 c + 2 i, stored in reverse order along the line.</summary>
        public static List<ushort[]>[] Mwri(string path)
        {
            var result = Enumerable.Range(0, MwriChannels).Select(_ => new List<ushort[]>()).ToArray();
            var data = Stream(path, 10);
            foreach (var s in Syncs(data, MwriSync))
            {
                var f = Bytes(data, s, MwriBits / 8);
                if (f == null) continue;
                for (var c = 0; c < MwriChannels; c++)
                {
                    var row = new ushort[MwriSamples];
                    for (var i = 0; i < MwriSamples; i++) { var at = 200 + c * 727 + i * 2; row[MwriSamples - 1 - i] = (ushort)(f[at] | f[at + 1] << 8); }
                    result[c].Add(row);
                }
            }
            return result;
        }

        /// <summary>MWTS-2: [channel][scan] rows of 90 counts, scans in time order. Packets of APID 7 carry a marker (1 opens a scan, 2-4 hold 30 samples each of 16 interleaved channels as 16-bit big-endian words from byte 38 of the payload); the scan's time is at payload bytes 4-11.</summary>
        public static List<ushort[]>[] Mwts2(string path)
        {
            var rows = new SortedDictionary<ulong, ushort[][]>();
            ushort[][]? cur = null;
            foreach (var p in SpacePackets.Read(Vcdus(path), 12, headerAt: 8, zoneStart: 10))
            {
                if ((((p[0] & 7) << 8) | p[1]) != 7 || p.Length < 6 + 1018) continue;
                var marker = (p[6] >> 4) & 7;
                if (marker == 1)
                {
                    ulong key = 0;
                    for (var i = 4; i < 12; i++) key = (key << 8) | p[6 + i];
                    if (!rows.TryGetValue(key, out cur)) rows[key] = cur = Enumerable.Range(0, MwtsChannels).Select(_ => new ushort[MwtsSamples]).ToArray();
                }
                else if (marker is >= 2 and <= 4 && cur != null)
                    for (var s = 0; s < 30; s++)
                        for (var c = 0; c < MwtsChannels; c++)
                        {
                            var at = 6 + 38 + 2 * (s * 16 + c);
                            cur[c][(marker - 2) * 30 + s] = (ushort)(p[at] << 8 | p[at + 1]);
                        }
            }
            var result = Enumerable.Range(0, MwtsChannels).Select(_ => new List<ushort[]>()).ToArray();
            foreach (var scan in rows.Values)
                for (var c = 0; c < MwtsChannels; c++) result[c].Add(scan[c]);
            return result;
        }

        /// <summary>Time keys (the 8 bytes at payload 4-11) of the MWTS-2 scans with the number of the 1024-byte frame of the file in which each packet was completed.</summary>
        public static List<(long Frame, ulong Key)> Mwts2Keys(string path)
        {
            long frame = 0; var list = new List<(long, ulong)>();
            IEnumerable<byte[]> Counted()
            {
                using var f = new BufferedStream(File.OpenRead(path), 1 << 20); var b = new byte[1024];
                while (f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length)
                {
                    frame++;
                    if (b[0] != 0x1A || b[1] != 0xCF || b[2] != 0xFC || b[3] != 0x1D || (((b[4] & 0x3F) << 2) | (b[5] >> 6)) != Scid) continue;
                    yield return b.AsSpan(4, 892).ToArray();
                }
            }
            foreach (var p in SpacePackets.Read(Counted(), 12, headerAt: 8, zoneStart: 10))
            {
                if ((((p[0] & 7) << 8) | p[1]) != 7 || p.Length < 6 + 1018 || ((p[6] >> 4) & 7) != 1) continue;
                ulong key = 0; for (var i = 4; i < 12; i++) key = (key << 8) | p[6 + i];
                list.Add((frame, key));
            }
            return list;
        }

        /// <summary>WAI: images of 832 x 832 counts. Frames of 65 542 bytes start at a 48-bit sync; a marker (top 2 bits of byte 10) of 1 starts a new image (32 591 words from byte 320), 2 gives 3603 words and anything else 32 737 words, both from byte 68; the words (16-bit big-endian) fill the image in order.</summary>
        public static List<List<ushort[]>> Wai(string path)
        {
            var images = new List<List<ushort[]>>();
            var data = Stream(path, 5);
            ushort[]? cur = null; var fill = 0;
            foreach (var s in Syncs(data, WaiSync))
            {
                var f = Bytes(data, s, WaiBits / 8);
                if (f == null) continue;
                int marker = f[10] >> 6, start = marker == 1 ? 320 : 68, count = marker == 1 ? 32591 : marker == 2 ? 3603 : 32737;
                if (marker == 1) { cur = new ushort[WaiSide * WaiSide]; fill = 0; images.Add(new List<ushort[]> { cur }); }
                if (cur == null) continue;
                for (var i = 0; i < count && fill < cur.Length; i++, fill++) cur[fill] = (ushort)(f[start + 2 * i] << 8 | f[start + 2 * i + 1]);
            }
            return images.Select(l => Enumerable.Range(0, WaiSide).Select(r => l[0].AsSpan(r * WaiSide, WaiSide).ToArray()).ToList()).ToList();
        }

        /// <summary>Pictures of the three instruments (mwri_N.png, mwts2_N.png, wai_N.png).</summary>
        public static IReadOnlyList<string> Decode(string path, string outDir, Action<string>? log = null)
        {
            var files = new List<string>();
            Directory.CreateDirectory(outDir);
            void Try(string name, Action work) { try { work(); } catch (Exception ex) { log?.Invoke(name + " non riuscito: " + ex.Message); } }
            Try("MWRI", () =>
            {
                var m = Mwri(path);
                if (m[0].Count >= 8) for (var c = 0; c < MwriChannels; c++) files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"mwri_{c + 1}.png"), m[c]));
                log?.Invoke($"MWRI: {m[0].Count} righe, {MwriChannels} canali (conteggi grezzi)");
            });
            Try("MWTS-2", () =>
            {
                var m = Mwts2(path);
                if (m[0].Count >= 8) for (var c = 0; c < MwtsChannels; c++) files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"mwts2_{c + 1}.png"), m[c]));
                log?.Invoke($"MWTS-2: {m[0].Count} scansioni, {MwtsChannels} canali (conteggi grezzi)");
            });
            Try("WAI", () =>
            {
                var w = Wai(path);
                for (var i = 0; i < w.Count; i++) files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"wai_{i + 1}.png"), w[i], zeroIsMissing: true));
                log?.Invoke($"WAI: {w.Count} immagini");
            });
            return files;
        }
    }
}
