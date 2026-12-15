using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Ais
{
    // AIS physical layer for one 25 kHz channel: 9600 baud GMSK (an FM signal with +-2.4 kHz deviation). Takes the channel as
    // complex baseband at 48 kHz (5 samples per bit).
    //
    // AIS is made of short bursts (about 27 ms), each from a transmitter with its own carrier offset (a few kHz with cheap
    // crystals and the dongle's ppm error: as much as the deviation itself). A slicer that follows the signal continuously cannot
    // know the centre at the start of a burst, and loses the training sequence and the start flag. So the burst is found first with
    // a power detector, cut out, and decoded as a whole: its own mean frequency is measured, then every bit timing phase is tried
    // (best eye opening first), with the slicer re-centred on the mean of the two levels, until a frame passes the CRC.
    public sealed class GmskDemodulator
    {
        private const int Sps = 5;                    // samples per bit
        private const int Ring = 16384;
        private const int Smooth = 24;                // power smoothing: 0.5 ms
        private const int BlockLen = 960;             // noise blocks of 20 ms
        private const int MaxBurst = 7200;            // 150 ms: five slots
        private const int Pre = 480, Post = 120;      // samples kept around a burst
        private const double OnRatio = 2.0;           // burst starts at 3 dB above the noise
        private const double EndAbs = 1.5, EndRel = 0.003;   // a burst ends near the noise; its level may sag a lot on the way (AGC, fading)

        private readonly int _fs;
        private readonly float[] _re = new float[Ring], _im = new float[Ring];
        private long _n;                              // samples seen
        private readonly double[] _pw = new double[Smooth];
        private double _pwSum;

        private double _blkSum; private int _blkN; private bool _blkTaint;
        private readonly List<double> _blocks = new();
        private double _noise; private bool _noiseKnown;

        private bool _active; private long _start; private double _peak; private int _low;
        private long _decodeAt = -1, _burstStart, _burstEnd, _sigStart;
        private readonly Dictionary<ulong, long> _recent = new();

        /// <summary>Carrier offset of the burst of the frame being reported, in Hz, relative to the channel centre (valid inside FrameDecoded).</summary>
        public double LastCfoHz { get; private set; }
        private double _cfoNow, _cfoBias;

        /// <summary>Bursts (a signal well above the noise, long enough for a message) handed to the decoder since the start.</summary>
        public long Bursts { get; private set; }
        /// <summary>Mean power of the channel when nothing is received, in dB (full scale = 0 dB).</summary>
        public double NoiseDb => _noiseKnown && _noise > 0 ? 10 * Math.Log10(_noise) : double.NaN;

        /// <summary>Payload bits of a frame with a good CRC (FCS removed), in the order they were transmitted.</summary>
        public event Action<bool[]>? FrameDecoded;

        public GmskDemodulator(int sampleRate = 48000) { _fs = sampleRate; }

        public void Process(float[] re, float[] im, int count)
        {
            for (var i = 0; i < count; i++)
            {
                var idx = (int)(_n % Ring);
                _re[idx] = re[i]; _im[idx] = im[i];
                var p = (double)re[i] * re[i] + (double)im[i] * im[i];
                var slot = (int)(_n % Smooth);
                _pwSum += p - _pw[slot]; _pw[slot] = p;
                _n++;
                var smooth = _pwSum / Smooth;

                // noise floor: low percentile of the mean power of 20 ms blocks, blocks with a burst in them left out
                _blkSum += p; _blkN++;
                if (_active) _blkTaint = true;
                if (_blkN >= BlockLen)
                {
                    if (!_blkTaint)
                    {
                        _blocks.Add(_blkSum / _blkN);
                        if (_blocks.Count > 64) _blocks.RemoveAt(0);
                        var sorted = _blocks.OrderBy(v => v).ToArray();
                        _noise = sorted[sorted.Length / 4];
                        _noiseKnown = _blocks.Count >= 8;
                    }
                    _blkSum = 0; _blkN = 0; _blkTaint = false;
                }

                if (_decodeAt >= 0 && _n >= _decodeAt) { DecodeBurst(_burstStart, _burstEnd); _decodeAt = -1; }
                if (!_noiseKnown || _n < Smooth) continue;

                if (!_active)
                {
                    if (smooth > _noise * OnRatio && _decodeAt < 0) { _active = true; _start = _n - Smooth; _peak = smooth; _low = 0; }
                }
                else
                {
                    if (smooth > _peak) _peak = smooth;
                    var ended = smooth < _noise * EndAbs || smooth < _peak * EndRel;
                    _low = ended ? _low + 1 : 0;
                    var length = _n - _start;
                    if (_low >= 48 || length >= MaxBurst)
                    {
                        _active = false;
                        if (length > 400)
                        {
                            _burstStart = Math.Max(_start - Pre, _n - Ring + 16);
                            _burstEnd = _n;
                            _sigStart = _start;
                            _decodeAt = _n + Post;
                        }
                    }
                }
            }
        }

        // ---------------------------------------------------------------------------------------------------------
        private void DecodeBurst(long from, long to)
        {
            to = Math.Min(to + Post, _n);
            from = Math.Max(from, _n - Ring + 8);
            var len = (int)(to - from);
            if (len < 200) return;
            Bursts++;
            var re = new float[len]; var im = new float[len];
            for (var i = 0; i < len; i++) { var k = (int)((from + i) % Ring); re[i] = _re[k]; im[i] = _im[k]; }
            Decode(re, im, len, Math.Max(0, (int)(_sigStart - from)), (int)(_burstEnd - from));
        }

        private void Decode(float[] re, float[] im, int n, int core0, int core1)
        {
            _cfoBias = 0;
            if (DecodeOnce(re, im, n, core0, core1, out var f0)) return;
            _cfoBias = f0;
            // second chance: the channel filter has to let every carrier offset through, so it is wide; now that the burst's own
            // frequency is known, shift it to zero and filter it much narrower, which takes away noise
            var re2 = new float[n]; var im2 = new float[n];
            var c = Math.Cos(f0); var s = Math.Sin(f0);
            double cr = 1, ci = 0;
            var rr = new float[n]; var ri = new float[n];
            for (var i = 0; i < n; i++)
            {
                rr[i] = (float)(re[i] * cr + im[i] * ci);       // multiply by e^{-j f0 i}
                ri[i] = (float)(im[i] * cr - re[i] * ci);
                var ncr = cr * c + ci * s; ci = ci * c - cr * s; cr = ncr;
            }
            var h = NarrowTaps;
            var m = h.Length / 2;
            for (var i = 0; i < n; i++)
            {
                double a = 0, b = 0;
                var lo = Math.Max(0, i - m); var hi = Math.Min(n - 1, i + m);
                for (var k = lo; k <= hi; k++) { var w = h[k - i + m]; a += w * rr[k]; b += w * ri[k]; }
                re2[i] = (float)a; im2[i] = (float)b;
            }
            DecodeOnce(re2, im2, n, core0, core1, out _);
        }

        private static readonly double[] NarrowTaps = MakeNarrow();

        private static double[] MakeNarrow()
        {
            const int taps = 65; const double fc = 5500.0 / 48000;
            var h = new double[taps]; double sum = 0;
            for (var k = 0; k < taps; k++)
            {
                var x = k - taps / 2;
                var v = x == 0 ? 2 * fc : Math.Sin(2 * Math.PI * fc * x) / (Math.PI * x);
                h[k] = v * (0.54 - 0.46 * Math.Cos(2 * Math.PI * k / (taps - 1)));
                sum += h[k];
            }
            for (var k = 0; k < taps; k++) h[k] /= sum;
            return h;
        }

        private bool DecodeOnce(float[] re, float[] im, int n, int core0, int core1, out double f0)
        {
            f0 = 0;
            // phase of the signal, unwrapped
            var ph = new double[n];
            var step = new double[n];
            for (var i = 1; i < n; i++)
            {
                step[i] = Math.Atan2(im[i] * re[i - 1] - re[i] * im[i - 1], re[i] * re[i - 1] + im[i] * im[i - 1]);
                ph[i] = ph[i - 1] + step[i];
            }
            // the core of the burst: where the power is, away from its ramps; the mean frequency there is the carrier offset
            const int margin = 24;
            var a = Math.Min(core0 + margin, n - 1);
            var b = Math.Min(core1 - margin, n);
            if (b <= a + 100) { a = Math.Min(core0, n - 1); b = Math.Min(core1, n); }
            if (b <= a + 100) return false;
            for (var i = a; i < b; i++) f0 += step[i];
            f0 /= b - a;

            // eye opening for each timing phase: the mean |integral over one bit| inside the burst
            var hyp = new List<(double tau, double metric)>();
            for (var ti = 0; ti < 10; ti++)
            {
                var tau = 0.5 * ti;
                var s = Slice(ph, n, tau, f0);
                double sum = 0; var cnt = 0;
                for (var i = 0; i < s.m.Count; i++)
                {
                    var t = tau + Sps * (s.first + i);
                    if (t < a || t > b) continue;
                    sum += Math.Abs(s.m[i]); cnt++;
                }
                hyp.Add((tau, cnt > 0 ? sum / cnt : 0));
            }
            hyp.Sort((p, q) => q.metric.CompareTo(p.metric));

            for (var h = 0; h < Math.Min(4, hyp.Count); h++)
            {
                var tau = hyp[h].tau;
                var off = f0;
                var s = Slice(ph, n, tau, off);
                for (var it = 0; it < 2; it++)
                {
                    // the two levels of the frequency (marks and spaces): their middle is the slicer
                    double hi = 0, lo = 0; int nh = 0, nl = 0;
                    for (var i = 0; i < s.m.Count; i++)
                    {
                        var t = tau + Sps * (s.first + i);
                        if (t < a || t > b) continue;
                        if (s.m[i] > 0) { hi += s.m[i]; nh++; } else { lo += s.m[i]; nl++; }
                    }
                    if (nh == 0 || nl == 0) break;
                    var mid = 0.5 * (hi / nh + lo / nl) / Sps;
                    if (Math.Abs(mid) < 1e-6) break;
                    off += mid;
                    s = Slice(ph, n, tau, off);
                }
                _cfoNow = (off + _cfoBias) * 48000 / (2 * Math.PI);
                var line = new bool[s.m.Count];
                for (var i = 0; i < line.Length; i++) line[i] = s.m[i] > 0;
                foreach (var payload in Deframe(line)) { Emit(payload); }
                if (_emitted) { _emitted = false; return true; }

                // hard decisions failed: the Gaussian pulse of GMSK is three bits wide, so every bit leaks into its neighbours
                // (the integral over one bit is alpha * a[k] + beta * (a[k-1] + a[k+1])). Fit alpha and beta on the burst, then a
                // Viterbi search finds the bit sequence that fits best, which recovers bits the plain slicer gets wrong
                var y = new double[s.m.Count];
                for (var i = 0; i < y.Length; i++) y[i] = s.m[i] / (Math.PI / 2);
                var cur = line;
                for (var pass = 0; pass < 2 && y.Length > 40; pass++)
                {
                    double saa = 0, sab = 0, sbb = 0, sya = 0, syb = 0;
                    for (var i = 1; i + 1 < cur.Length; i++)
                    {
                        var tt = tau + Sps * (s.first + i);
                        if (tt < a || tt > b) continue;
                        double ak = cur[i] ? 1 : -1, nb = (cur[i - 1] ? 1 : -1) + (cur[i + 1] ? 1 : -1);
                        saa += ak * ak; sab += ak * nb; sbb += nb * nb; sya += y[i] * ak; syb += y[i] * nb;
                    }
                    var det = saa * sbb - sab * sab;
                    if (Math.Abs(det) < 1e-9) break;
                    var al = (sya * sbb - syb * sab) / det; var be = (syb * saa - sya * sab) / det;
                    if (al < 0.2) break;
                    var ml = Viterbi(y, al, be);
                    foreach (var payload in Deframe(ml)) { Emit(payload); }
                    if (_emitted) { _emitted = false; return true; }
                    var same = true;
                    for (var i = 0; i < ml.Length && same; i++) same = ml[i] == cur[i];
                    if (same) break;
                    cur = ml;
                }
            }
            return false;
        }

        // four states (the two previous line bits), cost = squared distance to the expected integral
        private static bool[] Viterbi(double[] y, double al, double be)
        {
            var K = y.Length;
            var back = new byte[K + 1, 4];
            var cost = new double[4]; var nc = new double[4];
            for (var k = 0; k < K; k++)
            {
                for (var i = 0; i < 4; i++) nc[i] = double.MaxValue;
                for (var st = 0; st < 4; st++)
                {
                    double pm = (st >> 1) != 0 ? 1 : -1, cu = (st & 1) != 0 ? 1 : -1;
                    for (var nb = 0; nb < 2; nb++)
                    {
                        double nx = nb != 0 ? 1 : -1;
                        var e = y[k] - (al * cu + be * (pm + nx));
                        var c = cost[st] + e * e;
                        var to = ((st & 1) << 1) | nb;
                        if (c < nc[to]) { nc[to] = c; back[k + 1, to] = (byte)st; }
                    }
                }
                Array.Copy(nc, cost, 4);
            }
            var best = 0;
            for (var i = 1; i < 4; i++) if (cost[i] < cost[best]) best = i;
            var outBits = new bool[K];
            var s = best;
            for (var k = K; k > 0; k--) { s = back[k, s]; outBits[k - 1] = (s & 1) != 0; }
            return outBits;
        }

        private bool _emitted;

        private (List<double> m, int first) Slice(double[] ph, int n, double tau, double f0)
        {
            var m = new List<double>();
            const double half = Sps / 2.0;
            var k0 = (int)Math.Ceiling((half - tau) / Sps);
            var k1 = (int)Math.Floor((n - 1 - half - tau) / Sps);
            for (var k = k0; k <= k1; k++)
            {
                var t = tau + Sps * k;
                m.Add(PhaseAt(ph, t + half) - PhaseAt(ph, t - half) - f0 * Sps);
            }
            return (m, k0);
        }

        private static double PhaseAt(double[] ph, double t)
        {
            if (t <= 0) return ph[0];
            var last = ph.Length - 1;
            if (t >= last) return ph[last];
            var i = (int)t; var f = t - i;
            return ph[i] * (1 - f) + ph[i + 1] * f;
        }

        // NRZI + HDLC: frames between flags, stuffed zeros removed, CRC-16/X.25 checked. Returns the payloads (FCS removed).
        private static List<bool[]> Deframe(bool[] line)
        {
            var result = new List<bool[]>();
            if (line.Length < 40) return result;
            var bits = new List<bool>(1100);
            var open = false;
            var pat = 0;
            var prev = line[0];
            for (var i = 1; i < line.Length; i++)
            {
                var bit = line[i] == prev;       // NRZI: no change = 1
                prev = line[i];
                pat = (pat >> 1) | (bit ? 0x80 : 0);
                if (pat == 0x7E)
                {
                    // the flag's first seven bits were stored as data
                    var cnt = bits.Count - 7;
                    if (open && cnt >= 80 && cnt % 8 == 0)
                    {
                        var payload = CheckCrc(bits, cnt);
                        if (payload != null) result.Add(payload);
                    }
                    open = true; bits.Clear();
                    continue;
                }
                if (pat == 0xFE) { open = false; bits.Clear(); continue; }
                if (!open) continue;
                if ((pat & 0xFC) == 0x7C) continue;                   // stuffed zero after five ones
                if (bits.Count < 1100) bits.Add(bit); else { open = false; bits.Clear(); }
            }
            return result;
        }

        private static bool[]? CheckCrc(List<bool> bits, int n)
        {
            var crc = 0xFFFF;
            for (var i = 0; i < n; i += 8)
            {
                var b = 0;
                for (var k = 0; k < 8; k++) if (bits[i + k]) b |= 1 << k;
                crc ^= b;
                for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x8408 : crc >> 1;
            }
            if ((crc ^ 0xFFFF) != 0x0F47) return null;
            var payload = new bool[n - 16];
            for (var i = 0; i < payload.Length; i++) payload[i] = bits[i];
            // HDLC sends every octet least significant bit first (the FCS above is computed over the bits as sent): put each group
            // of eight (the last one on its own) back in the order of the message tables, or every field comes out wrong
            // (type 1 reads as 8, MMSIs and positions are nonsense) even though the CRC is good
            for (var i = 0; i < payload.Length; i += 8) Array.Reverse(payload, i, Math.Min(8, payload.Length - i));
            return payload;
        }

        private void Emit(bool[] bits)
        {
            ulong hash = 1469598103934665603UL;
            foreach (var bt in bits) { hash ^= bt ? 1UL : 0UL; hash *= 1099511628211UL; }
            _emitted = true;
            LastCfoHz = _cfoNow;
            if (_recent.TryGetValue(hash, out var at) && _n - at < _fs / 2) return;
            _recent[hash] = _n;
            if (_recent.Count > 64)
            {
                var old = new List<ulong>();
                foreach (var kv in _recent) if (_n - kv.Value > _fs * 5L) old.Add(kv.Key);
                foreach (var k in old) _recent.Remove(k);
            }
            FrameDecoded?.Invoke(bits);
        }
    }
}
