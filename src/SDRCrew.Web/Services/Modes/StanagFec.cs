using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// Forward error correction of STANAG 4285: rate 1/2, K=7 convolutional code (T1 = x6+x4+x3+x1+x0, T2 = x6+x5+x4+x3+x0, T1 sent first,
    /// x6 the newest bit) behind a convolutional interleaver of 32 rows (row delay increment k: 24 / 2 at 1200 bit/s, 12 / 1 at 600-75;
    /// the input commutator visits the rows 0, 9, 18, 27, 4 ... = 9 t mod 32, the output goes 0, 1, 2 ...). The receiver does not know the
    /// data rate, the interleaver or the commutator phase, so it tries them on the bit stream and keeps the combination whose Viterbi
    /// decoding leaves almost no errors (random data leaves 11 %).
    ///
    /// Verified on a real recording: QPSK, 1200 bit/s, long interleaver (0.1 % errors). The BPSK rates (600 to 75 bit/s, repetition of
    /// the code pairs) and the short interleaver follow the same published description but were not seen on a real recording yet. The
    /// 2400 bit/s 8-PSK mode (punctured) is not implemented.
    /// </summary>
    internal sealed class StanagFec
    {
        public enum State { Collecting, Locked, NoCode }
        public State Status { get; private set; } = State.Collecting;
        public string Description { get; private set; } = "";

        private readonly List<float> _all = new();          // soft channel values: > 0 is a one, the size is the confidence
        private int _kind;
        private int _tried;
        private const int Mask1 = 0x6D, Mask2 = 0x4F;       // 0o133 and 0o171 with the newest bit in position 0
        private static readonly byte[,] Out0 = BuildOut(0), Out1 = BuildOut(1);

        private static byte[,] BuildOut(int which)
        {
            // for next state ns: predecessor p = (ns >> 1) | (which << 5); the new bit is ns & 1; value = the two code bits
            var t = new byte[64, 2];
            for (var ns = 0; ns < 64; ns++)
            {
                var p = (ns >> 1) | (which << 5); var reg = (p << 1) | (ns & 1);
                t[ns, 0] = (byte)(System.Numerics.BitOperations.PopCount((uint)(reg & Mask1)) & 1);
                t[ns, 1] = (byte)(System.Numerics.BitOperations.PopCount((uint)(reg & Mask2)) & 1);
            }
            return t;
        }

        // ---- locked state ----
        private int _k, _off, _par, _rep;
        private Queue<float>[]? _rows;
        private long _t;
        private long _skip;
        private readonly List<float> _pair = new();
        private readonly List<float> _coded = new();
        private float[] _pm = new float[64];
        private readonly List<byte[]> _bp = new();
        private readonly List<byte> _bitsOut = new();
        private uint _shift; private int _shiftBits;
        private bool _inMessage;

        private const uint Som = 0x03873C3C, Eom = 0x4B65A5B2;
        private const int Depth = 80;

        public void Reset() { Status = State.Collecting; Description = ""; _all.Clear(); _tried = 0; _rows = null; }

        /// <summary>Feeds the channel bits of one frame (1 bit per BPSK symbol, 2 per QPSK symbol). Text goes to <paramref name="emit"/>.</summary>
        public void Add(int kind, List<float> bits, Action<string> emit)
        {
            if (kind != _kind) { _kind = kind; Reset(); }
            if (kind == 3) { Status = State.NoCode; return; }
            if (Status == State.NoCode) return;
            if (Status == State.Locked) { Stream(bits, emit); return; }
            _all.AddRange(bits);
            // idle (all zero or all one): the code carries nothing worth decoding
            if (_all.Count >= 2000)
            {
                var ones = 0; for (var i = _all.Count - 2000; i < _all.Count; i++) ones += _all[i] > 0 ? 1 : 0;
                if (ones < 60 || ones > 1940) { Status = State.NoCode; _all.Clear(); return; }
            }
            var shortMin = 32 * 31 * (kind == 2 ? 2 : 1) + 64 + 1700;
            var longMin = 32 * 31 * (kind == 2 ? 24 : 12) + 64 + 1700;
            if (_tried == 0 && _all.Count >= shortMin) { _tried = 1; if (Search(kind == 2 ? 2 : 1, emit)) return; }
            if (_tried == 1 && _all.Count >= longMin) { _tried = 2; if (Search(kind == 2 ? 24 : 12, emit)) return; }
            if (_tried == 2 && _all.Count >= longMin + 6000) Status = State.NoCode;
            if (_all.Count > 90000) Status = State.NoCode;
        }

        private bool Search(int k, Action<string> emit)
        {
            var reps = _kind == 2 ? new[] { 1 } : new[] { 1, 2, 4, 8 };
            double best = 1, second = 1; int bo = 0, bp = 0, br = 1; var all = new List<double>();
            foreach (var rep in reps)
                for (var off = 0; off < 32; off++)
                {
                    var d = Deinterleave(_all, k, off);
                    var start = 32 * 31 * k + 64;
                    if (d.Count <= start + 1700) continue;
                    var x = Combine(d, start, rep); var here = 1.0; var herePar = 0;
                    for (var par = 0; par < 2; par++)
                    {
                        if (x.Count < par + 1200) continue;
                        var sc = Score(x, par, 1200);
                        if (sc < here) { here = sc; herePar = par; }
                    }
                    // the two parities of one offset are the same configuration shifted by a bit: only different (repetition, offset) pairs compete
                    if (here < 1.0) all.Add(here);
                    if (here < best) { second = best; best = here; bo = off; bp = herePar; br = rep; }
                    else if (here < second) second = here;
                }
            if (Environment.GetEnvironmentVariable("STANAG_DEBUG") == "1") Console.Error.WriteLine($"FEC search k={k} bits={_all.Count}: best residual {best * 100:0.0} % typical {(all.Count > 0 ? all.OrderBy(v => v).ElementAt(all.Count / 2) : 1) * 100:0.0} % (rep {br}, offset {bo}, parity {bp})");
            // clean signal: almost no errors. Weak signal (a few dB, a fading channel): the right combination still stands clearly out of the rest, which leave about 11 % like random data
            all.Sort(); var typical = all.Count > 0 ? all[all.Count / 2] : 1.0;          // the middle of all the wrong combinations: about 11 % for random data
            if (!(best <= 0.025 || (best <= 0.085 && typical - best >= 0.035))) return false;
            _k = k; _off = bo; _par = bp; _rep = br;
            Description = _kind == 2
                ? string.Format("QPSK 1200 bit/s, {0}", k == 24 ? Loc.T("interleaver lungo", "long interleaver") : Loc.T("interleaver corto", "short interleaver"))
                : string.Format("BPSK {0} bit/s, {1}", 600 / br, k == 12 ? Loc.T("interleaver lungo", "long interleaver") : Loc.T("interleaver corto", "short interleaver"));
            Status = State.Locked;
            _rows = new Queue<float>[32];
            for (var i = 0; i < 32; i++) { _rows[i] = new Queue<float>(); for (var j = 0; j < (31 - i) * k + 1; j++) _rows[i].Enqueue(0); }
            _t = 0; _skip = 32L * 31 * k + 64 + _par; _pair.Clear(); _coded.Clear();
            Array.Clear(_pm); _bp.Clear(); _bitsOut.Clear(); _shift = 0; _shiftBits = 0; _inMessage = false;
            emit(string.Format("[{0:HH:mm:ss}] FEC: {1} ({2:0.0} % {3})\n", DateTime.UtcNow, Description, best * 100, Loc.T("errori residui", "residual errors")));
            var copy = new List<float>(_all); _all.Clear();
            Stream(copy, emit);
            return true;
        }

        private static List<float> Deinterleave(List<float> bits, int k, int off)
        {
            var rows = new Queue<float>[32];
            for (var i = 0; i < 32; i++) { rows[i] = new Queue<float>(); for (var j = 0; j < (31 - i) * k + 1; j++) rows[i].Enqueue(0); }
            var o = new List<float>(bits.Count);
            for (var t = 0; t < bits.Count; t++)
            {
                rows[t % 32].Enqueue(bits[t]);
                var r = (9 * t + off) % 32;
                o.Add(rows[r].Count > 0 ? rows[r].Dequeue() : 0f);
            }
            return o;
        }

        // repeated pairs (a b)(a b)... -> one pair by majority
        private static List<byte> Combine(List<float> d, int start, int rep)
        {
            var x = new List<byte>();
            if (rep == 1) { for (var i = start; i < d.Count; i++) x.Add((byte)(d[i] > 0 ? 1 : 0)); return x; }
            var g = 2 * rep;
            for (var i = start; i + g <= d.Count; i += g)
            {
                float a = 0, b = 0;      // the repeats are added with their confidence: a weak repeat counts less than a strong one
                for (var r = 0; r < rep; r++) { a += d[i + 2 * r]; b += d[i + 2 * r + 1]; }
                x.Add((byte)(a > 0 ? 1 : 0)); x.Add((byte)(b > 0 ? 1 : 0));
            }
            return x;
        }

        // error rate of the best path (free start state) over `count` coded bits
        private static double Score(List<byte> x, int from, int count)
        {
            var pm = new int[64]; var nw = new int[64];
            var steps = count / 2;
            for (var i = 0; i < steps; i++)
            {
                int r0 = x[from + 2 * i], r1 = x[from + 2 * i + 1];
                for (var ns = 0; ns < 64; ns++)
                {
                    var p0 = ns >> 1; var p1 = p0 | 32;
                    var m0 = pm[p0] + (Out0[ns, 0] != r0 ? 1 : 0) + (Out0[ns, 1] != r1 ? 1 : 0);
                    var m1 = pm[p1] + (Out1[ns, 0] != r0 ? 1 : 0) + (Out1[ns, 1] != r1 ? 1 : 0);
                    nw[ns] = Math.Min(m0, m1);
                }
                (pm, nw) = (nw, pm);
            }
            var best = int.MaxValue; foreach (var v in pm) best = Math.Min(best, v);
            return best / (double)(steps * 2);
        }

        // ---- live decoding ----
        private void Stream(List<float> bits, Action<string> emit)
        {
            foreach (var b in bits)
            {
                _rows![(int)(_t % 32)].Enqueue(b);
                var r = (int)((9 * _t + _off) % 32);
                var o = _rows[r].Count > 0 ? _rows[r].Dequeue() : 0f;
                _t++;
                if (_skip > 0) { _skip--; continue; }
                if (_rep == 1) _coded.Add(o);
                else
                {
                    _pair.Add(o);
                    if (_pair.Count == 2 * _rep)
                    {
                        float a = 0, bb = 0;
                        for (var q = 0; q < _rep; q++) { a += _pair[2 * q]; bb += _pair[2 * q + 1]; }
                        _coded.Add(a / _rep); _coded.Add(bb / _rep); _pair.Clear();
                    }
                }
                while (_coded.Count >= 2) { Step(_coded[0], _coded[1]); _coded.RemoveRange(0, 2); }
            }
            DrainDecoded(emit);
        }

        // soft decision Viterbi: the cost of a branch is minus the correlation of its two code bits with the received values (about 2 dB better than hard decisions)
        private void Step(float r0, float r1)
        {
            var nw = new float[64]; var dec = new byte[64];
            for (var ns = 0; ns < 64; ns++)
            {
                var p0 = ns >> 1; var p1 = p0 | 32;
                var m0 = _pm[p0] + (Out0[ns, 0] != 0 ? -r0 : r0) + (Out0[ns, 1] != 0 ? -r1 : r1);
                var m1 = _pm[p1] + (Out1[ns, 0] != 0 ? -r0 : r0) + (Out1[ns, 1] != 0 ? -r1 : r1);
                if (m1 < m0) { nw[ns] = m1; dec[ns] = 1; } else { nw[ns] = m0; dec[ns] = 0; }
            }
            var min = float.MaxValue; foreach (var v in nw) min = Math.Min(min, v);
            for (var i = 0; i < 64; i++) nw[i] -= min;
            _pm = nw; _bp.Add(dec);
        }

        private void DrainDecoded(Action<string> emit)
        {
            // trace back from the best state: everything older than Depth steps is final
            var n = _bp.Count;
            if (n <= Depth) return;
            var s = 0; var bestM = float.MaxValue;
            for (var i = 0; i < 64; i++) if (_pm[i] < bestM) { bestM = _pm[i]; s = i; }
            var bits = new byte[n];
            for (var i = n - 1; i >= 0; i--) { bits[i] = (byte)(s & 1); s = (s >> 1) | (_bp[i][s] != 0 ? 32 : 0); }
            var final = n - Depth;
            for (var i = 0; i < final; i++) Data(bits[i], emit);
            _bp.RemoveRange(0, final);
        }

        private void Data(byte bit, Action<string> emit)
        {
            _shift = (_shift << 1) | bit; if (_shiftBits < 32) _shiftBits++;
            _bitsOut.Add(bit);
            _ita.Add(bit, c => { if (!_ita.WasActive) FlushLine(emit); emit(c); });
            if (_bitsOut.Count == 8) { var v = 0; foreach (var x in _bitsOut) v = (v << 1) | x; Raw((byte)v, emit); _bitsOut.Clear(); }
            if (_shiftBits < 32) return;
            if (!_inMessage && System.Numerics.BitOperations.PopCount(_shift ^ Som) <= 2) { FlushLine(emit); emit("[SOM]\n"); _inMessage = true; _bitsOut.Clear(); }
            else if (_inMessage && System.Numerics.BitOperations.PopCount(_shift ^ Eom) <= 2) { FlushLine(emit); emit("[EOM]\n"); _inMessage = false; _bitsOut.Clear(); }
        }

        private readonly FramedText _ita = new();
        private readonly StringBuilder _hex = new();
        private readonly StringBuilder _asc = new();
        /// <summary>True while the decoded payload looks like ciphertext (random bytes, no text framing): the radio link is decoded correctly, the content is not readable without the key.</summary>
        public bool Encrypted { get; private set; }
        private readonly int[] _hist = new int[256]; private int _histN;

        // windows of 2048 bytes: random bytes give about 7.9 bits of entropy per byte, text and framed ITA2 far less
        private void Judge(byte v, Action<string> emit)
        {
            _hist[v]++; if (++_histN < 2048) return;
            double h = 0; foreach (var c in _hist) if (c > 0) { var p = c / (double)_histN; h -= p * Math.Log2(p); }
            Array.Clear(_hist); _histN = 0;
            var random = h > 7.7 && !_ita.Active;
            if (random && !Encrypted)
            {
                Encrypted = true; FlushLine(emit);
                emit(string.Format(System.Globalization.CultureInfo.InvariantCulture, "[{0:HH:mm:ss}] {1}\n", DateTime.UtcNow, Loc.T(
                    $"TRAFFICO CIFRATO: il collegamento e' decodificato bene (FEC senza errori) ma i dati sono casuali (entropia {h:0.00} bit per byte, nessuna struttura di testo): non si possono leggere senza la chiave. Sotto, i caratteri che ne risultano.",
                    $"ENCRYPTED TRAFFIC: the link is decoded correctly (FEC without errors) but the data is random (entropy {h:0.00} bits per byte, no text structure): it cannot be read without the key. The characters it makes follow.")));
            }
            else if (!random && Encrypted)
            {
                Encrypted = false; FlushLine(emit);
                emit(string.Format("[{0:HH:mm:ss}] {1}\n", DateTime.UtcNow, Loc.T("Il traffico non sembra piu' cifrato.", "The traffic no longer looks encrypted.")));
            }
        }

        private void Raw(byte v, Action<string> emit)
        {
            Judge(v, emit);
            _hex.Append(v.ToString("X2")).Append(' ');
            _asc.Append(v >= 32 && v < 127 ? (char)v : '.');
            if (_asc.Length >= 64) FlushLine(emit);
        }
        private void FlushLine(Action<string> emit)
        {
            if (_asc.Length == 0) return;
            if (_ita.Active) { _hex.Clear(); _asc.Clear(); return; }      // readable text is being shown instead of the hex dump
            emit(_asc + "\n"); _hex.Clear(); _asc.Clear();                 // only the characters, never a hex dump
        }
    }
}
