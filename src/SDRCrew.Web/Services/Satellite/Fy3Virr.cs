using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// FengYun-3 (A, B, C) AHRPT: VIRR scan lines from CADU frames. VIRR is carried on virtual channel 5 as a plain bit stream (M-PDU field 3FFF, no source packets): the 882-byte data
    /// zones of consecutive frames concatenate into lines of 20 840 ten-bit words (208 400 bits) that begin with the 60-bit synchronisation pattern A116FD719D83C95; words 349 + 10 p + c
    /// (p = 0..2047, c = 0..9) are the pixels of the ten channels. The layout was recovered by analysing real frames (the instrument format is not in any open document we could read);
    /// channel order 1..10 is inferred, the header/telemetry words (time, scan angle, black body, space view) are not decoded.
    /// </summary>
    public static class Fy3Virr
    {
        public sealed record Result(int Vcdus, int Lines, IReadOnlyList<string> Images);
        private const ulong Sync = 0xA116FD719D83C95UL; private const int LineBits = 208400, Words = 20840, Px = 2048, Ch = 10, FirstPixelWord = 349;

        /// <summary>VCDUs (892 bytes: 6 header, 2 insert zone, 2 M-PDU header, 882 data) in time order → VIRR channel pictures.</summary>
        public static Result Assemble(IEnumerable<byte[]> vcdus, string outDir, Action<string>? log = null, DateTime? midUtc = null, Func<(string L1, string L2)?>? tle = null, double dtSeconds = 0, bool flip = true)
        {
            Directory.CreateDirectory(outDir); var stream = new List<byte>(1 << 24); var nv = 0; var last = -1; var vc5 = 0;
            foreach (var v in vcdus)
            {
                if (v.Length < 892) continue; nv++; if ((v[1] & 0x3F) != 5) continue; vc5++;
                var cnt = (v[2] << 16) | (v[3] << 8) | v[4];
                if (last >= 0) { var gap = (cnt - last - 1) & 0xFFFFFF; if (gap > 0 && gap < 200) stream.AddRange(new byte[882 * gap]); }
                last = cnt; for (var i = 10; i < 892; i++) stream.Add(v[i]);
            }
            var data = stream.ToArray(); var nbits = (long)data.Length * 8;
            // every position whose 60 bits match the sync pattern within 6 errors
            var starts = new List<long>(); ulong reg = 0; long lastHit = -100000;
            for (long b = 0; b < nbits; b++)
            {
                reg = (reg << 1) | (uint)((data[b >> 3] >> (7 - (int)(b & 7))) & 1);
                if (b >= 59 && BitOperations.PopCount((reg & 0x0FFFFFFFFFFFFFFFUL) ^ Sync) <= 6 && b - 59 - lastHit > 1000) { lastHit = b - 59; starts.Add(b - 59); }
            }
            var lines = new List<byte[]>[Ch]; for (var c = 0; c < Ch; c++) lines[c] = new List<byte[]>();
            int Word(long start, int w) { long bit = start + 10L * w; var v = 0; for (var k = 0; k < 10; k++) { var q = bit + k; v = (v << 1) | ((data[q >> 3] >> (7 - (int)(q & 7))) & 1); } return v; }
            foreach (var s in starts)
            {
                if (s + LineBits > nbits) break; var rows = new byte[Ch][]; for (var c = 0; c < Ch; c++) rows[c] = new byte[Px];
                for (var p = 0; p < Px; p++) for (var c = 0; c < Ch; c++) rows[c][p] = (byte)(Word(s, FirstPixelWord + Ch * p + c) >> 2);
                for (var c = 0; c < Ch; c++) lines[c].Add(rows[c]);
            }
            var images = new List<string>(); var n = lines[0].Count; var chans = new Dictionary<string, byte[]>();
            if (n > 0)
                for (var c = 0; c < Ch; c++)
                {
                    var img = new byte[Px * n]; for (var r = 0; r < n; r++) Array.Copy(lines[c][r], 0, img, r * Px, Px); Stretch(img);
                    var png = Path.Combine(outDir, $"virr_ch{c + 1}.png"); PngWriter.Save(png, img, Px, n, 1); images.Add(png); chans["ch" + (c + 1)] = img;
                    // map (channels 1 and 4) when a TLE and the time of the middle of the pass are known: the VIRR line header time is not decoded, lines are 1/6 s apart
                    if (midUtc != null && (c == 0 || c == 3))
                    {
                        try
                        {
                            var t = tle?.Invoke(); if (t == null) continue; var times = new List<AvhrrLine>(n); for (var r = 0; r < n; r++) times.Add(new AvhrrLine { Utc = midUtc.Value.AddSeconds((r - n / 2.0) / 6.0) });
                            var m = AvhrrGeo.ProjectWithCoast(times, img, t.Value.L1, t.Value.L2, Path.Combine(outDir, $"mappa_virr_ch{c + 1}.png"), dtSeconds, flip);
                            if (m != null) { images.Add(m.Png); log?.Invoke($"Mappa VIRR ch{c + 1}: lat {m.LatMin:0.0}..{m.LatMax:0.0}, lon {m.LonMin:0.0}..{m.LonMax:0.0}"); }
                        }
                        catch (Exception ex) { log?.Invoke("Mappa VIRR non riuscita: " + ex.Message); }
                    }
                }
            if (n > 8) images.AddRange(SatDumpComposites.Save(SatDumpComposites.Virr, chans, Px, n, outDir, "virr"));
            log?.Invoke($"FY-3 VIRR: {nv} VCDU ({vc5} sul canale virtuale 5), {starts.Count} sincronismi, {n} righe, {images.Count} immagini");
            return new Result(nv, n, images);
        }

        /// <summary>
        /// Decodes a cu8 recording of the FengYun-3 AHRPT downlink (QPSK about 2.8 Msymbol/s, convolutional code punctured to rate 3/4, CCSDS randomiser, Reed-Solomon (255,223) depth 4):
        /// the same front end as <see cref="AhrptNative"/> followed by the 3/4 decoder, then <see cref="Assemble"/>. Verified only on a transmitter of our own that re-encodes real frames
        /// (no real FY-3 recording of the radio signal was available); the puncturing pattern, the branch order and the second-branch inversion are tried in all variants at lock.
        /// </summary>
        public static Result DecodeCu8(string path, double fs, string outDir, double baud = 2_800_000, double segSec = 3, Action<string>? progress = null, Action<string>? log = null, DateTime? midUtc = null, Func<(string L1, string L2)?>? tle = null)
        {
            Directory.CreateDirectory(outDir); using var f = File.OpenRead(path); var seg = (int)(segSec * fs); var raw = new byte[seg * 2];
            CcsdsConcatDecoder? dec = null; int[]? cases = null; var vcdus = new List<byte[]>(); var seen = new HashSet<(int, int)>();
            while (true)
            {
                var n = f.Read(raw, 0, raw.Length) / 2; if (n < fs * 0.2) break;
                var i = new float[n]; var q = new float[n]; for (var k = 0; k < n; k++) { i[k] = (raw[2 * k] - 127.5f) / 127.5f; q[k] = (raw[2 * k + 1] - 127.5f) / 127.5f; }
                var soft = AhrptNative.Demodulate(i, q, fs, baud); const int Chunk = 1_000_000, Overlap = 60_000;
                if (dec == null)
                {
                    foreach (var dual in new[] { true, false })
                    {
                        var d = new CcsdsConcatDecoder { Depth = 4, DualBasis = dual, Rate34 = true }; var r = d.Decode(soft.Take(Math.Min(soft.Length, 160_000)).ToList());
                        if (r.Count > 0) { dec = d; cases = new[] { r[0].Case }; log?.Invoke($"FY-3: codice trovato (base {(dual ? "duale" : "convenzionale")}, caso {r[0].Case})"); break; }
                    }
                    if (dec == null) { progress?.Invoke("FY-3: nessun frame"); continue; }
                }
                dec.Cases = cases;
                for (var st = 0; st < soft.Length; st += Chunk - Overlap)
                {
                    var len = Math.Min(Chunk, soft.Length - st); if (len < 60_000) break;
                    foreach (var fr in dec.Decode(soft.Skip(st).Take(len).ToList())) { var vc = fr.Data[1] & 0x3F; var cnt = (fr.Data[2] << 16) | (fr.Data[3] << 8) | fr.Data[4]; if (seen.Add((vc, cnt))) vcdus.Add(fr.Data); }
                }
                progress?.Invoke($"FY-3 {100.0 * f.Position / Math.Max(1, f.Length):0}%, {vcdus.Count} VCDU");
            }
            vcdus.Sort((a, b) => (((a[2] << 16) | (a[3] << 8) | a[4]).CompareTo((b[2] << 16) | (b[3] << 8) | b[4])));
            return Assemble(vcdus, outDir, log, midUtc, tle);
        }

        private static void Stretch(byte[] img)
        {
            var hist = new int[256]; foreach (var b in img) hist[b]++; long acc = 0; int lo = 0, hi = 255; var n = img.Length;
            for (var i = 0; i < 256; i++) { acc += hist[i]; if (acc >= n * 0.01) { lo = i; break; } }
            acc = 0; for (var i = 255; i >= 0; i--) { acc += hist[i]; if (acc >= n * 0.01) { hi = i; break; } }
            if (hi - lo < 8) return; var k = 255.0 / (hi - lo);
            for (var i = 0; i < n; i++) img[i] = (byte)Math.Clamp((int)Math.Round((img[i] - lo) * k), 0, 255);
        }
    }
}
