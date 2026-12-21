using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Meteor-M HRPT (1700 MHz, 665.4 kbit/s): the same radio layer as NOAA HRPT (residual carrier, Manchester) with a different frame: CCSDS marker 0x1ACFFC1D,
    /// 1024-byte frames back to back, three instruments interleaved on a 256-byte pitch. The MSU-MR bytes (948 per frame) are concatenated and re-framed by the 64-bit
    /// sync 0x0218A7A392DD9ABF into lines of 11850 bytes: time (Moscow), satellite id, calibration words and 393 groups of 30 bytes = 6 channels x 4 pixels of 10 bits.
    /// Written from public descriptions; checked on a real recording (marker lattice, plausible clock, picture).
    /// </summary>
    public static class MeteorHrpt
    {
        public const int FrameBytes = 1024, LineBytes = 11850, Pixels = 1572;
        private const uint Marker = 0x1ACFFC1D;
        private const ulong LineSync = 0x0218A7A392DD9ABF;

        public sealed record Line(int Hour, int Minute, int Second, double Fraction, int Satellite, ushort[][] Channels, int Frame = 0, byte[]? Head = null);
        public sealed record Result(int Frames, IReadOnlyList<Line> Lines, IReadOnlyList<string> Images, double CarrierHz, double SymbolRate);

        /// <summary>Bit stream (one value per bit) to 1024-byte frames: finds the marker lattice for either polarity.</summary>
        public static List<byte[]> Frames(IReadOnlyList<byte> bits, out int bestVotes)
        {
            var bestV = 0; var bestOff = 0; var bestInv = false; bestVotes = 0;
            var counts = new Dictionary<(int, bool), int>();
            uint sr = 0;
            for (var i = 0; i < bits.Count; i++)
            {
                sr = sr << 1 | bits[i];
                if (i < 31) continue;
                var d = System.Numerics.BitOperations.PopCount(sr ^ Marker); var di = 32 - d;
                if (d <= 2 || di <= 2) { var key = ((i - 31) % (FrameBytes * 8), di < d); counts[key] = counts.GetValueOrDefault(key) + 1; }
            }
            foreach (var kv in counts) if (kv.Value > bestV) { bestV = kv.Value; bestOff = kv.Key.Item1; bestInv = kv.Key.Item2; }
            bestVotes = bestV;
            var frames = new List<byte[]>(); if (bestV < 3) return frames;
            for (var p = bestOff; p + FrameBytes * 8 <= bits.Count; p += FrameBytes * 8)
            {
                var f = new byte[FrameBytes];
                for (var k = 0; k < FrameBytes * 8; k++) f[k >> 3] |= (byte)((bits[p + k] ^ (bestInv ? 1 : 0)) << (7 - (k & 7)));
                frames.Add(f);
            }
            return frames;
        }

        /// <summary>The MSU-MR bytes of one frame: 238 + 238 + 238 + 234 bytes at 256-byte pitch (0-based offsets 22, 278, 534, 790).</summary>
        private static void AppendMsu(byte[] f, List<byte> dst)
        {
            for (var k = 0; k < 4; k++) { var start = 22 + 256 * k; var len = k < 3 ? 238 : 234; for (var i = 0; i < len; i++) dst.Add(f[start + i]); }
        }

        public static List<Line> Lines(IEnumerable<byte[]> frames)
        {
            var msu = new List<byte>(); foreach (var f in frames) AppendMsu(f, msu);
            var res = new List<Line>(); var b = msu.ToArray();
            for (var i = 0; i + LineBytes <= b.Length; i++)
            {
                ulong v = 0; for (var k = 0; k < 8; k++) v = v << 8 | b[i + k];
                if (System.Numerics.BitOperations.PopCount(v ^ LineSync) > 6) continue;
                var h = i + 8;
                var ch = new ushort[6][]; for (var c = 0; c < 6; c++) ch[c] = new ushort[Pixels];
                for (var g = 0; g < 393; g++)
                    for (var c = 0; c < 6; c++)
                    {
                        var o = i + 50 + g * 30 + c * 5; ulong w = 0; for (var k = 0; k < 5; k++) w = w << 8 | b[o + k];
                        for (var q = 0; q < 4; q++) ch[c][g * 4 + q] = (ushort)(w >> (30 - 10 * q) & 0x3FF);
                    }
                res.Add(new Line(b[h], b[h + 1], b[h + 2], b[h + 3] / 255.0, b[h + 4] >> 4, ch, i / 948, b.AsSpan(i, 50).ToArray()));
                i += LineBytes - 1;
            }
            return res;
        }

        public static List<string> SaveImages(List<Line> lines, string outFolder, string prefix)
        {
            var files = new List<string>();
            if (lines.Count > 1)
            {
                Directory.CreateDirectory(outFolder);
                for (var c = 0; c < 6; c++)
                {
                    var px = new byte[lines.Count * Pixels]; var all = lines.SelectMany(l => l.Channels[c]).OrderBy(v => v).ToArray();
                    double lo = all[(int)(all.Length * 0.01)], hi = all[(int)(all.Length * 0.99)];
                    for (var r = 0; r < lines.Count; r++) for (var x = 0; x < Pixels; x++) px[r * Pixels + x] = (byte)Math.Clamp((lines[r].Channels[c][x] - lo) / Math.Max(1, hi - lo) * 255, 0, 255);
                    var path = Path.Combine(outFolder, $"{prefix}_msumr_ch{c + 1}.png"); PngWriter.Save(path, px, Pixels, lines.Count, 1); files.Add(path);
                    if (c < 3)
                        GeoRef.MsuMrLight(c + 1, Pixels, lines.Count, lo, Math.Max(1, hi - lo), System.Text.RegularExpressions.Regex.IsMatch(prefix, "M2[-_ ]?3"))
                            .Save(outFolder, $"{prefix}_msumr_ch{c + 1}");
                }
                var byName = new Dictionary<string, byte[]>();          // channels that are transmitted, stretched, for the colour composites
                for (var c = 0; c < 6; c++) if (lines.Count(l => l.Channels[c].Any(v => v > 0)) >= lines.Count / 2) byName[$"ch{c + 1}"] = SwathGeo.Stretch(lines.Select(l => l.Channels[c]).ToList());
                foreach (var preset in ColorComposites.MsuMr.Where(p => p.Id is "221" or "321" or "124" or "125"))
                {
                    var colour = ColorComposites.Build(preset, byName, Pixels, lines.Count); if (colour == null) continue;
                    var path = Path.Combine(outFolder, $"{prefix}_msumr_rgb_{preset.Id}.png"); PngWriter.Save(path, colour, Pixels, lines.Count, 3); files.Add(path);
                }
                foreach (var (kind, picture) in MeteorMsuCalibration.Pictures(lines))
                {
                    var path = Path.Combine(outFolder, $"{prefix}_msumr_{kind}.png"); PngWriter.Save(path, picture, Pixels, lines.Count, 1); files.Add(path);
                }
            }
            return files;
        }

        /// <summary>Decodes a cu8 recording of any length in 6 s pieces (each piece searched on its own, lines joined in time order).</summary>
        /// <summary>The 1024-byte frames of a file of frames (those that start with the marker).</summary>
        public static IEnumerable<byte[]> ReadCadu(string path)
        {
            using var f = File.OpenRead(path);
            var frame = new byte[FrameBytes];
            while (f.ReadAtLeast(frame, frame.Length, throwOnEndOfStream: false) == frame.Length)
                if (frame[0] == 0x1A && frame[1] == 0xCF && frame[2] == 0xFC && frame[3] == 0x1D) yield return (byte[])frame.Clone();
        }

        /// <summary>A file of HRPT frames: MSU-MR pictures and the MTVZA microwave channels.</summary>
        public static IReadOnlyList<string> DecodeCaduFile(string path, string outFolder, Action<string>? log = null, Func<int, (string L1, string L2)?>? tleByNorad = null)
        {
            var frames = ReadCadu(path).ToList();
            var lines = Lines(frames);
            var images = new List<string>(SaveImages(lines, outFolder, "meteor"));
            var scans = MeteorMtvza.Scans(frames);
            images.AddRange(MeteorMtvza.Save(scans, outFolder, log));
            if (tleByNorad != null)
                try { images.AddRange(MeteorMsuMap.MapsForFile(path, lines, outFolder, tleByNorad, log)); } catch (Exception e) { log?.Invoke("MSU-MR: mappa non riuscita: " + e.Message); }
            if (tleByNorad != null)
                try { images.AddRange(MeteorMtvza.MapsForFile(path, MeteorMtvza.ScansWithFrames(frames), lines, outFolder, tleByNorad, log)); } catch (Exception e) { log?.Invoke("MTVZA: mappa non riuscita: " + e.Message); }
            return images;
        }

        public static Result DecodeCu8(string path, double fs, string outFolder, Action<string>? progress = null, Action<string>? log = null, Func<int, (string L1, string L2)?>? tleByNorad = null)
        {
            using var f = File.OpenRead(path); var seg = (int)(6 * fs); var raw = new byte[seg * 2]; var all = new List<Line>(); var frames = 0; var kept = new List<byte[]>(); double carrier = 0, rate = 0;
            while (true)
            {
                var got = f.Read(raw, 0, raw.Length); var n = got / 2; if (n < fs / 2) break;
                var i = new float[n]; var q = new float[n];
                for (var k = 0; k < n; k++) { i[k] = (raw[2 * k] - 127.5f) / 127.5f; q[k] = (raw[2 * k + 1] - 127.5f) / 127.5f; }
                var r = Decode(i, q, fs, null, "meteor", null, kept); frames += r.Frames; all.AddRange(r.Lines); if (r.Lines.Count > 0) { carrier = r.CarrierHz; rate = r.SymbolRate; }
                progress?.Invoke($"Meteor HRPT {100.0 * f.Position / Math.Max(1, f.Length):0}%, {all.Count} righe");
            }
            all = all.OrderBy(l => l.Hour * 3600 + l.Minute * 60 + l.Second + l.Fraction).ToList();
            log?.Invoke($"Meteor HRPT: {frames} frame, {all.Count} righe MSU-MR");
            var images = new List<string>(SaveImages(all, outFolder, "meteor"));
            images.AddRange(MeteorMtvza.Save(MeteorMtvza.Scans(kept), outFolder, log));
            if (tleByNorad != null)
                try { images.AddRange(MeteorMsuMap.MapsForFile(path, all, outFolder, tleByNorad, log)); } catch (Exception e) { log?.Invoke("MSU-MR: mappa non riuscita: " + e.Message); }
            return new Result(frames, all, images, carrier, rate);
        }

        public static Result Decode(float[] ire, float[] qim, double fs, string? outFolder, string prefix = "meteor", Action<string>? log = null, List<byte[]>? keepFrames = null)
        {
            float[]? sym = null;
            HrptNative.Frames(ire, qim, fs, log, out var carrier, out var rate, null, s => sym = s);
            if (sym == null) return new Result(0, new List<Line>(), new List<string>(), carrier, rate);
            List<byte[]> best = new(); var bestVotes = 0;
            foreach (var ph in new[] { 0, 1 })
            {
                var bits = new List<byte>((sym.Length - ph) / 2);
                for (var k = ph; k + 1 < sym.Length; k += 2) bits.Add((byte)(sym[k] - sym[k + 1] > 0 ? 1 : 0));
                var f = Frames(bits, out var votes); log?.Invoke($"fase {ph}: {votes} marcatori sul reticolo, {f.Count} frame");
                if (votes > bestVotes) { bestVotes = votes; best = f; }
            }
            keepFrames?.AddRange(best);
            var lines = Lines(best); var files = outFolder != null ? SaveImages(lines, outFolder, prefix) : new List<string>();
            return new Result(best.Count, lines, files, carrier, rate);
        }
    }
}
