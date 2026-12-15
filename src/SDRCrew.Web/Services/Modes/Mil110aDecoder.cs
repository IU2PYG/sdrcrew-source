using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// MIL-STD-188-110A/B/C serial single-tone modem (2400 baud 8PSK on an 1800 Hz sub-carrier).
    ///
    /// The waveform is written from the published standard: preamble of 3 (short) or 24 (long) segments of 200 ms with the data rate
    /// (D1, D2) and a count-down, then data frames of unknown symbols and known "probe" symbols (zeros) under a 160-symbol scrambler;
    /// rate 1/2 convolutional code (the same as STANAG 4285), repetition for 300 and 150 bit/s, a 40-row block interleaver.
    /// The receiver searches the preamble, trains a fractionally spaced least-squares equaliser on the known symbols (preamble, then the
    /// probes of the 13 frames around the one being read), reads the unknown symbols as soft decisions and decodes them with a soft
    /// Viterbi decoder. 75 bit/s (orthogonal sets) and the 2400 bit/s digital voice are recognised but not decoded.
    /// </summary>
    public sealed class Mil110aDecoder : IStreamDecoder
    {
        private const int Sps = 4;
        private const int SegSyms = 480, SegLen = SegSyms * Sps;
        private static readonly int[] Offs = { -8, -6, -4, -2, 0, 2, 4, 6, 8 };       // T/2-spaced taps, +-2 symbols
        private const int T = 9;
        private const int FrameWin = 6;

        public event Action<string>? Text;
        public event Action<string>? Info;
        /// <summary>Diagnostics for the research bench.</summary>
        public Action<string>? Trace;
        public void Dispose() { }

        // ---- known preamble symbols --------------------------------------------------------------------------------------------------
        private static readonly Complex[] PreRef = BuildPreRef();
        private static bool PreKnown(int k) => k < 288 || k >= 448;
        private static Complex[] BuildPreRef()
        {
            var cs = new[] { 0, 1, 3, 0, 1, 3, 1, 2, 0 };
            var r = new Complex[SegSyms];
            for (var k = 0; k < SegSyms; k++)
            {
                if (!PreKnown(k)) continue;
                var c = k < 288 ? cs[k / 32] : 0;
                var tri = Mil110aTables.ChannelPattern(c)[k % 32];
                r[k] = Complex.FromPolarCoordinates(1, Math.PI / 4 * ((tri + Mil110aTables.SyncScr[k % 32]) % 8));
            }
            return r;
        }
        private static readonly Complex[][] ChanRef = BuildChanRef();      // [channel symbol][32] scrambled
        private static Complex[][] BuildChanRef()
        {
            var r = new Complex[8][];
            for (var c = 0; c < 8; c++)
            {
                r[c] = new Complex[32]; var p = Mil110aTables.ChannelPattern(c);
                for (var k = 0; k < 32; k++) r[c][k] = Complex.FromPolarCoordinates(1, Math.PI / 4 * ((p[k] + Mil110aTables.SyncScr[k]) % 8));
            }
            return r;
        }
        private static readonly Complex[] DataScrC = BuildDataScrC();
        private static Complex[] BuildDataScrC()
        {
            var s = Mil110aTables.DataScr; var r = new Complex[160];
            for (var i = 0; i < 160; i++) r[i] = Complex.FromPolarCoordinates(1, Math.PI / 4 * s[i]);
            return r;
        }

        // ---- state -----------------------------------------------------------------------------------------------------------------
        private enum St { Search, Preamble, Data }
        private St _st = St.Search;
        private Baseband4Sps _bb = new();
        private long _lastSearch;
        private string _lastInfo = "";

        // preamble
                private int _seg;                       // next segment to read
        private double _w;                      // carrier, radians per symbol
        private readonly List<(int d1, int d2)> _dvotes = new();

        // data
        private long _dataBase; private int _per, _unk, _bps, _nb, _rep, _ncols, _fpb;
        private bool _long, _coded;
        private int _frame;                     // next frame to read
        private long _shift;
        private int _badRun;
        private double _mseAvg = 0.1;
        private readonly List<float> _blockLlr = new();
        private int _blockFrames;
        private int _blocks, _probeBadTotal, _probeTotal;
        private double _blockErr; private int _badBlocks;
        private SoftViterbi _vit = new();
        private readonly FramedText _framed = new();
        private readonly StringBuilder _hex = new(), _asc = new();
        private uint _shiftReg; private int _shiftBits; private bool _inMsg;
        private readonly List<byte> _bitsOut = new();
        private static readonly uint Eom = 0x4B65A5B2;

        public Mil110aDecoder() { Status(Loc.T("MIL-STD-188-110A: in ascolto…", "MIL-STD-188-110A: listening…")); }
        private void Status(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }
        private void Emit(string s) => Text?.Invoke(s);

        public void Feed(ReadOnlySpan<short> pcm)
        {
            _bb.Feed(pcm);
            Process();
        }

        private void Process()
        {
            switch (_st)
            {
                case St.Search:
                    if (_bb.End - _bb.Base < 4L * SegLen + 400) return;
                    if (_bb.End - _lastSearch < 9600) return;
                    _lastSearch = _bb.End;
                    if (TryAcquire()) { _st = St.Preamble; break; }
                    {
                        var keep = 9600L * 4; if (_bb.End - _bb.Base > keep + 8192) _bb.Trim(_bb.End - keep);
                        Status(Loc.T("MIL-STD-188-110A: nessun segnale", "MIL-STD-188-110A: no signal"));
                    }
                    return;
            }
            if (_st == St.Preamble) PreambleStep();
            if (_st == St.Data) DataStep(false);
        }

        // ---- equaliser ---------------------------------------------------------------------------------------------------------------
        private Complex Tap(long pos, int j, double w, long pref) => _bb[pos + Offs[j]] * Complex.FromPolarCoordinates(1, -w * ((pos - pref) / 4.0 + Offs[j] / 4.0));

        private static Complex[]? Solve(Complex[,] A, Complex[] b, int n)
        {
            var m = new Complex[n, n + 1];
            for (var i = 0; i < n; i++) { for (var j = 0; j < n; j++) m[i, j] = A[i, j]; m[i, n] = b[i]; }
            for (var c = 0; c < n; c++)
            {
                var piv = c; var pm = m[c, c].Magnitude;
                for (var r = c + 1; r < n; r++) if (m[r, c].Magnitude > pm) { pm = m[r, c].Magnitude; piv = r; }
                if (pm < 1e-18) return null;
                if (piv != c) for (var j = c; j <= n; j++) { var t = m[c, j]; m[c, j] = m[piv, j]; m[piv, j] = t; }
                for (var r = c + 1; r < n; r++) { var f = m[r, c] / m[c, c]; if (f == Complex.Zero) continue; for (var j = c; j <= n; j++) m[r, j] -= f * m[c, j]; }
            }
            var x = new Complex[n];
            for (var i = n - 1; i >= 0; i--) { Complex s = m[i, n]; for (var j = i + 1; j < n; j++) s -= m[i, j] * x[j]; x[i] = s / m[i, i]; }
            return x;
        }

        private readonly List<long> _trP = new(); private readonly List<Complex> _trW = new();

        /// <summary>Least-squares fit of the T taps on the training list; returns the relative error (1 = nothing explained).</summary>
        private double Fit(double w, long pref, out Complex[]? wv, List<bool>? keep = null)
        {
            var A = new Complex[T, T]; var bv = new Complex[T]; var u = new Complex[T]; var n = 0;
            for (var r = 0; r < _trP.Count; r++)
            {
                if (keep != null && !keep[r]) continue;
                for (var j = 0; j < T; j++) u[j] = Tap(_trP[r], j, w, pref);
                var want = _trW[r];
                for (var i = 0; i < T; i++) { var uc = Complex.Conjugate(u[i]); bv[i] += uc * want; for (var j = 0; j < T; j++) A[i, j] += uc * u[j]; }
                n++;
            }
            if (n < 2 * T) { wv = null; return 1e9; }
            double tr = 0; for (var i = 0; i < T; i++) tr += A[i, i].Real;
            for (var i = 0; i < T; i++) A[i, i] += 1e-3 * tr / T;
            wv = Solve(A, bv, T); if (wv == null) return 1e9;
            double e = 0, p = 0;
            for (var r = 0; r < _trP.Count; r++)
            {
                if (keep != null && !keep[r]) continue;
                Complex y = 0; for (var j = 0; j < T; j++) y += Tap(_trP[r], j, w, pref) * wv[j];
                var d = y - _trW[r]; e += d.Real * d.Real + d.Imaginary * d.Imaginary; p += 1;
            }
            return e / p;
        }

        private Complex Out(long pos, double w, long pref, Complex[] wv)
        {
            Complex y = 0; for (var j = 0; j < T; j++) y += Tap(pos, j, w, pref) * wv[j];
            return y;
        }

        // ---- acquisition ---------------------------------------------------------------------------------------------------------------
        private double Coherence(long p)
        {
            Complex s1 = 0, prev = default; double s2 = 0, pa = 0;
            // the known symbols 0..287 of one segment
            for (var k = 0; k < 288; k++)
            {
                var v = _bb[p + k * 4] * Complex.Conjugate(PreRef[k]);
                if (k > 0) { s1 += v * Complex.Conjugate(prev); s2 += v.Magnitude * pa; }
                prev = v; pa = v.Magnitude;
            }
            return s1.Magnitude / (s2 + 1e-12);
        }

        private bool TryAcquire()
        {
            long lo = _bb.Base + 10, hi = _bb.End - 3L * SegLen - 20;
            if (hi <= lo + 4) return false;
            var n = (int)(hi + 2L * SegLen - lo + 2);
            var s1 = new double[n + 1];
            for (var i = 0; i < s1.Length; i += 2) { var p = lo + i; if (p + 288 * 4 + 10 >= _bb.End) break; s1[i] = Coherence(p); }
            double best = 0; long bp = -1;
            for (long p = lo; p < hi; p += 2)
            {
                var i = (int)(p - lo);
                var sc = s1[i] + s1[i + SegLen] + s1[i + 2 * SegLen];       // SegLen is even, so the stride-2 grid lines up
                if (sc > best) { best = sc; bp = p; }
            }
            if (bp < 0 || best / 3 < 0.35) return false;
            // refine by one sample either side
            long bq = bp; double bs = best;
            foreach (var dq in new[] { -1L, 1L })
            {
                var q = bp + dq; if (q < lo || q >= hi) continue;
                var sc = Coherence(q) + Coherence(q + SegLen) + Coherence(q + 2 * SegLen);
                if (sc > bs) { bs = sc; bq = q; }
            }
            // carrier estimate from the lag-1 products over the three segments (biased by the channel's ISI), then a wide least-squares scan
            Complex acc = 0;
            for (var sg = 0; sg < 3; sg++)
            {
                Complex prev = default;
                for (var k = 0; k < 288; k++) { var v = _bb[bq + sg * SegLen + k * 4] * Complex.Conjugate(PreRef[k]); if (k > 0) acc += v * Complex.Conjugate(prev); prev = v; }
            }
            var w0 = Math.Atan2(acc.Imaginary, acc.Real);
            // one segment at a time: the phase and the equaliser are fitted on each segment separately
            BuildPreSeg(bq + SegLen);
            var pref = bq + SegLen + 240 * 4;
            double bestW = w0, bestE = 1e9; Complex[]? bestWv = null;
            for (var ww = w0 - 0.06; ww <= w0 + 0.0601; ww += 0.002) { var e = Fit(ww, pref, out var wv); if (e < bestE) { bestE = e; bestW = ww; bestWv = wv; } }
            var cw = bestW;
            for (var ww = cw - 0.002; ww <= cw + 0.0021; ww += 0.0004) { var e = Fit(ww, pref, out var wv); if (e < bestE) { bestE = e; bestW = ww; bestWv = wv; } }
            Trace?.Invoke($"acquire: coherence {bs / 3:0.00}, fit error {bestE:0.000}, carrier {bestW * 2400 / (2 * Math.PI):0.0} Hz (lag-1 {w0 * 2400 / (2 * Math.PI):0.0}), at {bq}");
            if (bestWv == null || bestE > 0.75) return false;
            _segNext = bq; _seg = 0; _segFail = 0; _drift = 0; _w = bestW; _dvotes.Clear();
            _preEq = bestWv; _prePref = pref;
            _blocks = 0; _probeBadTotal = 0; _probeTotal = 0;
            Emit(string.Format("\n[{0:HH:mm:ss}] MIL-STD-188-110A {1}\n", DateTime.UtcNow, Loc.T("preambolo agganciato", "preamble found")));
            return true;
        }

        private long _segNext; private int _segFail; private double _drift;
        private Complex[]? _preEq; private long _prePref;

        private void BuildPreSeg(long segStart)
        {
            _trP.Clear(); _trW.Clear();
            for (var k = 0; k < SegSyms; k++) if (PreKnown(k)) { _trP.Add(segStart + k * 4); _trW.Add(PreRef[k]); }
        }

        private int Detect(long segStart, int sym, double w, long pref, Complex[] wv, out double mag)
        {
            // the channel symbol (0..7) of the 32-symbol group `sym` of a preamble segment
            var bestC = 0; double bestS = -1;
            for (var c = 0; c < 8; c++)
            {
                Complex a = 0;
                for (var k = 0; k < 32; k++) a += Out(segStart + (sym * 32 + k) * 4L, w, pref, wv) * Complex.Conjugate(ChanRef[c][k]);
                if (a.Magnitude > bestS) { bestS = a.Magnitude; bestC = c; }
            }
            mag = bestS / 32;
            return bestC;
        }

        private void PreambleStep()
        {
            while (true)
            {
                // where the segment should start (the clock of the sender is not the one of the sound card: it drifts), refined by the correlation
                var expect = _segNext + (_seg == 0 ? 0 : (long)Math.Round(_drift));
                if (expect + SegLen + 60 > _bb.End) { if (_seg > 40) ResetToSearch(false); return; }
                var segStart = expect;
                if (_seg > 0)
                {
                    double bc = 0; long bs = expect;
                    for (var d = -6; d <= 6; d++) { var c = Coherence(expect + d); if (c > bc) { bc = c; bs = expect + d; } }
                    if (bc > 0.35) segStart = bs;
                    if (_seg > 1 && bc > 0.35) _drift = 0.7 * _drift + 0.3 * (segStart - _segNext);       // samples gained per segment
                }
                var wv = _preEq!; var pref = _prePref; var w = _w;
                BuildPreSeg(segStart);
                pref = segStart + 240 * 4;
                double bestE = 1e9; Complex[]? bw = null; var bestW = w;
                for (var ww = w - 0.01; ww <= w + 0.0101; ww += 0.0005) { var e = Fit(ww, pref, out var v); if (e < bestE) { bestE = e; bw = v; bestW = ww; } }
                _segNext = segStart + SegLen;
                if (bw == null || bestE > 0.85)
                {
                    Trace?.Invoke($"preamble segment {_seg}: fit error {bestE:0.00}, skipped");
                    _seg++;
                    if (++_segFail >= 3 || _seg > 45) { ResetToSearch(true); return; }
                    continue;
                }
                _segFail = 0;
                wv = bw; w = bestW; _w = w; _preEq = wv; _prePref = pref;
                var d1 = Detect(segStart, 9, w, pref, wv, out _); var d2 = Detect(segStart, 10, w, pref, wv, out _);
                var c1 = Detect(segStart, 11, w, pref, wv, out _); var c2 = Detect(segStart, 12, w, pref, wv, out _); var c3 = Detect(segStart, 13, w, pref, wv, out _);
                Trace?.Invoke($"preamble segment {_seg}: D1 {d1} D2 {d2} count {c1}{c2}{c3} (fit {bestE:0.00}, drift {_drift:0.0})");
                _dvotes.Add((d1, d2));
                _seg++;
                if (c1 == 4 && c2 == 4 && c3 == 4)
                {
                    // data starts right after this segment
                    var votes = new Dictionary<(int, int), int>();
                    foreach (var v in _dvotes) votes[v] = votes.GetValueOrDefault(v) + 1;
                    (int, int) best = (0, 0); var bn = 0; foreach (var kv in votes) if (kv.Value > bn) { bn = kv.Value; best = kv.Key; }
                    StartData(segStart + SegLen, best.Item1, best.Item2, _seg);
                    return;
                }
            }
        }

        private void ResetToSearch(bool announce)
        {
            if (announce) Emit(string.Format("[{0:HH:mm:ss}] MIL-STD-188-110A {1}\n", DateTime.UtcNow, Loc.T("segnale perso", "signal lost")));
            _st = St.Search; _bb = new Baseband4Sps(); _lastSearch = 0; _preEq = null;
            Status(Loc.T("MIL-STD-188-110A: nessun segnale", "MIL-STD-188-110A: no signal"));
        }

        // ---- data phase -------------------------------------------------------------------------------------------------------------------
        private void StartData(long dataBase, int d1, int d2, int segments)
        {
            if (!Mil110aTables.Designation(d1, d2, out var bps, out var longIl))
            {
                Emit(string.Format("[{0:HH:mm:ss}] MIL-STD-188-110A D1={1} D2={2}: {3}\n", DateTime.UtcNow, d1, d2, Loc.T("modo non previsto dalla norma", "mode not defined in the standard")));
                ResetToSearch(false); return;
            }
            _bps = bps; _long = longIl;
            var kind = bps == -2400 ? Loc.T("voce digitale 2400 bit/s (non decodificata)", "digital voice 2400 bit/s (not decoded)") : $"{bps} bit/s {(longIl ? Loc.T("interleaver lungo", "long interleaver") : Loc.T("interleaver corto", "short interleaver"))} ({segments} {Loc.T("segmenti di preambolo", "preamble segments")})";
            Emit(string.Format("[{0:HH:mm:ss}] MIL-STD-188-110A {1}\n", DateTime.UtcNow, kind));
            if (bps == -2400 || bps == 75)
            {
                if (bps == 75) Emit(Loc.T("  (75 bit/s: serie ortogonali, non ancora implementato)\n", "  (75 bit/s: orthogonal sets, not implemented yet)\n"));
                Status($"MIL-STD-188-110A · {(bps == 75 ? "75" : "2400 voice")} · " + Loc.T("non decodificato", "not decoded"));
                // wait for the transmission to end, then listen again
                _st = St.Search; _bb = new Baseband4Sps(); _lastSearch = _bb.End + 9600L * 8; return;
            }
            _per = bps >= 2400 ? 48 : 40; _unk = bps >= 2400 ? 32 : 20;
            _nb = bps switch { 2400 or 4800 => 3, 1200 => 2, _ => 1 };
            _rep = bps == 300 ? 2 : bps == 150 ? 4 : 1;
            _coded = bps != 4800;
            var blockSyms = longIl ? 11520 : 1440; _fpb = blockSyms / _per;
            var bitsPerBlock = _fpb * _unk * _nb; _ncols = bitsPerBlock / 40;
            _dataBase = dataBase; _frame = 0; _shift = 0; _badRun = 0; _mseAvg = 0.1;
            _blockLlr.Clear(); _blockFrames = 0; _badBlocks = 0; _vit = new SoftViterbi(); _hex.Clear(); _asc.Clear(); _shiftBits = 0; _inMsg = false; _bitsOut.Clear();
            _st = St.Data;
        }

        private static readonly Complex[][] Pts = BuildPts();
        private static Complex[][] BuildPts()
        {
            var r = new Complex[4][];
            r[1] = new[] { Complex.FromPolarCoordinates(1, 0), Complex.FromPolarCoordinates(1, Math.PI) };
            r[2] = new Complex[4]; for (var b = 0; b < 4; b++) r[2][b] = Complex.FromPolarCoordinates(1, Math.PI / 4 * Mil110aTables.Mgd2[b]);
            r[3] = new Complex[8]; for (var b = 0; b < 8; b++) r[3][b] = Complex.FromPolarCoordinates(1, Math.PI / 4 * Mil110aTables.Mgd3[b]);
            return r;
        }

        private long SymPos(int abs) => _dataBase + 4L * abs + _shift;

        private void DataStep(bool flush)
        {
            while (true)
            {
                // the window needs the probes up to FrameWin frames ahead (or whatever exists when flushing)
                var lastNeeded = SymPos((_frame + FrameWin + 1) * _per) + 12;
                if (lastNeeded >= _bb.End && !flush) return;
                if (SymPos(_frame * _per + _per) + 12 >= _bb.End) return;
                if (!ReadFrame(_frame)) { ResetData(true); return; }
                _frame++;
                var keep = SymPos(Math.Max(0, _frame - FrameWin - 2) * _per) - 64;
                if (keep - _bb.Base > 20000) _bb.Trim(keep);
            }
        }

        private bool ReadFrame(int f)
        {
            // training set: the probes of the frames f-FrameWin .. f+FrameWin
            _trP.Clear(); _trW.Clear();
            for (var ff = Math.Max(0, f - FrameWin); ff <= f + FrameWin; ff++)
            {
                if (SymPos(ff * _per + _per) + 12 >= _bb.End) break;
                for (var s = _unk; s < _per; s++) { var a = ff * _per + s; _trP.Add(SymPos(a)); _trW.Add(DataScrC[a % 160]); }
            }
            if (_trP.Count < 2 * T) return true;
            var pref = SymPos(f * _per + _per / 2);
            double bestE = 1e9; Complex[]? bw = null; var bestW = _w;
            for (var ww = _w - 0.003; ww <= _w + 0.0031; ww += 0.001) { var e = Fit(ww, pref, out var v); if (e < bestE) { bestE = e; bw = v; bestW = ww; } }
            if (bw == null) return true;
            // drop outliers (the two known D1/D2 patterns at the interleaver boundaries, hits) and fit again
            var keepL = new List<bool>(_trP.Count); var nOut = 0;
            for (var r = 0; r < _trP.Count; r++) { var ok = (Out(_trP[r], bestW, pref, bw) - _trW[r]).Magnitude < 0.7; keepL.Add(ok); if (!ok) nOut++; }
            if (nOut > 0) { var e = Fit(bestW, pref, out var v2, keepL); if (v2 != null) { bw = v2; bestE = e; } }
            _w = bestW;
            // timing: keep the main tap of the equaliser in the middle
            double sw = 0, sc = 0; for (var j = 0; j < T; j++) { var m = bw[j].Real * bw[j].Real + bw[j].Imaginary * bw[j].Imaginary; sw += m; sc += m * Offs[j]; }
            var cen = sc / Math.Max(sw, 1e-12);
            if (cen >= 1.2) _shift++; else if (cen <= -1.2) _shift--;

            var sigma2 = Math.Max(bestE, 0.02);
            _mseAvg = 0.9 * _mseAvg + 0.1 * bestE;
            // probe symbols of this frame: how many disagree
            var bad = 0;
            for (var s = _unk; s < _per; s++) { var a = f * _per + s; if ((Out(SymPos(a), bestW, pref, bw) - DataScrC[a % 160]).Magnitude > 0.7) bad++; }
            _probeTotal += _per - _unk; _probeBadTotal += bad;
            Trace?.Invoke($"frame {f}: fit {bestE:0.000} carrier {bestW * 2400 / (2 * Math.PI):0.0} Hz tapcentre {cen:0.0} probes bad {bad}/{_per - _unk}");

            // unknown symbols -> soft bits
            var pts = Pts[_nb]; var nPts = pts.Length;
            for (var s = 0; s < _unk; s++)
            {
                var a = f * _per + s;
                var y = Out(SymPos(a), bestW, pref, bw) * Complex.Conjugate(DataScrC[a % 160]);
                for (var q = _nb - 1; q >= 0; q--)
                {
                    double d0 = double.MaxValue, d1 = double.MaxValue;
                    for (var b = 0; b < nPts; b++)
                    {
                        var d = y - pts[b]; var dd = d.Real * d.Real + d.Imaginary * d.Imaginary;
                        if (((b >> q) & 1) == 0) { if (dd < d0) d0 = dd; } else if (dd < d1) d1 = dd;
                    }
                    _blockLlr.Add((float)((d1 - d0) / sigma2));
                }
            }
            _blockFrames++;
            if (_blockFrames == _fpb) { BlockDone(); _blockFrames = 0; _blockLlr.Clear(); }

            // signal gone: the error stays high
            if (_mseAvg > 0.45) _badRun++; else _badRun = 0;
            Status(string.Format(CultureInfo.InvariantCulture, "MIL-STD-188-110A · {0} bit/s {1} · {2:0.0} Hz · {3:0} dB · {4} {5}{6}",
                _bps, _long ? Loc.T("lungo", "long") : Loc.T("corto", "short"), bestW * 2400 / (2 * Math.PI), -10 * Math.Log10(Math.Max(bestE, 1e-4)), _blocks, Loc.T("blocchi", "blocks"),
                _blocks > 0 && _coded ? string.Format(CultureInfo.InvariantCulture, " · {0}: {1:0.0} %", Loc.T("disaccordo FEC", "FEC disagreement"), _blockErr * 100) : ""));
            return _badRun < 12 && _badBlocks < 4;
        }

        private void ResetData(bool lost)
        {
            DrainViterbi(true);
            FlushLine();
            if (lost) Emit(string.Format("[{0:HH:mm:ss}] MIL-STD-188-110A {1}\n", DateTime.UtcNow, Loc.T("segnale perso", "signal lost")));
            _st = St.Search; _bb = new Baseband4Sps(); _lastSearch = 0; _preEq = null;
            Status(Loc.T("MIL-STD-188-110A: nessun segnale", "MIL-STD-188-110A: no signal"));
        }

        // ---- block: deinterleave, decode ------------------------------------------------------------------------------------------------
        private void BlockDone()
        {
            _blocks++;
            var n = _blockLlr.Count;
            if (!_coded)
            {
                for (var i = 0; i < n; i++) Bit((byte)(_blockLlr[i] > 0 ? 0 : 1));
                return;
            }
            if (n != 40 * _ncols) return;
            var de = new float[n];
            for (var i = 0; i < n; i++)
            {
                var k = i / 40; var r = i % 40;
                var c = ((k - 17 * r) % _ncols + _ncols) % _ncols;
                de[c * 40 + (9 * r) % 40] = _blockLlr[i];
            }
            var g = 2 * _rep;
            var cost0 = _vit.Total; double sumAbs = 0; foreach (var v in de) sumAbs += Math.Abs(v);
            for (var i = 0; i + g <= n; i += g)
            {
                float a = 0, b = 0;
                for (var q = 0; q < _rep; q++) { a += de[i + 2 * q]; b += de[i + 2 * q + 1]; }
                _vit.Step(a, b);
            }
            DrainViterbi(false);
            _blockErr = (_vit.Total - cost0) / Math.Max(sumAbs, 1e-9);
            if (_blockErr > 0.2) _badBlocks++; else _badBlocks = 0;
            Trace?.Invoke($"block {_blocks}: disagreement {_blockErr:0.000} (0 = clean, about 0.3 = noise)");
        }

        private void DrainViterbi(bool all) => _vit.Drain(all, Bit);

        // ---- decoded bits -> text ----------------------------------------------------------------------------------------------------------
        private void Bit(byte bit)
        {
            _shiftReg = (_shiftReg << 1) | bit; if (_shiftBits < 32) _shiftBits++;
            _bitsOut.Add(bit);
            _framed.Add(bit, c => { if (!_framed.WasActive) FlushLine(); Emit(c); });
            if (_bitsOut.Count == 8) { var v = 0; foreach (var x in _bitsOut) v = (v << 1) | x; Raw((byte)v); _bitsOut.Clear(); }
            if (_shiftBits < 32) return;
            if (System.Numerics.BitOperations.PopCount(_shiftReg ^ Eom) <= 2) { FlushLine(); Emit("[EOM]\n"); _bitsOut.Clear(); _shiftBits = 0; }
        }
        private void Raw(byte v)
        {
            _hex.Append(v.ToString("X2")).Append(' ');
            _asc.Append(v >= 32 && v < 127 ? (char)v : '.');
            if (_asc.Length >= 64) FlushLine();
        }
        private void FlushLine()
        {
            if (_asc.Length == 0) return;
            if (_framed.Active) { _hex.Clear(); _asc.Clear(); return; }
            Emit(_asc + "\n"); _hex.Clear(); _asc.Clear();                 // only the characters, never a hex dump
        }
    }

    /// <summary>Soft-decision Viterbi decoder for the rate 1/2, K=7 code (same polynomials as STANAG 4285).</summary>
    internal sealed class SoftViterbi
    {
        private const int Mask1 = 0x6D, Mask2 = 0x4F;       // newest bit in position 0
        private static readonly byte[,] Out0 = BuildOut(0), Out1 = BuildOut(1);
        private static byte[,] BuildOut(int which)
        {
            var t = new byte[64, 2];
            for (var ns = 0; ns < 64; ns++)
            {
                var p = (ns >> 1) | (which << 5); var reg = (p << 1) | (ns & 1);
                t[ns, 0] = (byte)(System.Numerics.BitOperations.PopCount((uint)(reg & Mask1)) & 1);
                t[ns, 1] = (byte)(System.Numerics.BitOperations.PopCount((uint)(reg & Mask2)) & 1);
            }
            return t;
        }

        private const int Depth = 70;
        private float[] _pm = new float[64], _nw = new float[64];
        private readonly List<byte[]> _bp = new();
        /// <summary>Sum of the costs shaved off at every step: the total cost of the best path so far.</summary>
        public double Total { get; private set; }

        /// <summary>One trellis step; the two inputs are log-likelihood ratios, positive = the bit is more likely 0.</summary>
        public void Step(float l0, float l1)
        {
            // cost of hypothesising bit b: the confidence against it
            float a0 = Math.Max(-l0, 0), a1 = Math.Max(l0, 0), b0 = Math.Max(-l1, 0), b1 = Math.Max(l1, 0);
            var dec = new byte[64];
            for (var ns = 0; ns < 64; ns++)
            {
                var p0 = ns >> 1; var p1 = p0 | 32;
                var m0 = _pm[p0] + (Out0[ns, 0] == 0 ? a0 : a1) + (Out0[ns, 1] == 0 ? b0 : b1);
                var m1 = _pm[p1] + (Out1[ns, 0] == 0 ? a0 : a1) + (Out1[ns, 1] == 0 ? b0 : b1);
                if (m1 < m0) { _nw[ns] = m1; dec[ns] = 1; } else { _nw[ns] = m0; dec[ns] = 0; }
            }
            var min = float.MaxValue; foreach (var v in _nw) min = Math.Min(min, v);
            Total += min;
            for (var i = 0; i < 64; i++) _nw[i] -= min;
            (_pm, _nw) = (_nw, _pm);
            _bp.Add(dec);
        }

        public void Drain(bool all, Action<byte> bit)
        {
            var n = _bp.Count;
            if (n == 0 || (!all && n <= Depth)) return;
            var s = 0; var bestM = float.MaxValue;
            for (var i = 0; i < 64; i++) if (_pm[i] < bestM) { bestM = _pm[i]; s = i; }
            var bits = new byte[n];
            for (var i = n - 1; i >= 0; i--) { bits[i] = (byte)(s & 1); s = (s >> 1) | (_bp[i][s] != 0 ? 32 : 0); }
            var final = all ? n : n - Depth;
            for (var i = 0; i < final; i++) bit(bits[i]);
            _bp.RemoveRange(0, final);
        }
    }
}
