using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Two instruments of FengYun-3E (spacecraft 56) from its AHRPT frames: the XEUVI soft X-ray and extreme-ultraviolet solar imager (virtual channel 5, 1073 x 1035
    /// counts) and the WindRAD scatterometer (C band on virtual channel 10, 758 samples per line, and Ku band on channel 18, 1065 samples per line; four
    /// polarisation products). Ported from SatDump's <c>xeuvi_reader</c> and <c>windrad_reader</c> (GPL-3, credited in the program). Raw counts: no calibration, no geolocation.
    /// </summary>
    public static class Fy3eInstruments
    {
        private const int Scid = 56, XeuviBits = 519328, XeuviW = 1073, XeuviH = 1035;
        private const ulong XeuviSync = 0x55AA55AA55AAUL, Mask48 = 0xFFFFFFFFFFFFUL;

        public static bool Looks(string path)
        {
            if (!File.Exists(path)) return false;
            using var f = File.OpenRead(path);
            var b = new byte[1024]; int vc5 = 0, vc10 = 0;
            for (var n = 0; n < 80000 && f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length; n++)
            {
                if (b[0] != 0x1A || b[1] != 0xCF || b[2] != 0xFC || b[3] != 0x1D || (((b[4] & 0x3F) << 2) | (b[5] >> 6)) != Scid) continue;
                var vc = b[5] & 0x3F; if (vc == 5) vc5++; else if (vc == 10) vc10++;
            }
            return vc5 >= 20 && vc10 >= 20;
        }

        private static byte[] Stream(string path, int virtualChannel)
        {
            var ms = new MemoryStream();
            using var f = new BufferedStream(File.OpenRead(path), 1 << 20); var b = new byte[1024];
            while (f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length)
            {
                if (b[0] != 0x1A || b[1] != 0xCF || b[2] != 0xFC || b[3] != 0x1D || (((b[4] & 0x3F) << 2) | (b[5] >> 6)) != Scid || (b[5] & 0x3F) != virtualChannel) continue;
                ms.Write(b, 14, 882);
            }
            return ms.ToArray();
        }

        /// <summary>The frames that start with <paramref name="sync"/> (of <paramref name="syncBits"/> bits) at any bit alignment, the sync included, as SatDump's deframer cuts them: a frame ends at <paramref name="frameBits"/> bits or at the next sync, whichever comes first, and is padded with zeros to its full length.</summary>
        private static IEnumerable<byte[]> Frames(byte[] data, ulong sync, int syncBits, int frameBits)
        {
            var mask = syncBits == 64 ? ulong.MaxValue : (1UL << syncBits) - 1; ulong reg = 0; long bit = 0; var starts = new List<long>();
            foreach (var by in data)
                for (var k = 7; k >= 0; k--, bit++)
                {
                    reg = ((reg << 1) | (uint)((by >> k) & 1)) & mask;
                    if (bit >= syncBits - 1 && reg == sync) starts.Add(bit - (syncBits - 1));
                }
            var size = frameBits / 8;
            for (var i = 0; i < starts.Count; i++)
            {
                var end = starts[i] + frameBits;
                if (i + 1 < starts.Count && starts[i + 1] + syncBits < end) end = starts[i + 1] + syncBits;
                var have = (int)((end - starts[i]) / 8);
                var raw = BytesAt(data, starts[i], Math.Min(have, size)); if (raw == null) yield break;
                if (raw.Length == size) { yield return raw; continue; }
                var f = new byte[size]; Array.Copy(raw, f, raw.Length); yield return f;
            }
        }

        private static byte[]? BytesAt(byte[] data, long bitStart, int count)
        {
            var at = (int)(bitStart >> 3); var shift = (int)(bitStart & 7);
            if (at + count + (shift > 0 ? 1 : 0) > data.Length) return null;
            var r = new byte[count];
            for (var i = 0; i < count; i++) r[i] = shift == 0 ? data[at + i] : (byte)((data[at + i] << shift) | (data[at + i + 1] >> (8 - shift)));
            return r;
        }

        /// <summary>XEUVI: each frame is one 1073-word line (or a part of one, or the end), found by the counter in its bytes 34-35; a start marker (top 2 bits of byte 10) closes the picture being built and starts the next.</summary>
        public static List<List<ushort[]>> Xeuvi(string path)
        {
            var pictures = new List<List<ushort[]>>(); var image = new ushort[XeuviW * XeuviH];
            void Write() { pictures.Add(Enumerable.Range(0, XeuviH).Select(r => image.AsSpan(r * XeuviW, XeuviW).ToArray()).ToList()); Array.Clear(image); }
            foreach (var p in Frames(Stream(path, 5), XeuviSync, 48, XeuviBits))
            {
                var cnt = ((p[34] << 8) | p[35]) + 1; var marker = p[10] >> 6;
                if (cnt > 1021 && marker != 1) continue;
                if (marker == 2) { for (var i = 0; i < 30044 / 2; i++) if (cnt * XeuviW + i < image.Length) image[cnt * XeuviW + i] = (ushort)((p[34 + i * 2] << 8) | p[34 + i * 2 + 1]); }
                else if (marker == 1)
                {
                    Write();
                    for (var i = 0; i < 64380 / 2 - XeuviW; i++) image[i] = (ushort)((p[536 + 2146 + i * 2] << 8) | p[536 + 2146 + i * 2 + 1]);
                }
                else { for (var i = 0; i < 64380 / 2; i++) if (cnt * XeuviW + i < image.Length) image[cnt * XeuviW + i] = (ushort)((p[34 + i * 2] << 8) | p[34 + i * 2 + 1]); }
            }
            Write(); return pictures.Where(pic => pic.Any(r => r.Any(v => v != 0))).ToList();
        }

        /// <summary>WindRAD pictures of one band: (polarisation 1..4, rows). Frames of 1645 bytes (C band) or 2259 bytes (Ku band); a marker (bits 3-5 of byte 6) of 0 or 1 gives one row of 16-bit floating-point words (sign, 5-bit exponent, 10-bit significand) for polarisation 1 or 2, a rise from marker 5 to 1 closes the picture.</summary>
        public static List<(int Pol, List<ushort[]> Rows)> WindRad(string path, int virtualChannel, int width)
        {
            var result = new List<(int, List<ushort[]>)>();
            var frames = virtualChannel == 10 ? Frames(Stream(path, 10), 0xFAF355AAUL, 32, 13160) : Frames(Stream(path, 18), 0xFAF3AABBUL, 32, 18072);
            var chans = new List<ushort[]>[2] { new(), new() }; var lines = 0; var lastMarker = 0; var lastMarker2 = 0;
            void Save(int ch, int pol) => result.Add((pol, Enumerable.Range(0, lines).Select(r => r < chans[ch].Count ? chans[ch][r] : new ushort[width]).ToList()));
            foreach (var p in frames)
            {
                if (p.Length < 1645) continue;
                var marker = (p[6] >> 3) & 7;
                if (lastMarker == 5 && marker == 1)
                {
                    if (lastMarker2 == 21) { Save(0, 1); Save(1, 2); } else { Save(0, 3); Save(1, 4); }
                    lines = 0;
                }
                lastMarker = marker;
                if (marker == 3) lastMarker2 = p[15] >> 2;
                if (marker > 1) continue;
                var row = new ushort[width];
                for (var i = 0; i < width && 17 + i * 2 + 1 < p.Length; i++)
                {
                    var sign = ((p[17 + i * 2] >> 7) & 1) != 0; float exponent = (p[17 + i * 2] >> 2) & 31; float significand = ((p[17 + i * 2] & 3) << 8) | p[17 + i * 2 + 1];
                    var v = (sign ? -1 : 1) * significand * MathF.Pow(2, exponent - 15) / 500f;
                    row[i] = (ushort)Math.Clamp(v, 0f, 65535f);
                }
                while (chans[marker].Count <= lines) chans[marker].Add(new ushort[width]);
                chans[marker][lines] = row;
                if (marker == 1) lines++;
            }
            return result;
        }

        /// <summary>Pictures: xeuvi_N.png, windrad_c_polP_N.png and windrad_ku_polP_N.png.</summary>
        public static IReadOnlyList<string> Decode(string path, string outDir, Action<string>? log = null)
        {
            var files = new List<string>(); Directory.CreateDirectory(outDir);
            void Try(string name, Action work) { try { work(); } catch (Exception ex) { log?.Invoke(name + " non riuscito: " + ex.Message); } }
            Try("XEUVI", () =>
            {
                var x = Xeuvi(path);
                for (var i = 0; i < x.Count; i++) files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"xeuvi_{i + 1}.png"), x[i], zeroIsMissing: true));
                log?.Invoke($"XEUVI: {x.Count} immagini (conteggi grezzi)");
            });
            foreach (var (name, vc, w, tag) in new[] { ("WindRAD banda C", 10, 758, "c"), ("WindRAD banda Ku", 18, 1065, "ku") })
                Try(name, () =>
                {
                    var pics = WindRad(path, vc, w); var n = 0; var per = new int[5];
                    foreach (var (pol, rows) in pics) if (rows.Count >= 8) { files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"windrad_{tag}_pol{pol}_{++per[pol]}.png"), rows, zeroIsMissing: true)); n++; }
                    log?.Invoke($"{name}: {n} immagini");
                });
            return files;
        }
    }
}
