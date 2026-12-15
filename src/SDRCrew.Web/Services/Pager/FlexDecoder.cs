using System;
using System.Collections.Generic;
using System.Text;

namespace SDRCrew.Web.Services.Pager
{
    /// <summary>
    /// FLEX paging receiver (Motorola), written from the FLEX descriptions of the MC68175 data sheet and the published analyses of the format: Sync1 at 1600 bit/s (the marker 0xA6C6AAAA
    /// between the code of the mode and its complement), the frame information word with cycle and frame number, then 11 blocks of 8 interleaved BCH(31,21) words for each of the
    /// phases (A; A and C at 3200 bit/s; A to D at 6400 bit/s, with 2 or 4 level FSK). Per phase the block information word, the address words, the vector words and the messages
    /// (alphanumeric with fragments, numeric) are read. Feed it the audio of an FM demodulator (any sample rate, either polarity); no encrypted message is interpreted.
    /// </summary>
    public sealed class FlexDecoder
    {
        public event Action<PagerMessage>? Message;
        public event Action<string>? Log;
        public double FrequencyMHz { get; set; }
        public long Syncs { get; private set; }
        public long Frames { get; private set; }
        public long WordsGood { get; private set; }
        public long WordsBad { get; private set; }

        // sync word codes (AAAA) of the modes: 1600 bit/s 2 level, 3200 bit/s 4 level (1600 baud), 6400 bit/s 4 level (3200 baud)
        private static readonly int[] ModeCodes = { 0x870C, 0xB068, 0xDEA0 };
        private static readonly string[] ModeNames = { "1600/2", "3200/4", "6400/4" };
        private static readonly int[] ModeBaud = { 1600, 1600, 3200 };
        private static readonly int[] ModeLevels = { 2, 4, 4 };
        private static readonly int[] ModePhases = { 1, 2, 4 };

        private readonly double _fs, _sps1600, _lpAlpha;
        private double _lp, _dc, _phase; private bool _prevPos, _have;
        private ulong _sh; private long _total;
        private readonly List<float> _raw = new(); private long _rawBase;
        private bool _cand; private int _candDist, _candMode; private bool _candInv; private double _candCenter;
        private readonly List<(double center, int mode, bool inv)> _pending = new();
        private readonly Dictionary<(long, int), (string text, int next, DateTime at)> _fragments = new();

        public FlexDecoder(double sampleRateHz)
        {
            _fs = sampleRateHz; _sps1600 = sampleRateHz / 1600.0;
            _lpAlpha = 1 - Math.Exp(-2 * Math.PI * 1100.0 / sampleRateHz);
        }

        public void Process(ReadOnlySpan<float> audio)
        {
            foreach (var s in audio)
            {
                _raw.Add(s);
                _lp += _lpAlpha * (s - _lp);
                if (!_have) { _dc = _lp; _have = true; }
                _dc += 0.0006 * (_lp - _dc);
                var pos = _lp - _dc > 0;
                if (pos != _prevPos) _phase -= 0.12 * (_phase - 0.5);
                _prevPos = pos;
                _phase += 1.0 / _sps1600; _total++;
                if (_phase >= 1.0) { var over = _phase - 1.0; _phase -= 1.0; Bit(pos, _total - 1 - over * _sps1600); }
            }
            ProcessPending();
            var keep = _total - (long)(_fs * 0.5); if (_pending.Count > 0) keep = Math.Min(keep, (long)(_pending[0].center - _sps1600 * 90));
            var drop = (int)Math.Max(0, keep - _rawBase);
            if (drop > (int)(_fs * 4)) { _raw.RemoveRange(0, drop); _rawBase += drop; }
        }

        private void Bit(bool pos, double center)
        {
            _sh = (_sh << 1) | (pos ? 1UL : 0UL);
            var best = 99; var bm = 0; var binv = false;
            for (var m = 0; m < ModeCodes.Length; m++)
            {
                var code = (ulong)ModeCodes[m];
                var pat = (code << 48) | (0xA6C6AAAAUL << 16) | (~code & 0xFFFF);
                var d = System.Numerics.BitOperations.PopCount(_sh ^ pat); if (d < best) { best = d; bm = m; binv = false; }
                var di = System.Numerics.BitOperations.PopCount(~_sh ^ pat); if (di < best) { best = di; bm = m; binv = true; }
            }
            if (Diagnostics && best <= 16 && best > SyncTolerance && _total % 7 == 0) Log?.Invoke($"  weak sync candidate at {center / _fs:0.000} s: {best} errors");
            if (best <= SyncTolerance)
            {
                if (!_cand || best < _candDist) { _cand = true; _candDist = best; _candMode = bm; _candInv = binv; _candCenter = center; }
            }
            else if (_cand)
            {
                _cand = false; Syncs++;
                if (Diagnostics) Log?.Invoke($"  sync {ModeNames[_candMode]} at {_candCenter / _fs:0.000} s, {_candDist} bit errors{(_candInv ? ", inverted" : "")}");
                if (_pending.Count == 0 || _candCenter - _pending[^1].center > _sps1600 * 200) _pending.Add((_candCenter, _candMode, _candInv));
            }
        }

        private void ProcessPending()
        {
            while (_pending.Count > 0 && _total > _pending[0].center + _fs * 2.0)
            {
                var (c, m, inv) = _pending[0]; _pending.RemoveAt(0);
                try { Frame(c, m, inv); } catch (Exception ex) { Log?.Invoke("FLEX: " + ex.Message); }
            }
        }

        // ---------------------------------------------------------------------------------------------------------------------------------

        private float[] Segment(double from, double to) { var a = (int)Math.Max(_rawBase, Math.Floor(from)) - (int)_rawBase; var b = (int)Math.Min(_rawBase + _raw.Count, Math.Ceiling(to)) - (int)_rawBase; var r = new float[Math.Max(0, b - a)]; for (var i = 0; i < r.Length; i++) r[i] = _raw[a + i]; return r; }

        private static float[] LowPass(float[] x, double fc, double fs)
        {
            var n = (int)Math.Round(4 * fs / fc) | 1; var h = new double[n]; double sum = 0;
            for (var k = 0; k < n; k++) { var t = k - n / 2; var v = t == 0 ? 2 * fc / fs : Math.Sin(2 * Math.PI * fc / fs * t) / (Math.PI * t); v *= 0.54 - 0.46 * Math.Cos(2 * Math.PI * k / (n - 1)); h[k] = v; sum += v; }
            var y = new float[x.Length];
            for (var i = 0; i < x.Length; i++)
            {
                double a = 0; for (var k = 0; k < n; k++) { var j = i + k - n / 2; if (j < 0 || j >= x.Length) continue; a += x[j] * h[k]; }
                y[i] = (float)(a / sum);
            }
            return y;
        }

        private static double Interp(float[] y, double p)
        {
            var i = (int)Math.Floor(p); var f = p - i; if (i < 0 || i + 1 >= y.Length) return double.NaN;
            return y[i] * (1 - f) + y[i + 1] * f;
        }

        public static bool MsbFirstInfo;
        private static int Rev21(uint v) { if (MsbFirstInfo) return (int)v; var r = 0; for (var i = 0; i < 21; i++) if ((v >> i & 1) != 0) r |= 1 << (20 - i); return r; }

        /// <summary>Reads one codeword (the bit sent first is the most significant) -> the 21 information bits with bit 0 = the first sent; -1 when it cannot be repaired.</summary>
        private static int Word(uint cw, out bool exact) { var r = PocsagDecoder.CorrectWord(cw, out var ok, out var fx); exact = ok && fx == 0; return ok ? Rev21((r >> 11) & 0x1FFFFF) ^ 0x1FFFFF : -1; }
        private static int Word(uint cw) { var r = PocsagDecoder.CorrectWord(cw, out var ok, out _); return ok ? Rev21((r >> 11) & 0x1FFFFF) ^ 0x1FFFFF : -1; }

        public bool Diagnostics { get; set; }
        public int SyncTolerance { get; set; } = 8;
        public double? FixedDataOffset { get; set; }
        /// <summary>3200 bit/s with 4 levels (1600 baud) is not yet checked against a real recording that decodes well, so it stays off unless asked for.</summary>
        public bool EnableThirtyTwoHundred4Level { get; set; }

        private void Frame(double cLast, int mode, bool inv)
        {
            if (mode == 1 && !EnableThirtyTwoHundred4Level) return;
            var sps = _sps1600; var baud = ModeBaud[mode]; var levels = ModeLevels[mode];
            var from = cLast - sps * 80; var to = cLast + _fs * 1.95;
            var seg = Segment(from, to); var off = Math.Floor(Math.Max(from, _rawBase));
            var lp1 = LowPass(seg, 1280, _fs);
            double At(float[] y, double t) => Interp(y, t - off);

            // level and size of the Sync1 symbols (their bits are known)
            var code = (ulong)ModeCodes[mode]; var pat = (code << 48) | (0xA6C6AAAAUL << 16) | (~code & 0xFFFF);
            double sum = 0, sumS = 0, sumAbs = 0;
            var lev = new double[64];
            for (var i = 0; i < 64; i++) { lev[i] = At(lp1, cLast - (63 - i) * sps); sum += lev[i]; }
            var dc = sum / 64;
            for (var i = 0; i < 64; i++) { var s = ((pat >> (63 - i)) & 1) == 1 ? 1.0 : -1.0; if (inv) s = -s; sumS += (lev[i] - dc) * s; sumAbs += Math.Abs(lev[i] - dc); }
            var amp = sumS / 64; if (amp < 1e-6) return;
            _ = sumAbs;
            int Bit1600(double t) { var v = At(lp1, t); if (double.IsNaN(v)) return -1; return ((v - dc) * (inv ? -1 : 1)) > 0 ? 1 : 0; }

            // the frame information word: Sync1, 16 more bits, then one codeword (the cycle and the frame number)
            int fiw = -1, fiwOff = -1;
            foreach (var maxFix in new[] { 0, 1 })
                foreach (var o in new[] { 16, 15, 17, 14, 18 })
                {
                    if (fiw >= 0) break;
                    uint cw = 0; var bad = false;
                    for (var i = 0; i < 32; i++) { var b = Bit1600(cLast + (1 + o + i) * sps); if (b < 0) { bad = true; break; } cw = (cw << 1) | (uint)b; }
                    if (bad) continue;
                    var r = PocsagDecoder.CorrectWord(cw, out var okw, out var fixedBits); if (!okw || fixedBits > maxFix) continue;
                    fiw = Rev21((r >> 11) & 0x1FFFFF) ^ 0x1FFFFF; fiwOff = o;
                }
            if (fiw < 0) { if (Diagnostics) Log?.Invoke($"FLEX {ModeNames[mode]}: sync but no valid frame information word"); return; }
            var cycle = (fiw >> 4) & 0xF; var frame = (fiw >> 8) & 0x7F;
            if (Diagnostics) { var sent = new StringBuilder(); for (var i = 0; i < 21; i++) sent.Append((fiw >> i) & 1); Log?.Invoke($"  FIW bits as sent: {sent}"); }

            // the data: symbols at the baud rate of the mode, starting after the FIW and Sync2
            var lpd = baud == 1600 ? lp1 : LowPass(seg, 0.8 * baud, _fs);
            var nSym = baud == 1600 ? 2816 : 5632; var ph = ModePhases[mode];
            var bestD = -1.0; var bestGood = -1; var bestScore = -1; List<int>[]? bestStreams = null;
            var nominal = fiwOff + (mode == 2 ? 74 : 73); var dLo = FixedDataOffset ?? nominal - 2.5; var dHi = FixedDataOffset ?? nominal + 2.5;
            for (var d = dLo; d <= dHi; d += 0.25)        // the data starts 89 bit times after Sync1 (the same time at every speed), give or take the timing error
            {
                var streams = Slice(lpd, dc, amp, inv, levels, baud, ph, nSym, cLast + d * sps, off);
                if (streams == null) continue;
                var good = 0; for (var k = 0; k < 8; k++) if (WordAt(streams[0], 0, k) >= 0) good++;
                var clean = 0; foreach (var st in streams) clean += CleanWords(st);
                clean = clean * 4 - (int)Math.Round(Math.Abs(d - nominal) * 2);              // a sure alignment wins; of equal ones the nearest to the nominal start
                if (clean > bestScore) { bestScore = clean; bestGood = good; bestD = d; bestStreams = streams; }
            }
            if (bestStreams == null || bestGood < 5) { if (Diagnostics) Log?.Invoke($"FLEX {ModeNames[mode]} cycle {cycle} frame {frame}: no readable data (best {bestGood}/8 words)"); return; }
            Frames++;
            if (Diagnostics) { var cl = new int[4]; for (var pp = 0; pp < ph; pp++) for (var k = 0; k < 88; k++) { uint cw0 = 0; for (var i = 0; i < 32; i++) { var idx = (k / 8) * 256 + 8 * i + (k % 8); cw0 = (cw0 << 1) | (uint)bestStreams[pp][idx]; } PocsagDecoder.CorrectWord(cw0, out var okc, out var fxc); if (okc && fxc == 0) cl[pp]++; } Log?.Invoke($"  clean words per phase: {cl[0]} {cl[1]} {cl[2]} {cl[3]} of 88; amp {amp:0.000}"); }
            if (Diagnostics) Log?.Invoke($"FLEX {ModeNames[mode]} cycle {cycle} frame {frame}: fiw offset {fiwOff}, data offset {bestD:0.00} ({bestD - fiwOff - 32:0.00} after the FIW), first block {bestGood}/8 words ok");
            if (Diagnostics) { var sbw = new StringBuilder("  words A: "); for (var k = 0; k < 88; k++) { var ww = WordAt(bestStreams[0], k / 8, k % 8); sbw.Append(ww < 0 ? "-- " : ww.ToString("X6") + " "); } Log?.Invoke(sbw.ToString()); }
            for (var p = 0; p < ph; p++) ParsePhase(bestStreams[p], p, mode, cycle, frame);
        }

        private List<int>[]? Slice(float[] y, double dc, double amp, bool inv, int levels, int baud, int phases, int nSym, double start, double off)
        {
            var streams = new List<int>[phases]; for (var i = 0; i < phases; i++) streams[i] = new List<int>(nSym);
            var step = _fs / baud; var v = new double[nSym];
            for (var k = 0; k < nSym; k++)
            {
                var x = Interp(y, start + k * step - off); if (double.IsNaN(x)) return null;
                v[k] = (x - dc) * (inv ? -1 : 1);
            }
            var t = 2.0 / 3.0 * amp;
            if (levels == 4)
            {
                // the two sizes of the inner and outer levels: a small k-means on |level| puts the threshold between them
                double c1 = amp / 3, c2 = amp;
                for (var it = 0; it < 6; it++)
                {
                    double s1 = 0, s2 = 0; int n1 = 0, n2 = 0; var mid = (c1 + c2) / 2;
                    foreach (var x in v) { var a = Math.Abs(x); if (a < mid) { s1 += a; n1++; } else { s2 += a; n2++; } }
                    if (n1 > 20 && n2 > 20) { c1 = s1 / n1; c2 = s2 / n2; }
                }
                if (c2 > 1.8 * c1 && c2 < 4.5 * c1) t = (c1 + c2) / 2;
            }
            for (var k = 0; k < nSym; k++)
            {
                if (levels == 2) { streams[0].Add(v[k] > 0 ? 1 : 0); continue; }
                var s = v[k] > t ? 3 : v[k] > 0 ? 2 : v[k] > -t ? 1 : 0;
                var a = s > 1 ? 1 : 0; var b = (s == 1 || s == 2) ? 1 : 0;
                if (phases == 2) { streams[0].Add(a); streams[1].Add(b); }
                else { var o = (k & 1) * 2; streams[o].Add(a); streams[o + 1].Add(b); }
            }
            return streams;
        }

        // how many of the 88 words of a phase are exact codewords (no bit repaired)
        private static int CleanWords(List<int> bits)
        {
            var n = 0;
            for (var b = 0; b < 11; b++)
                for (var k = 0; k < 8; k++)
                {
                    uint cw = 0; var ok = true;
                    for (var i = 0; i < 32; i++) { var idx = b * 256 + 8 * i + k; if (idx >= bits.Count) { ok = false; break; } cw = (cw << 1) | (uint)bits[idx]; }
                    if (ok && PocsagDecoder.IsValid(cw)) n++;
                }
            return n;
        }

        /// <summary>How well the words of a phase read as a FLEX frame: the block information word makes sense, the address words are legal and point at vector words of a known type.</summary>
        private static int Plausibility(List<int> bits)
        {
            var w = new int[88]; var valid = 0;
            for (var b = 0; b < 11; b++) for (var k = 0; k < 8; k++) { w[b * 8 + k] = WordAt(bits, b, k); if (w[b * 8 + k] >= 0) valid++; }
            if (valid < 70) return 0;
            var biw = w[0]; if (biw < 0) return 0;
            if (biw == 0 || biw == 0x1FFFFF) return 1;                         // an idle phase
            var voffset = (biw >> 10) & 0x3F; var aoffset = ((biw >> 8) & 3) + 1;
            if (voffset > 88 || aoffset > voffset) return 0;
            var score = 2; var windows = new List<(int a, int b)>();
            for (var i = aoffset; i < voffset; i++)
            {
                var aw = w[i]; if (aw < 0) { score -= 1; continue; }
                if (aw == 0 || aw == 0x1FFFFF) continue;
                var vi = voffset + (i - aoffset);
                if (aw >= 0x8001 && aw <= 0x1E0000 && vi < 88 && w[vi] >= 0)
                {
                    var t = (w[vi] >> 4) & 7; var m = (w[vi] >> 7) & 0x7F;
                    int len = t is 3 or 4 or 7 ? ((w[vi] >> 14) & 7) + 1 : t is 0 or 5 or 6 ? (w[vi] >> 14) & 0x7F : 0;
                    if (t is 1 or 2) { score += 1; continue; }                          // instructions and tones carry no message words
                    if (len == 0 || m < voffset + (voffset - aoffset) || m + len > 88) { score -= 3; continue; }
                    var overlap = false; foreach (var (wa, wb) in windows) if (m < wb && m + len > wa) overlap = true;
                    if (overlap) { score -= 4; continue; }
                    windows.Add((m, m + len)); score += 4 + (t is 3 or 5 ? 1 : 0);
                }
                else score -= 3;
            }
            return score;
        }

        // word k (0..7) of block b of a phase stream
        private bool[] _exact = new bool[88];
        private static int WordAt(List<int> bits, int block, int k) => WordAt(bits, block, k, out _);
        private static int WordAt(List<int> bits, int block, int k, out bool exact)
        {
            exact = false;
            uint cw = 0;
            for (var i = 0; i < 32; i++) { var idx = block * 256 + 8 * i + k; if (idx >= bits.Count) return -1; cw = (cw << 1) | (uint)bits[idx]; }
            return Word(cw, out exact);
        }

        // ---------------------------------------------------------------------------------------------------------------------------------

        private void ParsePhase(List<int> bits, int phase, int mode, int cycle, int frame)
        {
            var w = new int[88]; _exact = new bool[88];
            for (var b = 0; b < 11; b++) for (var k = 0; k < 8; k++) { w[b * 8 + k] = WordAt(bits, b, k, out var ex); _exact[b * 8 + k] = ex; if (w[b * 8 + k] >= 0) WordsGood++; else WordsBad++; }
            if (CleanWords(bits) < 56) return;                                    // a phase that is only noise
            var biw = w[0]; if (biw < 0 || biw == 0 || biw == 0x1FFFFF) return;
            var voffset = (biw >> 10) & 0x3F; var aoffset = ((biw >> 8) & 3) + 1;
            if (voffset > 88 || aoffset > voffset) return;
            for (var i = aoffset; i < voffset; i++)
            {
                var aw = w[i]; if (aw <= 0 || aw == 0x1FFFFF) continue;
                var isLong = aw < 0x8001 || aw > 0x1E0000;
                long cap; var vi = voffset + (i - aoffset);
                if (isLong)
                {
                    if (i + 1 >= voffset || w[i + 1] < 0) continue;
                    var aw2 = w[i + 1];
                    cap = aw + ((long)(aw2 ^ 0x1FFFFF) << 15) + 0x1F9000; i++;
                }
                else cap = aw - 0x8000;
                if (vi >= 88 || w[vi] < 0) continue;
                var addrOk = _exact[i] && (!isLong || _exact[i - 1]);
                Decode(w, vi, cap, isLong, phase, mode, cycle, frame, addrOk);
            }
        }

        private void Decode(int[] w, int vi, long cap, bool isLong, int phase, int mode, int cycle, int frame, bool addrOk)
        {
            if (!addrOk || !_exact[vi]) return;                               // only words that arrived without a repaired bit are trusted for the address and the vector
            var v = w[vi]; var type = (v >> 4) & 7; var mw1 = (v >> 7) & 0x7F;
            string text; var numeric = false;
            switch (type)
            {
                case 3: case 4: case 7:
                    {
                        var n = (v >> 14) & 7; var first = isLong ? vi + 1 : mw1; var cnt = n + 1; if (isLong) { first = mw1; cnt = n + 1; }
                        var skip = type == 7 ? 10 : 2; var sb = new StringBuilder(); var acc = 0; var nb = 0; var bitsSeen = 0;
                        for (var k = 0; k < cnt && first + k < 88; k++)
                        {
                            var ww = w[first + k]; if (ww < 0) { sb.Append('?'); continue; }
                            for (var b = 0; b < 21; b++)
                            {
                                if (k == 0 && bitsSeen < skip) { bitsSeen++; continue; }
                                acc |= ((ww >> b) & 1) << nb; if (++nb == 4) { sb.Append(Digit(acc)); acc = 0; nb = 0; }
                            }
                        }
                        text = sb.ToString().TrimEnd(' ', '\0'); numeric = true; break;
                    }
                case 0: case 5:
                    {
                        var len = (v >> 14) & 0x7F; if (len < 2 || mw1 + len > 88) return;
                        var head = isLong && vi + 1 < 88 && w[vi + 1] >= 0 ? w[vi + 1] : w[mw1];
                        if (head < 0) return;
                        var frag = (head >> 11) & 3; var cont = (head >> 10) & 1; var num = (head >> 13) & 0x3F;
                        var firstText = isLong ? mw1 : mw1 + 1; var last = mw1 + len - 1;
                        var sb = new StringBuilder();
                        for (var k = firstText; k <= last && k < 88; k++)
                        {
                            var ww = w[k]; if (ww < 0) { sb.Append('?'); continue; }
                            for (var c = 0; c < 3; c++)
                            {
                                if (k == firstText && frag == 3 && c == 0) continue;        // the signature of the first fragment
                                var ch = (ww >> (7 * c)) & 0x7F;
                                if (ch == 0x03 || ch == 0) continue;
                                sb.Append(ch is 10 or 13 ? ' ' : ch >= 32 && ch < 127 ? (char)ch : '.');
                            }
                        }
                        text = sb.ToString();
                        var key = (cap, num);
                        if (frag == 3)
                        {
                            if (cont == 1) { _fragments[key] = (text, 0, DateTime.UtcNow); return; }
                        }
                        else if (_fragments.TryGetValue(key, out var part))
                        {
                            text = part.text + text;
                            if (cont == 1) { _fragments[key] = (text, (frag + 1) % 3, DateTime.UtcNow); return; }
                            _fragments.Remove(key);
                        }
                        else return;                                                  // the first fragment was not heard: a middle or last part alone is not shown
                        break;
                    }
                default: return;                                                      // tone only, instructions, binary: nothing to show
            }
            if (!MessageWordsMostlyExact(w, type, mw1, v, isLong, vi)) return;
            if (Diagnostics) Log?.Invoke($"  {cycle}.{frame:000} {"ABCD"[phase]} {cap} type {type}");
            Emit(cap, text, numeric);
        }

        private bool MessageWordsMostlyExact(int[] w, int type, int mw1, int v, bool isLong, int vi)
        {
            int first, count;
            if (type is 3 or 4 or 7) { first = mw1; count = ((v >> 14) & 7) + 1; }
            else { first = mw1; count = (v >> 14) & 0x7F; }
            var bad = 0; var n = 0;
            for (var k = first; k < first + count && k < 88; k++) { n++; if (!_exact[k]) bad++; }
            return n == 0 || bad * 8 <= n;                                       // at most one word in eight repaired
        }

        private void Emit(long cap, string text, bool numeric) => Message?.Invoke(new PagerMessage { FrequencyMHz = FrequencyMHz, Protocol = "FLEX", Address = cap, Text = text, IsNumeric = numeric });

        private static char Digit(int v) => "0123456789 U -]["[v & 15];
    }
}
