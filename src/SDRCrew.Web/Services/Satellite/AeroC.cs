using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Inmarsat Aero C channel (8.4 kbit/s OQPSK, 4200 symbols/s per branch, frames of 0.5 s): a 52-symbol unique word on each branch, 4096 coded bits in
    /// sixteen 4 x 64 block interleavers, rate 1/2 K = 7 code punctured to 3/4, 15-bit scrambler. 2714 bits: 25 voice frames of 96 bits, each followed by
    /// 12 bits of the sub-band channel (except the last) that carries 12-byte signal units. Protocol facts as in the open decoder JAERO (MIT).
    /// Verified on JAERO's public sample
    /// (87 s): 135 frames, 395 signal units with a valid CRC. The voice frames are only extracted: the Inmarsat vocoder that turns them into sound is not implemented.
    /// </summary>
    public static class AeroC
    {
        private const ulong Uw1 = 216866263330005, Uw2 = 3012071630031408;
        public const int SymbolRate = 4200;
        private const int UwBits = 52, CodedPerBranch = 2048;

        public sealed record Frame(int Position, IReadOnlyList<byte[]> Units, IReadOnlyList<byte[]> Voice);

        /// <summary>Errors against the better of the two unique words, and the polarity of the branch.</summary>
        private static (int Errors, int Sign) Match(IReadOnlyList<float> x, int p)
        {
            var best = (Errors: UwBits, Sign: 1);
            foreach (var w in new[] { Uw1, Uw2 })
            {
                var e = 0;
                for (var k = 0; k < UwBits; k++) if ((x[p + k] > 0) != (((w >> (UwBits - 1 - k)) & 1) != 0)) e++;
                if (e < best.Errors) best = (e, 1);
                if (UwBits - e < best.Errors) best = (UwBits - e, -1);
            }
            return best;
        }

        private static int Crc16(byte[] d)
        {
            var c = 0xFFFF;
            for (var i = 0; i < 10; i++) { c ^= d[i]; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0x8408 : c >> 1; }
            return c ^ 0xFFFF;
        }

        private static byte[] Bytes(byte[] bits, IEnumerable<int> at)
        {
            var i = at.ToArray(); var o = new byte[i.Length / 8];
            for (var k = 0; k < o.Length * 8; k++) o[k / 8] |= (byte)(bits[i[k]] << (k % 8));
            return o;
        }

        /// <summary>Frames of a demodulated signal given as its two branches (soft values). Only frames with at least one signal unit passing its CRC, or with both unique words nearly clean, are returned.</summary>
        public static List<Frame> Decode(IReadOnlyList<float> x0, IReadOnlyList<float> x1, int maxErrors = 8)
        {
            var frames = new List<Frame>();
            for (var p = 0; p + UwBits + CodedPerBranch + 2 <= Math.Min(x0.Count, x1.Count); p++)
            {
                var a = Match(x0, p); if (a.Errors > maxErrors) continue;
                Frame? best = null;
                // the second branch may be offset by one symbol, and either branch may come first
                for (var d = -1; d <= 1; d++)
                {
                    if (p + d < 0) continue;
                    var b = Match(x1, p + d); if (b.Errors > maxErrors) continue;
                    for (var order = 0; order < 2; order++)
                    {
                        var f = Frame1(x0, x1, p, d, a.Sign, b.Sign, order);
                        var clean = a.Errors + b.Errors <= 6;
                        if ((f.Units.Count > 0 || clean) && (best == null || f.Units.Count > best.Units.Count)) best = f;
                    }
                }
                if (best != null) { frames.Add(best); p += CodedPerBranch; }
            }
            return frames;
        }

        /// <summary>Carrier of an offset QPSK signal from the two lines of its square, at twice the carrier minus and plus 4200 Hz; only within a quarter of the sample rate.</summary>
        public static double EstimateCarrier(ReadOnlySpan<float> iq, int sampleRate)
        {
            const int N = 1 << 16; var power = new double[N]; var re = new double[N]; var im = new double[N];
            for (var at = 0; at + N <= iq.Length / 2; at += N)
            {
                for (var i = 0; i < N; i++)
                {
                    double a = iq[2 * (at + i)], b = iq[2 * (at + i) + 1], w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / N);
                    re[i] = (a * a - b * b) * w; im[i] = 2 * a * b * w;
                }
                SatIqPostDecoder.Fft(re, im);
                for (var i = 0; i < N; i++) power[i] += re[i] * re[i] + im[i] * im[i];
            }
            var binHz = sampleRate / (double)N; double best = 0, carrier = 0;
            double At(double hz) => power[(((int)Math.Round(hz / binHz) % N) + N) % N];
            for (var fc = -sampleRate / 4.0; fc < sampleRate / 4.0; fc += binHz / 2)
            {
                var both = Math.Min(At(2 * fc - SymbolRate), At(2 * fc + SymbolRate));
                if (both > best) { best = both; carrier = fc; }
            }
            return carrier;
        }

        /// <summary>
        /// Frames of an I/Q recording (interleaved floats), in 10 s pieces with a carrier estimate each and several carrier-loop bandwidths; the frames of all
        /// of them are merged by time. Frame positions are in symbols from the start of the recording.
        /// </summary>
        public static List<Frame> DecodeIq(ReadOnlySpan<float> iq, int sampleRate)
        {
            var best = new SortedDictionary<long, Frame>();
            var piece = 10 * sampleRate;
            for (var start = 0; start < iq.Length / 2; start += piece - sampleRate)
            {
                var part = iq.Slice(2 * start, 2 * Math.Min(piece, iq.Length / 2 - start));
                if (part.Length / 2 < 2 * sampleRate) break;
                var carrier = EstimateCarrier(part, sampleRate);
                foreach (var bandwidth in new[] { 0.005, 0.015, 0.03 })
                {
                    var demod = new LrptDemod(sampleRate, SymbolRate, 1.0, bandwidth) { TrackResidualLine = false };
                    demod.SetCoarseOffset(carrier);
                    var soft = new List<float>(); demod.Push(part, soft);
                    var x0 = new float[soft.Count / 2]; var x1 = new float[soft.Count / 2];
                    for (var i = 0; i < x0.Length; i++) { x0[i] = soft[2 * i]; x1[i] = soft[2 * i + 1]; }
                    foreach (var f in Decode(x0, x1))
                    {
                        var at = (long)Math.Round(start * (double)SymbolRate / sampleRate) + f.Position;
                        var slot = (long)Math.Round(at / 2100.0);                  // one frame every 2100 symbols
                        if (!best.TryGetValue(slot, out var old) || f.Units.Count > old.Units.Count) best[slot] = f with { Position = (int)at };
                    }
                }
            }
            return best.Values.ToList();
        }

        /// <summary>The signal units worth reading (all but the fill-in ones), repeats in a row written once.</summary>
        public static List<string> Report(IReadOnlyList<Frame> frames)
        {
            var lines = new List<string>(); string last = ""; var times = 0; double from = 0;
            void Flush()
            {
                if (times == 0) return;
                var u = Convert.FromHexString(last);
                var what = u[0] switch { 0x30 => "avanzamento chiamata", 0x60 => "conferma telefonia", _ => $"unita 0x{u[0]:X2}" };
                lines.Add($"{from,7:0.0} s  AES {Convert.ToHexString(u, 1, 3)} GES {u[4]:X2}  {what}  [{last[..20]}]{(times > 1 ? $" x{times}" : "")}");
            }
            foreach (var f in frames)
                foreach (var u in f.Units)
                {
                    if (u[0] == 0x01) continue;
                    var hex = Convert.ToHexString(u);
                    if (hex == last) { times++; continue; }
                    Flush(); last = hex; times = 1; from = f.Position / (double)SymbolRate;
                }
            Flush();
            return lines;
        }

        /// <summary>
        /// Decodes a cu8 recording in 120 s pieces; writes aero.txt (signal units) and aero_voice.ambe (the 12-byte voice frames one after the other, still coded).
        /// </summary>
        public static (int Frames, int Units) DecodeCu8(string path, int sampleRate, string outDir, Action<string>? progress = null)
        {
            using var file = File.OpenRead(path); var raw = new byte[120 * sampleRate * 2]; var frames = new List<Frame>(); long done = 0;
            while (true)
            {
                var n = file.ReadAtLeast(raw, raw.Length, throwOnEndOfStream: false) / 2; if (n < sampleRate * 2) break;
                var iq = new float[2 * n]; for (var k = 0; k < 2 * n; k++) iq[k] = (raw[k] - 127.5f) / 127.5f;
                var offset = (int)(done * SymbolRate / sampleRate);
                frames.AddRange(DecodeIq(iq, sampleRate).Select(f => f with { Position = f.Position + offset }));
                done += n;
                progress?.Invoke($"Aero 8,4k {100.0 * file.Position / Math.Max(1, file.Length):0}%, {frames.Count} trame");
            }
            var units = frames.Sum(f => f.Units.Count);
            if (units > 0)
            {
                Directory.CreateDirectory(outDir);
                var lines = new List<string> { $"Inmarsat Aero 8,4k (canale C): {frames.Count} trame, {units} unita di segnale con CRC valido", "" };
                lines.AddRange(Report(frames));
                File.WriteAllLines(Path.Combine(outDir, "aero.txt"), lines);
                File.WriteAllBytes(Path.Combine(outDir, "aero_voice.ambe"), frames.SelectMany(f => f.Voice).SelectMany(v => v).ToArray());
            }
            return (frames.Count, units);
        }

        private static Frame Frame1(IReadOnlyList<float> x0, IReadOnlyList<float> x1, int p, int d, int s0, int s1, int order)
        {
            var coded = new float[2 * CodedPerBranch];
            for (var k = 0; k < CodedPerBranch; k++)
            {
                var a = Math.Clamp(x0[p + UwBits + k] * s0, -1f, 1f); var b = Math.Clamp(x1[p + d + UwBits + k] * s1, -1f, 1f);
                coded[2 * k] = order == 0 ? a : b; coded[2 * k + 1] = order == 0 ? b : a;
            }
            var soft = new float[5460]; var n = 0; var k4 = 0; var run = 0;
            for (var block = 0; block < 16; block++)
                for (var j = 0; j < 4; j++)
                    for (var i = 0; i < 64; i++, k4++)
                    {
                        if (k4 == 4095) continue;                               // the last bit of the frame is not used
                        soft[n++] = coded[block * 256 + (27 * i % 64) * 4 + j];
                        if (++run == 3) { soft[n++] = 0; run = 0; }             // punctured symbol: erased
                    }
            for (var i = 1; i < soft.Length; i += 2) soft[i] = -soft[i];        // the shared decoder inverts its second branch, this code does not
            var bits = Ccsds.Conv.Decode(soft);
            var st = new[] { 1, 1, 0, 1, 0, 0, 1, 0, 1, 0, 1, 1, 0, 0, 1 };
            for (var i = 0; i < bits.Length; i++) { var fb = st[0] ^ st[14]; bits[i] ^= (byte)fb; for (var k = 14; k > 0; k--) st[k] = st[k - 1]; st[0] = fb; }

            var sub = Bytes(bits, Enumerable.Range(0, 24).SelectMany(y => Enumerable.Range(y * 109 + 97, 12)));
            var units = new List<byte[]>();
            for (var s = 0; s + 12 <= sub.Length; s += 12)
            {
                var u = sub.AsSpan(s, 12).ToArray();
                if (Crc16(u) == (u[10] | (u[11] << 8))) units.Add(u);
            }
            var voice = Enumerable.Range(0, 25).Select(y => Bytes(bits, Enumerable.Range(y * 109 + 1, 96))).ToList();
            return new Frame(p, units, voice);
        }
    }
}
