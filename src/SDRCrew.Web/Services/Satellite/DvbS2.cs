using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// DVB-S2 (ETSI EN 302 307-1) normal-frame QPSK receiver written from the public standard: physical-layer header and its (64,7) code, the PL scrambler,
    /// QPSK demapping, the LDPC code (parity-address tables of Annex B, layered normalized min-sum decoding), the baseband scrambler and the BBHEADER with its CRC-8.
    /// The outer BCH code is not decoded (an LDPC word that satisfies every parity check is taken as correct).
    /// </summary>
    public static class DvbS2
    {
        public const int N = 64800, SlotSymbols = 90;
        public static readonly string[] QpskRates = { "1/4", "1/3", "2/5", "1/2", "3/5", "2/3", "3/4", "4/5", "5/6", "8/9", "9/10" };
        /// <summary>Kbch (BBFRAME bits) for QPSK modcod 1..11.</summary>
        public static readonly int[] Kbch = { 0, 16008, 21408, 25728, 32208, 38688, 43040, 48408, 51648, 53840, 57472, 58192 };
        /// <summary>Kldpc of the short frames (N = 16200) for QPSK modcod 1..10; Kbch = Kldpc - 168.</summary>
        public static readonly int[] ShortKldpc = { 0, 3240, 5400, 6480, 7200, 9720, 10800, 11880, 12600, 13320, 14400 };
        public const int NShort = 16200;

        // ---- physical layer header
        public const uint Sof = 0x18D2E82; public const ulong PlscScramble = 0x719D83C953422DFAUL;

        /// <summary>The 64 coded bits of the PLS for a modcod (1..31), frame type (false normal) and pilots flag, MSB first.</summary>
        public static ulong Plsc(int modcod, bool shortFrame, bool pilots)
        {
            uint[] g = { 0x55555555, 0x33333333, 0x0F0F0F0F, 0x00FF00FF, 0x0000FFFF, 0xFFFFFFFF };
            var b = new[] { modcod >> 4 & 1, modcod >> 3 & 1, modcod >> 2 & 1, modcod >> 1 & 1, modcod & 1, shortFrame ? 1 : 0 };
            uint y = 0; for (var k = 0; k < 6; k++) if (b[k] == 1) y ^= g[k];
            var b7 = pilots ? 1u : 0u; ulong w = 0;
            for (var i = 0; i < 32; i++) { var yi = y >> (31 - i) & 1; w = w << 2 | yi << 1 | (yi ^ b7); }
            return w ^ PlscScramble;
        }

        /// <summary>The 90 header symbols (SOF + PLSC) in pi/2 BPSK.</summary>
        public static Complex[] HeaderSymbols(ulong plsc)
        {
            var bits = new int[90]; for (var i = 0; i < 26; i++) bits[i] = (int)(Sof >> (25 - i) & 1); for (var i = 0; i < 64; i++) bits[26 + i] = (int)(plsc >> (63 - i) & 1);
            var h = new Complex[90]; var a = 1 / Math.Sqrt(2);
            for (var i = 0; i < 90; i++) { var s = bits[i] == 0 ? 1 : -1; h[i] = (i & 1) == 0 ? new Complex(s * a, s * a) : new Complex(-s * a, s * a); }
            return h;
        }

        // ---- PL scrambler
        private static byte[]? _scr;
        /// <summary>R(i) in 0..3 for i = 0..66419 (scrambling code n = 0).</summary>
        public static byte[] ScrambleSequence()
        {
            if (_scr != null) return _scr;
            const int P = 262143; var x = new byte[P + 18]; var y = new byte[P + 18]; x[0] = 1; for (var i = 0; i < 18; i++) y[i] = 1;
            for (var i = 0; i < P; i++) { x[i + 18] = (byte)(x[i + 7] ^ x[i]); y[i + 18] = (byte)(y[i + 10] ^ y[i + 7] ^ y[i + 5] ^ y[i]); }
            var z = new byte[P]; for (var i = 0; i < P; i++) z[i] = (byte)(x[i] ^ y[i]);
            var r = new byte[66420]; for (var i = 0; i < r.Length; i++) r[i] = (byte)(2 * z[(i + 131072) % P] + z[i]);
            return _scr = r;
        }

        // ---- baseband scrambler / CRC-8
        public static byte[] BbSequence(int bits)
        {
            var o = new byte[bits]; var r = new int[16]; var init = "100101010000000"; for (var i = 0; i < 15; i++) r[i + 1] = init[i] - '0';
            for (var i = 0; i < bits; i++) { var v = r[14] ^ r[15]; o[i] = (byte)v; for (var k = 15; k > 1; k--) r[k] = r[k - 1]; r[1] = v; }
            return o;
        }
        public static byte Crc8(ReadOnlySpan<byte> d) { byte c = 0; foreach (var b in d) { c ^= b; for (var k = 0; k < 8; k++) c = (byte)((c & 0x80) != 0 ? c << 1 ^ 0xD5 : c << 1); } return c; }

        // ---- LDPC
        public sealed class Ldpc
        {
            public readonly int K, M, Q, Nf; private readonly int[][] _rows;
            private readonly int[] _chkStart, _edgeVar;
            public Ldpc(string rate, bool shortFrame = false)
            {
                var t = (shortFrame ? DvbS2LdpcShortTables.All : DvbS2LdpcTables.All).First(x => x.Rate == rate); Nf = shortFrame ? NShort : N; K = t.K; Q = t.Q; M = Nf - K; _rows = t.Rows;
                var lists = new List<int>[M]; for (var c = 0; c < M; c++) lists[c] = new List<int>();
                for (var g = 0; g < _rows.Length; g++) foreach (var x in _rows[g]) for (var j = 0; j < 360; j++) lists[(x + j * Q) % M].Add(g * 360 + j);
                for (var c = 0; c < M; c++) { lists[c].Add(K + c); if (c > 0) lists[c].Add(K + c - 1); }
                _chkStart = new int[M + 1]; for (var c = 0; c < M; c++) _chkStart[c + 1] = _chkStart[c] + lists[c].Count;
                _edgeVar = new int[_chkStart[M]]; for (var c = 0; c < M; c++) lists[c].CopyTo(_edgeVar, _chkStart[c]);
            }

            /// <summary>Systematic encoder (for tests): K info bits to 64800 codeword bits.</summary>
            public byte[] Encode(byte[] info)
            {
                var cw = new byte[Nf]; Array.Copy(info, cw, K);
                for (var m = 0; m < K; m++) if (info[m] == 1) { var g = m / 360; var j = m % 360; foreach (var x in _rows[g]) cw[K + (x + j * Q) % M] ^= 1; }
                for (var i = 1; i < M; i++) cw[K + i] ^= cw[K + i - 1];
                return cw;
            }

            /// <summary>Layered normalized min-sum on LLRs (positive = bit 0). Returns the hard decisions and whether every parity check holds.</summary>
            public bool Decode(float[] llr, int maxIter, out byte[] bits, out int iterations)
            {
                var L = (float[])llr.Clone(); var c2v = new float[_edgeVar.Length]; iterations = 0;
                for (var it = 1; it <= maxIter; it++)
                {
                    iterations = it;
                    for (var c = 0; c < M; c++)
                    {
                        int s = _chkStart[c], e = _chkStart[c + 1]; float m1 = float.MaxValue, m2 = float.MaxValue; var sign = 1; var im = s;
                        for (var k = s; k < e; k++)
                        {
                            var t = L[_edgeVar[k]] - c2v[k]; c2v[k] = t;          // temporarily the variable-to-check message
                            var a = Math.Abs(t); if (t < 0) sign = -sign;
                            if (a < m1) { m2 = m1; m1 = a; im = k; } else if (a < m2) m2 = a;
                        }
                        for (var k = s; k < e; k++)
                        {
                            var t = c2v[k]; var mag = 0.8f * (k == im ? m2 : m1); var sg = (t < 0 ? -sign : sign);
                            var nv = sg * mag; c2v[k] = nv; L[_edgeVar[k]] = t + nv;
                        }
                    }
                    var ok = true;
                    for (var c = 0; c < M && ok; c++) { var p = 0; for (var k = _chkStart[c]; k < _chkStart[c + 1]; k++) if (L[_edgeVar[k]] < 0) p ^= 1; if (p != 0) ok = false; }
                    if (ok) { bits = new byte[Nf]; for (var i = 0; i < Nf; i++) bits[i] = (byte)(L[i] < 0 ? 1 : 0); return true; }
                }
                bits = new byte[Nf]; for (var i = 0; i < Nf; i++) bits[i] = (byte)(L[i] < 0 ? 1 : 0); return false;
            }
        }

        /// <summary>One decoded baseband frame: header fields and the data field bytes.</summary>
        public sealed record BbFrame(int Modcod, string Rate, int Matype1, int Upl, int Dfl, int SyncD, byte[] Data, bool HeaderOk);

        private static readonly int[] NormalKldpc = { 0, 16200, 21600, 25920, 32400, 38880, 43200, 48600, 51840, 54000, 57600, 58320 };

        /// <summary>Runs the outer BCH decoder on the first Kldpc bits (message + parity) of a copy; true when it found and fixed errors.</summary>
        private static bool TryBch(byte[] bits, int ri, bool shortFrame, int kbch, out byte[] fixedBits)
        {
            fixedBits = bits; var kl = shortFrame ? ShortKldpc[ri] : NormalKldpc[ri]; if (bits.Length < kl || kl - kbch <= 0) return false;
            var t = DvbS2Bch.TFor(shortFrame, kl, kbch); if (t is < 8 or > 12) return false;
            var copy = new byte[kl]; Array.Copy(bits, copy, kl);
            var n = DvbS2Bch.For(shortFrame, t).Correct(copy, kl); if (n <= 0) return false;
            fixedBits = copy; return true;
        }

        /// <summary>Takes the LDPC output bits (first Kbch used), undoes the baseband scrambler, checks the BBHEADER CRC-8.</summary>
        public static BbFrame? ParseBb(byte[] ldpcBits, int modcod, bool shortFrame = false)
        {
            var ri = modcod <= 11 ? modcod : (DvbS2Mod.Info(modcod, shortFrame)?.RateIdx ?? 1); var kb = shortFrame ? ShortKldpc[ri] - 168 : Kbch[ri]; var seq = BbSequence(kb); var bytes = new byte[kb / 8];
            for (var i = 0; i < kb; i++) bytes[i / 8] |= (byte)((ldpcBits[i] ^ seq[i]) << (7 - i % 8));
            var ok = Crc8(bytes.AsSpan(0, 9)) == bytes[9];
            if (!ok && TryBch(ldpcBits, ri, shortFrame, kb, out var fixedBits))
            {
                // the LDPC word was a codeword of the inner code but the outer BCH still finds errors: correct them and read the header again
                Array.Clear(bytes); for (var i = 0; i < kb; i++) bytes[i / 8] |= (byte)((fixedBits[i] ^ seq[i]) << (7 - i % 8));
                ok = Crc8(bytes.AsSpan(0, 9)) == bytes[9];
            }
            var upl = bytes[2] << 8 | bytes[3]; var dfl = bytes[4] << 8 | bytes[5]; var syncd = bytes[7] << 8 | bytes[8];
            if (dfl > kb - 80) return new BbFrame(modcod, QpskRates[ri - 1], bytes[0], upl, dfl, syncd, Array.Empty<byte>(), false);
            return new BbFrame(modcod, QpskRates[ri - 1], bytes[0], upl, dfl, syncd, bytes.AsSpan(10, dfl / 8).ToArray(), ok);
        }
    }

    /// <summary>MPEG-TS packets out of a stream of BBFRAME data fields (user packets of 188 bytes whose sync byte is replaced by the CRC-8 of the previous one).</summary>
    public sealed class BbToTs
    {
        private byte[] _pending = Array.Empty<byte>(); public Action<byte[]>? OnPacket; public int Packets;
        public void Push(DvbS2.BbFrame f)
        {
            if (!f.HeaderOk || (f.Matype1 >> 6) != 3 || f.Upl != 188 * 8) return;
            var d = f.Data; var start = f.SyncD == 0xFFFF ? d.Length : Math.Min(d.Length, f.SyncD / 8);
            if (_pending.Length > 0 && start <= d.Length)
            {
                var need = 188 - _pending.Length; if (need > 0 && need == start) { var p = new byte[188]; Array.Copy(_pending, p, _pending.Length); Array.Copy(d, 0, p, _pending.Length, need); Emit(p); }
            }
            var o = start; _pending = Array.Empty<byte>();
            while (o + 188 <= d.Length) { var p = new byte[188]; Array.Copy(d, o, p, 0, 188); Emit(p); o += 188; }
            if (f.SyncD != 0xFFFF && o < d.Length) _pending = d.AsSpan(o).ToArray();
        }
        private void Emit(byte[] p) { p[0] = 0x47; Packets++; OnPacket?.Invoke(p); }
    }

    /// <summary>
    /// Symbol-rate QPSK receiver for DVB-S2 normal frames: matched filter, Gardner timing, frame sync by differential correlation with the known header,
    /// per-frame carrier estimate from the header, a decision-directed phase loop over the payload, LDPC decoding and baseband parsing.
    /// </summary>
    public sealed class DvbS2Receiver
    {
        public sealed record Result(int Frames, int GoodFrames, IReadOnlyList<DvbS2.BbFrame> Bb, int Packets);
        private readonly Dictionary<string, DvbS2.Ldpc> _ldpc = new(); private int _lastMc, _failStreak; private bool _lastPil, _lastShort;
        public Action<string>? Log; public int MaxIter = 50;

        /// <summary>Lengths of the PLFRAME (header + slots + pilot blocks) of every modulation, normal and short, without and with pilots.</summary>
        private static readonly int[] AllLens = new[] { 360, 240, 180, 144, 90, 60, 45, 36 }.SelectMany(sl => new[] { 90 * (1 + sl), 90 * (1 + sl) + (sl - 1) / 16 * 36 }).Distinct().ToArray();
        public static List<byte[]>? DebugTruth; public static double TimingSign = 1, TimingBias = 2; public static double LoopAlpha = 0.005, LoopBeta = 0.00001;
        public static Complex[] Symbols(float[] i, float[] q, double fs, double baud, double rolloff)
        {
            var n = i.Length; var sps = fs / baud; var span = 12; var taps = (int)(span * sps) | 1; var h = new double[taps]; double sum = 0;
            for (var k = 0; k < taps; k++)
            {
                var t = (k - taps / 2) / sps; double v;
                if (Math.Abs(t) < 1e-9) v = 1 + rolloff * (4 / Math.PI - 1);
                else if (Math.Abs(Math.Abs(t) - 1 / (4 * rolloff)) < 1e-6) v = rolloff / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(Math.PI / (4 * rolloff)) + (1 - 2 / Math.PI) * Math.Cos(Math.PI / (4 * rolloff)));
                else v = (Math.Sin(Math.PI * t * (1 - rolloff)) + 4 * rolloff * t * Math.Cos(Math.PI * t * (1 + rolloff))) / (Math.PI * t * (1 - Math.Pow(4 * rolloff * t, 2)));
                h[k] = v; sum += v * v;
            }
            var nrm = 1 / Math.Sqrt(sum); for (var k = 0; k < taps; k++) h[k] *= nrm;
            var fr = new float[n]; var fi = new float[n];
            for (var k = 0; k < n; k++)
            {
                double ar = 0, ai = 0; var j0 = Math.Max(0, k - taps / 2); var j1 = Math.Min(n - 1, k + taps / 2);
                for (var j = j0; j <= j1; j++) { var w = h[j - k + taps / 2]; ar += i[j] * w; ai += q[j] * w; }
                fr[k] = (float)ar; fi[k] = (float)ai;
            }
            // resample to 4 samples per symbol, then feed-forward timing (Oerder-Meyr: phase of the symbol-rate line of |x|^2, per block of 512 symbols, smoothed over three blocks)
            const int L = 4; var m4 = (int)((n - 3) / sps * L); var x4 = new Complex[m4];
            for (var m = 0; m < m4; m++) { var p = m * sps / L; var k = (int)p; var f = p - k; x4[m] = new Complex(fr[k] * (1 - f) + fr[k + 1] * f, fi[k] * (1 - f) + fi[k + 1] * f); }
            const int B = 512; var nb = Math.Max(1, m4 / (B * L)); var xs = new Complex[nb];
            for (var b = 0; b < nb; b++) { Complex acc = 0; for (var m = b * B * L; m < Math.Min(m4, (b + 1) * B * L); m++) { var pw = x4[m].Real * x4[m].Real + x4[m].Imaginary * x4[m].Imaginary; acc += pw * Complex.FromPolarCoordinates(1, -2 * Math.PI * m / L); } xs[b] = acc; }
            var o = new List<Complex>(m4 / L + 2); var prevOff = 0.0;
            for (var b = 0; b < nb; b++)
            {
                var acc = xs[b]; if (b > 0) acc += xs[b - 1]; if (b + 1 < nb) acc += xs[b + 1];
                var off = TimingSign * Math.Atan2(acc.Imaginary, acc.Real) / (2 * Math.PI) * L + TimingBias; if (b == 0) { while (off < 0) off += L; while (off >= L) off -= L; } else { while (off - prevOff > L / 2.0) off -= L; while (off - prevOff < -L / 2.0) off += L; } prevOff = off;
                var k0 = b * B; var k1 = b == nb - 1 ? m4 / L : (b + 1) * B;
                for (var k = k0; k < k1; k++) { var p = k * L + off; var i0 = (int)Math.Floor(p); if (i0 < 0) continue; if (i0 + 1 >= m4) break; var f = p - i0; o.Add(x4[i0] * (1 - f) + x4[i0 + 1] * f); }
            }
            return o.ToArray();
        }

        /// <summary>
        /// 8PSK / 16APSK / 32APSK payload: carrier phase and frequency from the pilot blocks (known symbols, least-squares line through the block phases, a few passes) or, for 8PSK without pilots,
        /// from the eighth power; soft demapping, bit deinterleaver, LDPC.
        /// </summary>
        private bool HigherOrder(Complex[] y, int p0, int payload, double scale, bool[] isPilot, byte[] scr, int mc, bool shortF, bool pil, ref double f1Ref, ref double phiRef, out byte[] bits, out int iters)
        {
            var f1 = f1Ref; var phi = phiRef; bits = Array.Empty<byte>(); iters = 0; var info = DvbS2Mod.Info(mc, shortF)!.Value; var mod = info.Mod; var cons = DvbS2Mod.Constellation(mod, info.Rate);
            Complex Descr(int k, double ph) { var s = y[p0 + 90 + k] * scale * Complex.FromPolarCoordinates(1, -ph); var r = scr[k]; return r switch { 0 => s, 1 => new Complex(s.Imaginary, -s.Real), 2 => -s, _ => new Complex(-s.Imaginary, s.Real) }; }
            var phTrack = new double[payload]; var pilotSym = new Complex(1, 1) / Math.Sqrt(2);
            var blocks = new List<(int Start, int End)>(); for (var k = 0; k < payload;) { if (isPilot[k]) { var st = k; while (k < payload && isPilot[k]) k++; blocks.Add((st, k)); } else k++; }
            if (pil && blocks.Count >= 1)
            {
                var r = new double[blocks.Count]; var c = new double[blocks.Count];
                void Residuals()
                {
                    for (var b = 0; b < blocks.Count; b++)
                    {
                        Complex acc = 0; for (var k = blocks[b].Start; k < blocks[b].End; k++) acc += Descr(k, phi + f1 * (90 + k)) * Complex.Conjugate(pilotSym);
                        r[b] = Math.Atan2(acc.Imaginary, acc.Real); c[b] = (blocks[b].Start + blocks[b].End) / 2.0;
                        if (b > 0) { while (r[b] - r[b - 1] > Math.PI) r[b] -= 2 * Math.PI; while (r[b] - r[b - 1] < -Math.PI) r[b] += 2 * Math.PI; }
                    }
                }
                // frequency inside the pilot blocks first (lag 16, unambiguous up to about 25 kHz per Msymbol/s): the header alone is too coarse to unwrap the phase from block to block
                for (var it2 = 0; it2 < 2; it2++)
                {
                    Complex a2 = 0; foreach (var (bs, be) in blocks) for (var k = bs + 16; k < be; k++) a2 += Descr(k, phi + f1 * (90 + k)) * Complex.Conjugate(Descr(k - 16, phi + f1 * (90 + k - 16)));
                    f1 += Math.Atan2(a2.Imaginary, a2.Real) / 16;
                }
                // the block-to-block phase chain only unwraps if the frequency is within about +-0.002 rad/symbol: try a few candidates around the estimate and keep the one whose fitted line leaves the smallest residual
                var f1Start = f1; var phiStart = phi; double bestRss = double.MaxValue, bestF = f1, bestPhi = phi;
                foreach (var delta in blocks.Count >= 2 ? new[] { 0.0, 0.0012, -0.0012, 0.0024, -0.0024, 0.0036, -0.0036 } : new[] { 0.0 })
                {
                    f1 = f1Start + delta; phi = phiStart; double rss = 0;
                    for (var pass = 0; pass < 4; pass++)
                    {
                        Residuals();
                        if (blocks.Count >= 2)
                        {
                            double mc2 = c.Average(), mr = r.Average(), num = 0, den = 0; for (var b = 0; b < r.Length; b++) { num += (c[b] - mc2) * (r[b] - mr); den += (c[b] - mc2) * (c[b] - mc2); }
                            var sl = den > 0 ? num / den : 0; var a = mr - sl * mc2; f1 += sl; phi += a - 90 * sl;
                        }
                        else phi += r[0];
                    }
                    Residuals(); if (blocks.Count >= 2) { double mc3 = c.Average(), mr3 = r.Average(), num3 = 0, den3 = 0; for (var b = 0; b < r.Length; b++) { num3 += (c[b] - mc3) * (r[b] - mr3); den3 += (c[b] - mc3) * (c[b] - mc3); } var sl3 = den3 > 0 ? num3 / den3 : 0; for (var b = 0; b < r.Length; b++) { var e = r[b] - mr3 - sl3 * (c[b] - mc3); rss += e * e; } }
                    if (rss < bestRss) { bestRss = rss; bestF = f1; bestPhi = phi; }
                    if (rss < 0.02 * blocks.Count) break;
                }
                f1 = bestF; phi = bestPhi;
                Residuals();
                for (var k = 0; k < payload; k++)
                {
                    double res; if (k <= c[0]) res = r[0]; else if (k >= c[^1]) res = r[^1]; else { var b = 0; while (b + 1 < c.Length && c[b + 1] < k) b++; var f = (k - c[b]) / (c[b + 1] - c[b]); res = r[b] * (1 - f) + r[b + 1] * f; }
                    phTrack[k] = phi + f1 * (90 + k) + res;
                }
            }
            else if (mod == DvbMod.Psk8)
            {
                foreach (var lag in new[] { 4, 16, 64, 256 })
                {
                    var u8 = new Complex[payload]; for (var k = 0; k < payload; k++) { var u = Descr(k, phi + f1 * (90 + k)); var u2 = u * u; var u4 = u2 * u2; u8[k] = u4 * u4; }
                    Complex rr = 0; for (var k = lag; k < payload; k++) rr += u8[k] * Complex.Conjugate(u8[k - lag]); f1 += Math.Atan2(rr.Imaginary, rr.Real) / (8 * lag);
                }
                const int Bk = 400; var nbk = Math.Max(1, payload / Bk); var th = new double[nbk];
                for (var b = 0; b < nbk; b++) { Complex pp = 0; for (var k = b * Bk; k < Math.Min(payload, (b + 1) * Bk); k++) { var u = Descr(k, phi + f1 * (90 + k)); var u2 = u * u; var u4 = u2 * u2; pp += u4 * u4; } th[b] = Math.Atan2(pp.Imaginary, pp.Real) / 8; }
                for (var b = 0; b < nbk; b++) { var prev = b == 0 ? 0 : th[b - 1]; while (th[b] - prev > Math.PI / 8) th[b] -= Math.PI / 4; while (th[b] - prev < -Math.PI / 8) th[b] += Math.PI / 4; }
                for (var k = 0; k < payload; k++) { var pos = (k + 0.5) / Bk - 0.5; var b0 = (int)Math.Floor(pos); var fr = pos - b0; var i0 = Math.Clamp(b0, 0, nbk - 1); var i1 = Math.Clamp(b0 + 1, 0, nbk - 1); phTrack[k] = phi + f1 * (90 + k) + th[i0] * (1 - fr) + th[i1] * fr; }
            }
            else for (var k = 0; k < payload; k++) phTrack[k] = phi + f1 * (90 + k);
            f1Ref = f1; phiRef = phi;
            var data = new List<Complex>(payload); for (var k = 0; k < payload; k++) if (!isPilot[k]) data.Add(Descr(k, phTrack[k]));
            // noise variance from the distance of the symbols to the nearest constellation point
            double nv = 0; var cnt = 0; for (var k = 0; k < data.Count; k += 3) { var d = double.MaxValue; foreach (var q in cons) { var e = data[k] - q; var m = e.Real * e.Real + e.Imaginary * e.Imaginary; if (m < d) d = m; } nv += d; cnt++; }
            nv = Math.Max(0.003, nv / Math.Max(1, cnt));
            var llr = DvbS2Mod.Deinterleave(DvbS2Mod.Demap(data, mod, info.Rate, nv), mod, info.Rate);
            var key = info.Rate + (shortF ? "s" : "n"); if (!_ldpc.TryGetValue(key, out var ldpc)) _ldpc[key] = ldpc = new DvbS2.Ldpc(info.Rate, shortF);
            if (llr.Length != ldpc.Nf) return false;
            return ldpc.Decode(llr, MaxIter, out bits, out iters);
        }

        public Result Decode(Complex[] y, Action<byte[]>? onTs = null)
        {
            var frames = 0; var good = 0; var list = new List<DvbS2.BbFrame>(); var ts = new BbToTs { OnPacket = p => onTs?.Invoke(p) };
            var scr = DvbS2.ScrambleSequence();
            // differential template of the 26 SOF symbols: insensitive to carrier phase and to small frequency offsets
            var sofSym = DvbS2.HeaderSymbols(0).Take(26).ToArray(); var d = new Complex[26]; for (var k = 1; k < 26; k++) d[k] = sofSym[k] * Complex.Conjugate(sofSym[k - 1]);
            double Metric(int p)
            {
                if (p < 0 || p + 26 >= y.Length) return 0;
                Complex acc = 0; double pw = 1e-9; for (var k = 1; k < 26; k++) { var z = y[p + k] * Complex.Conjugate(y[p + k - 1]); acc += z * Complex.Conjugate(d[k]); pw += y[p + k].Magnitude * y[p + k - 1].Magnitude; }
                return acc.Magnitude / pw;
            }
            var known0 = DvbS2.HeaderSymbols(0);
            var searchFrom = 0; int expected = -1; double carry = double.NaN;
            while (true)
            {
                int p0;
                if (expected < 0)
                {
                    // acquisition: a position whose SOF correlation repeats at a frame distance (normal frames, with or without pilots), averaged over up to four frames
                    int bestP = -1; double bestS = 0; var end = Math.Min(y.Length - 3600, searchFrom + 40000);
                    for (var p = searchFrom; p < end; p++)
                    {
                        var m0 = Metric(p); if (m0 < 0.3) continue;
                        foreach (var len in AllLens)
                        {
                            double s = m0; var cnt = 1; for (var f = 1; f < 4; f++) { if (p + f * len + 26 >= y.Length) break; s += Metric(p + f * len); cnt++; }
                            if (cnt < 2) continue; s /= cnt; if (s > bestS) { bestS = s; bestP = p; }
                        }
                    }
                    if (bestP >= 0 && bestS >= 0.4)
                    {
                        // earliest position that is almost as good (the best one may be a later frame of the same stream)
                        for (var p = searchFrom; p < bestP; p++)
                        {
                            var m0 = Metric(p); if (m0 < 0.3) continue; var hit = false;
                            foreach (var len in AllLens) { double s = m0; var cnt = 1; for (var f = 1; f < 4; f++) { if (p + f * len + 26 >= y.Length) break; s += Metric(p + f * len); cnt++; } if (cnt >= 2 && s / cnt >= 0.9 * bestS) { hit = true; break; } }
                            if (hit) { bestP = p; break; }
                        }
                    }
                    if (bestP < 0 || bestS < 0.4) { if (end >= y.Length - 3600) break; searchFrom = end; continue; }
                    p0 = bestP; Log?.Invoke($"sync a {p0}, metrica {bestS:0.00}");
                }
                else
                {
                    p0 = expected; double bm = Metric(p0); var bp = p0; for (var q = p0 - 6; q <= p0 + 6; q++) { var m = Metric(q); if (m > bm) { bm = m; bp = q; } }
                    p0 = bp;
                    if (bm < 0.2) { expected = -1; searchFrom = Math.Max(0, p0 - 27000); continue; }
                }
                if (p0 + 90 > y.Length) break;
                // PLS and exact frame position: for each shift of a few symbols and each candidate header (modcod, pilots) estimate the carrier on all 90 symbols and keep the strongest coherent sum
                var bestMc = 0; var bestPil = false; var bestShort = false; double bc = -1; var bestShift = 0; double prevScore = -1; var prevShift = 0;
                for (var sh = -3; sh <= 3; sh++)
                {
                    if (p0 + sh < 0 || p0 + sh + 90 > y.Length) continue;
                    for (var shortF = 0; shortF < 2; shortF++) for (var mc = 1; mc <= 28; mc++) for (var pil = 0; pil < 2; pil++)
                    {
                        if (DvbS2Mod.Info(mc, shortF == 1) == null) continue;
                        var kn = DvbS2.HeaderSymbols(DvbS2.Plsc(mc, shortF == 1, pil == 1)); var z = new Complex[90]; for (var k = 0; k < 90; k++) z[k] = y[p0 + sh + k] * Complex.Conjugate(kn[k]);
                        Complex dz = 0; for (var k = 1; k < 90; k++) dz += z[k] * Complex.Conjugate(z[k - 1]);
                        var ff = Math.Atan2(dz.Imaginary, dz.Real); Complex acc = 0; for (var k = 0; k < 90; k++) acc += z[k] * Complex.FromPolarCoordinates(1, -ff * k);
                        if (acc.Magnitude > bc) { bc = acc.Magnitude; bestMc = mc; bestPil = pil == 1; bestShort = shortF == 1; bestShift = sh; }
                        if (mc == _lastMc && (pil == 1) == _lastPil && (shortF == 1) == _lastShort && acc.Magnitude > prevScore) { prevScore = acc.Magnitude; prevShift = sh; }
                    }
                }
                // a stream keeps its modcod: with a weak header keep the last confirmed one unless another is clearly stronger
                if (_lastMc > 0 && _failStreak < 6 && prevScore > 0 && !(bestMc == _lastMc && bestPil == _lastPil && bestShort == _lastShort)) { bestMc = _lastMc; bestPil = _lastPil; bestShort = _lastShort; bestShift = prevShift; }
                p0 += bestShift; var hdr = y.Skip(p0).Take(90).ToArray();
                // refine the carrier on the whole (now known) header
                var known = DvbS2.HeaderSymbols(DvbS2.Plsc(bestMc, bestShort, bestPil));
                Complex fs1 = 0; for (var k = 1; k < 90; k++) fs1 += hdr[k] * Complex.Conjugate(known[k]) * Complex.Conjugate(hdr[k - 1] * Complex.Conjugate(known[k - 1]));
                var f1 = double.IsNaN(carry) ? Math.Atan2(fs1.Imaginary, fs1.Real) : carry;
                Complex ph1 = 0; for (var k = 0; k < 90; k++) ph1 += hdr[k] * Complex.Conjugate(known[k]) * Complex.FromPolarCoordinates(1, -f1 * k);
                var phi = Math.Atan2(ph1.Imaginary, ph1.Real);
                var nFrameBits = bestShort ? DvbS2.NShort : DvbS2.N; var bps = DvbS2Mod.Info(bestMc, bestShort) is { } im0 ? DvbS2Mod.Bits(im0.Mod) : 2; var slots = nFrameBits / bps / 90; var nPilotBlocks = bestPil ? (slots - 1) / 16 : 0; var nData = slots * 90;
                var frameLen = 90 + nData + nPilotBlocks * 36;
                if (p0 + frameLen > y.Length) break;
                frames++; expected = p0 + frameLen;
                var payload = frameLen - 90; double pwr = 0; for (var k = 0; k < payload; k++) pwr += y[p0 + 90 + k].Magnitude * y[p0 + 90 + k].Magnitude; var scale = 1 / Math.Sqrt(pwr / payload);
                var isPilot = new bool[payload]; if (bestPil) for (var b = 0; b < nPilotBlocks; b++) { var s0 = (b + 1) * 1440 + b * 36; for (var k = 0; k < 36; k++) isPilot[s0 + k] = true; }
                Complex Descr(int k, double ph) { var s = y[p0 + 90 + k] * scale * Complex.FromPolarCoordinates(1, -ph); var r = scr[k]; return r switch { 0 => s, 1 => new Complex(s.Imaginary, -s.Real), 2 => -s, _ => new Complex(-s.Imaginary, s.Real) }; }
                if (bestMc > 11)
                {
                    var okH = HigherOrder(y, p0, payload, scale, isPilot, scr, bestMc, bestShort, bestPil, ref f1, ref phi, out var bitsH, out var itersH);
                    if (okH) { carry = f1; _lastMc = bestMc; _lastPil = bestPil; _lastShort = bestShort; _failStreak = 0; } else if (++_failStreak >= 6) { _lastMc = 0; carry = double.NaN; }
                    var infH = DvbS2Mod.Info(bestMc, bestShort)!.Value;
                    Log?.Invoke($"trama {frames} a {p0}: f1 {f1:0.00000}, modcod {bestMc} ({infH.Mod} {infH.Rate}){(bestShort ? " corto" : "")}{(bestPil ? " pilot" : "")}, LDPC {(okH ? "ok" : "no")} in {itersH} iter");
                    if (okH) { var bbH = DvbS2.ParseBb(bitsH, bestMc, bestShort); if (bbH != null && bbH.HeaderOk) { good++; list.Add(bbH); ts.Push(bbH); } }
                    continue;
                }
                // residual frequency from the whole payload: after descrambling the fourth power removes the QPSK modulation; the lag product gives the offset, lags 4, 16, 64, 256 in turn
                foreach (var lag in double.IsNaN(carry) ? new[] { 4, 16, 64, 256 } : new[] { 64, 256 })
                {
                    var u4 = new Complex[payload]; for (var k = 0; k < payload; k++) { var u = Descr(k, phi + f1 * (90 + k)); var u2 = u * u; u4[k] = u2 * u2; }
                    Complex rr = 0; for (var k = lag; k < payload; k++) rr += u4[k] * Complex.Conjugate(u4[k - lag]);
                    f1 += Math.Atan2(rr.Imaginary, rr.Real) / (4 * lag);
                }
                // block-wise Viterbi&Viterbi phase tracking: per block of 400 symbols the residual phase from the fourth power, unwrapped (mod pi/2), smoothed, interpolated
                var phTrack = new double[payload];
                {
                    const int Bk = 400; var nbk = Math.Max(1, payload / Bk); var th = new double[nbk];
                    for (var b = 0; b < nbk; b++)
                    {
                        Complex pp = 0; for (var k = b * Bk; k < Math.Min(payload, (b + 1) * Bk); k++) { var u = Descr(k, phi + f1 * (90 + k)); var u2 = u * u; pp += u2 * u2; }
                        th[b] = (Math.Atan2(pp.Imaginary, pp.Real) - Math.PI) / 4;
                    }
                    for (var b = 0; b < nbk; b++) { var prev = b == 0 ? 0 : th[b - 1]; while (th[b] - prev > Math.PI / 4) th[b] -= Math.PI / 2; while (th[b] - prev < -Math.PI / 4) th[b] += Math.PI / 2; }
                    var sm = new double[nbk]; for (var b = 0; b < nbk; b++) { double a2 = 0; var c2 = 0; for (var q = Math.Max(0, b - 1); q <= Math.Min(nbk - 1, b + 1); q++) { a2 += th[q]; c2++; } sm[b] = a2 / c2; }
                    for (var k = 0; k < payload; k++)
                    {
                        var pos = (k + 0.5) / Bk - 0.5; var b0 = (int)Math.Floor(pos); var fr0 = pos - b0; var i0 = Math.Clamp(b0, 0, nbk - 1); var i1 = Math.Clamp(b0 + 1, 0, nbk - 1);
                        phTrack[k] = phi + f1 * (90 + k) + sm[i0] * (1 - fr0) + sm[i1] * fr0;
                    }
                }
                var rate = DvbS2.QpskRates[bestMc - 1]; var key = rate + (bestShort ? "s" : "n"); if (!_ldpc.TryGetValue(key, out var ldpc)) _ldpc[key] = ldpc = new DvbS2.Ldpc(rate, bestShort);
                var okL = false; byte[] bits = Array.Empty<byte>(); var iters = 0; var tries = 0; double lastFr = f1;
                // noise variance per component from the block estimate, for the soft-decision phase detector
                double sig2 = 0; { const double A = 0.70710678; var cnt = 0; for (var k = 0; k < payload; k += 3) { var u = Descr(k, phi + f1 * (90 + k)); sig2 += (Math.Pow(Math.Abs(u.Real) - A, 2) + Math.Pow(Math.Abs(u.Imaginary) - A, 2)) / 2; cnt++; } sig2 = Math.Max(0.03, sig2 / cnt); }
                var cSoft = 2 * 0.70710678 / sig2;
                // phase tracking settings tried in turn until the LDPC word is valid: slow decision-directed loop, none (block estimate only), faster loop
                foreach (var (alpha, beta) in new[] { (-1.0, 0.0), (LoopAlpha, LoopBeta), (0.0, 0.0), (0.02, 0.0002) })
                {
                    tries++; var phase = phi + f1 * 90; var fr = f1; var dataSym = new List<Complex>(32400);
                    for (var k = 0; k < payload; k++)
                    {
                        if (alpha < 0) { var ub = Descr(k, phTrack[k]); if (!isPilot[k]) dataSym.Add(ub); continue; }
                        var u = Descr(k, phase);
                        double e;
                        if (isPilot[k]) e = (u * Complex.Conjugate(new Complex(1, 1))).Imaginary / Math.Sqrt(2) / Math.Max(1e-9, u.Magnitude);
                        else e = (Math.Tanh(cSoft * u.Real) * u.Imaginary - Math.Tanh(cSoft * u.Imaginary) * u.Real) / Math.Max(1e-9, u.Magnitude);
                        fr += beta * e; phase += fr + alpha * e;
                        if (!isPilot[k]) dataSym.Add(u);
                    }
                    if (tries == 1) lastFr = f1;
                    if (dataSym.Count != nData) break;
                    var llr = new float[nFrameBits]; for (var k = 0; k < nData; k++) { llr[2 * k] = (float)dataSym[k].Real * 4; llr[2 * k + 1] = (float)dataSym[k].Imaginary * 4; }
                    if (DebugTruth != null && frames - 1 < DebugTruth.Count) { var tr = DebugTruth[frames - 1]; var er = 0; for (var k = 0; k < Math.Min(llr.Length, tr.Length); k++) if ((llr[k] < 0) != (tr[k] == 1)) er++; Log?.Invoke($"   tentativo {tries}: errori grezzi {er} ({er / (double)llr.Length:0.000})"); }
                    okL = ldpc.Decode(llr, MaxIter, out bits, out iters);
                    if (okL) { lastFr = fr; break; }
                }
                if (okL) { carry = lastFr; _lastMc = bestMc; _lastPil = bestPil; _lastShort = bestShort; _failStreak = 0; } else if (++_failStreak >= 6) { _lastMc = 0; carry = double.NaN; }
                Log?.Invoke($"trama {frames} a {p0}: f1 {f1:0.00000} phi {phi:0.00} sig2 {sig2:0.000}, modcod {bestMc} ({rate}){(bestShort ? " corto" : "")}{(bestPil ? " pilot" : "")}, LDPC {(okL ? "ok" : "no")} in {iters} iter (tentativo {tries})");
                if (okL) { var bb = DvbS2.ParseBb(bits, bestMc, bestShort); if (bb != null && bb.HeaderOk) { good++; list.Add(bb); ts.Push(bb); } }
            }
            return new Result(frames, good, list, ts.Packets);
        }
    }
}
