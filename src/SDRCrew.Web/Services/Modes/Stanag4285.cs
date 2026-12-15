using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// STANAG 4285 (NATO single-tone HF modem, 2400 baud PSK on an 1800 Hz sub-carrier) receiver.
    ///
    /// Everything on the air side is derived from the published description of the waveform and then checked against real recordings:
    /// frames of 256 symbols = 80 sync symbols (BPSK, the 31-long m-sequence x^5+x^2+1 repeated), then 4 blocks of 32 data symbols
    /// separated by 3 blocks of 16 known "probe" symbols; data and probes are scrambled with a 9-bit LFSR (x^9+x^4+1, all ones at the
    /// start of every frame, 3 bits per symbol). The receiver finds the frame timing from the sync sequence, tracks timing and carrier
    /// frame by frame, trains a fractionally spaced least-squares equaliser on the 128 known symbols of every frame (sync + probes) and
    /// reads the 128 data symbols.
    ///
    /// What it gives: lock, signal quality, the modulation in use (BPSK / QPSK / 8PSK) and the received bit stream as hex. Coded modes
    /// (convolutional code + interleaver) are searched with <see cref="StanagFec"/>; much real traffic is also encrypted, so readable
    /// text is the exception.
    /// </summary>
    public sealed class Stanag4285Decoder : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate;
        private const int Sps = 4;                          // samples per symbol after resampling to 9600 Hz
        private const int FrameSyms = 256;
        private const int FrameLen = FrameSyms * Sps;       // 1024 samples
        private const double Fc = 1800.0;
        private static readonly int[] TapOffsets = { -8, -6, -4, -2, 0, 2, 4, 6, 8 };

        // ---- known sequences ----------------------------------------------------------------------------------------------------
        private static readonly double[] Sync = BuildSync();
        private static readonly Complex[] ScrSym = BuildScrambler();
        private static readonly int[] ScrIndex = BuildScrIndex();
        private static readonly int[] TrainPos = BuildTrainPos();
        private static readonly int[] DataPos = BuildDataPos();
        private static readonly Complex[] TrainSym = BuildTrainSym();

        private static double[] BuildSync()
        {
            // x^5 + x^2 + 1: s[n+5] = s[n] ^ s[n+2], start 0,1,0,1,1; bit 0 -> +1, bit 1 -> -1 (symbol 0 / symbol 4)
            var s = new int[80 + 5]; s[0] = 0; s[1] = 1; s[2] = 0; s[3] = 1; s[4] = 1;
            for (var i = 5; i < s.Length; i++) s[i] = s[i - 5] ^ s[i - 3];
            var r = new double[80]; for (var i = 0; i < 80; i++) r[i] = s[i] == 0 ? 1 : -1;
            return r;
        }

        private static int[] ScramblerNumbers()
        {
            // 9-bit LFSR, s[n+9] = s[n] ^ s[n+4], initially all ones; each symbol takes 3 consecutive output bits, first bit = weight 1
            var b = new List<int>(); for (var i = 0; i < 9; i++) b.Add(1);
            while (b.Count < 176 * 3 + 9) b.Add(b[b.Count - 9] ^ b[b.Count - 5]);
            var n = new int[176]; for (var k = 0; k < 176; k++) n[k] = b[3 * k] + 2 * b[3 * k + 1] + 4 * b[3 * k + 2];
            return n;
        }
        private static Complex[] BuildScrambler() { var n = ScramblerNumbers(); var c = new Complex[176]; for (var k = 0; k < 176; k++) c[k] = Complex.FromPolarCoordinates(1, Math.PI / 4 * n[k]); return c; }
        public static int[] ScramblerSymbolNumbers => ScramblerNumbers();

        private static int[] BuildScrIndex()
        {
            var r = new int[FrameSyms]; for (var i = 0; i < 80; i++) r[i] = -1;
            var k = 0;
            foreach (var (a, b) in new[] { (80, 112), (112, 128), (128, 160), (160, 176), (176, 208), (208, 224), (224, 256) }) for (var i = a; i < b; i++) r[i] = k++;
            return r;
        }
        private static int[] BuildTrainPos()
        {
            var l = new List<int>(); for (var i = 0; i < 80; i++) l.Add(i);
            foreach (var (a, b) in new[] { (112, 128), (160, 176), (208, 224) }) for (var i = a; i < b; i++) l.Add(i);
            return l.ToArray();
        }
        private static int[] BuildDataPos()
        {
            var l = new List<int>();
            foreach (var (a, b) in new[] { (80, 112), (128, 160), (176, 208), (224, 256) }) for (var i = a; i < b; i++) l.Add(i);
            return l.ToArray();
        }
        private static Complex[] BuildTrainSym()
        {
            var t = new Complex[TrainPos.Length];
            for (var i = 0; i < t.Length; i++) t[i] = TrainPos[i] < 80 ? new Complex(Sync[TrainPos[i]], 0) : ScrSym[ScrIndex[TrainPos[i]]];
            return t;
        }

        // ---- front end: mix, low-pass, resample 8000 -> 9600 Hz --------------------------------------------------------------------
        private static readonly double[] Lpf = DesignLowPass(101, 1800.0 / Fs);
        private readonly Complex[] _fir = new Complex[Lpf.Length];
        private int _firPos;
        private double _mixPhase;
        private readonly List<Complex> _y = new();         // low-passed samples at 8 kHz
        private long _yBase;                               // absolute index of _y[0]
        private double _nextPos = 2;                           // position (in 8 kHz samples, absolute) of the next 9600 Hz sample
        private readonly List<Complex> _z = new();         // 9600 Hz complex baseband
        private long _zBase;

        private static double[] DesignLowPass(int n, double fc)
        {
            var h = new double[n]; var m = (n - 1) / 2.0; double sum = 0;
            for (var i = 0; i < n; i++)
            {
                var x = i - m;
                var s = Math.Abs(x) < 1e-9 ? 2 * fc : Math.Sin(2 * Math.PI * fc * x) / (Math.PI * x);
                h[i] = s * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (n - 1)));
                sum += h[i];
            }
            for (var i = 0; i < n; i++) h[i] /= sum;
            return h;
        }

        // ---- state --------------------------------------------------------------------------------------------------------------------
        public event Action<string>? Text;
        public event Action<string>? Info;

        private enum St { Search, Track }
        private St _st = St.Search;
        private long _t;                                   // absolute 9600 Hz index of the sync start of the next frame
        private double _w;                                 // carrier offset, radians per symbol
        private int _bad;
        private long _lastSearch;
        private int _frames, _goodFrames;
        private double _mseAvg = 0.5;
        private string _lastInfo = "";
        private int _modKind = -1;                         // 1 = BPSK, 2 = QPSK, 3 = 8PSK
        private readonly List<byte> _bitBuf = new();
        private readonly StringBuilder _line = new();
        private int _zeroFrames;
        private double _oddAvg, _midAvg; private int _kindCandidate, _kindRun;
        private readonly StanagFec _fec = new();
        private readonly List<byte> _hold = new();          // raw bits kept back while the FEC search is running

        public Stanag4285Decoder() { Say(Loc.T("STANAG 4285: in ascolto…", "STANAG 4285: listening…")); }

        private void Status(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }
        private void Say(string s) => Status(s);

        // ---- audio in ---------------------------------------------------------------------------------------------------------------------
        public void Feed(ReadOnlySpan<short> pcm)
        {
            foreach (var s in pcm)
            {
                _mixPhase += 2 * Math.PI * Fc / Fs; if (_mixPhase > 2 * Math.PI) _mixPhase -= 2 * Math.PI;
                _fir[_firPos] = new Complex(s * Math.Cos(_mixPhase), -s * Math.Sin(_mixPhase));
                _firPos = (_firPos + 1) % Lpf.Length;
                double re = 0, im = 0;
                for (var i = 0; i < Lpf.Length; i++) { var c = _fir[(_firPos + i) % Lpf.Length]; re += c.Real * Lpf[i]; im += c.Imaginary * Lpf[i]; }
                _y.Add(new Complex(re, im));
                Resample();
            }
            Process();
        }

        private void Resample()
        {
            // Catmull-Rom cubic interpolation of the 8 kHz samples onto a 9600 Hz grid
            while (true)
            {
                var i0 = (long)Math.Floor(_nextPos);
                if (i0 + 2 >= _yBase + _y.Count) return;
                var mu = _nextPos - i0;
                Complex p0 = _y[(int)(i0 - 1 - _yBase)], p1 = _y[(int)(i0 - _yBase)], p2 = _y[(int)(i0 + 1 - _yBase)], p3 = _y[(int)(i0 + 2 - _yBase)];
                var a = -0.5 * p0 + 1.5 * p1 - 1.5 * p2 + 0.5 * p3;
                var b = p0 - 2.5 * p1 + 2 * p2 - 0.5 * p3;
                var c = -0.5 * p0 + 0.5 * p2;
                _z.Add(((a * mu + b) * mu + c) * mu + p1);
                _nextPos += Fs / 9600.0;
                if (_y.Count > 4096 && i0 - _yBase > 2048) { var drop = (int)(i0 - _yBase) - 2; _y.RemoveRange(0, drop); _yBase += drop; }
            }
        }

        private Complex Z(long abs) => _z[(int)(abs - _zBase)];

        private void Process()
        {
            if (_st == St.Search)
            {
                // wait for ~10 frames, then look for the sync pattern once a second
                if (_z.Count < FrameLen * 12) return;
                var endAbs = _zBase + _z.Count;
                if (endAbs - _lastSearch < 9600) return;
                _lastSearch = endAbs;
                if (TryAcquire())
                {
                    _st = St.Track; _bad = 0; _frames = 0; _goodFrames = 0; _mseAvg = 0.1; _modKind = -1; _bitBuf.Clear(); _zeroFrames = 0;
                    Emit(string.Format("\n[{0:HH:mm:ss}] STANAG 4285 {1}\n", DateTime.UtcNow, Loc.T("agganciato", "locked")));
                }
                else
                {
                    // keep the last 12 seconds only
                    var keep = 9600 * 12; if (_z.Count > keep * 2) { var drop = _z.Count - keep; _z.RemoveRange(0, drop); _zBase += drop; }
                    Status(Loc.T("STANAG 4285: nessun segnale", "STANAG 4285: no signal"));
                }
                return;
            }
            while (_t + FrameLen + 16 < _zBase + _z.Count) TrackFrame();
            var cut = _t - 64 - _zBase; if (cut > 20000) { _z.RemoveRange(0, (int)cut); _zBase += cut; }
        }

        // ---- acquisition ------------------------------------------------------------------------------------------------------------
        private bool TryAcquire()
        {
            var nf = 8;
            var start = _zBase; var avail = _z.Count;
            if (avail < FrameLen * (nf + 2)) return false;
            // coherence of the sync-removed preamble, per sample offset in a frame (insensitive to carrier offset and phase)
            double best = 0; var bo = 0;
            var y = new Complex[80];
            for (var o = 0; o < FrameLen; o++)
            {
                double sc = 0;
                for (var f = 0; f < nf; f++)
                {
                    var b = o + f * FrameLen;
                    Complex s1 = 0; double s2 = 0; Complex prev = default; double pa = 0;
                    for (var k = 0; k < 80; k++)
                    {
                        var v = _z[b + k * Sps] * Sync[k];
                        if (k > 0) { s1 += v * Complex.Conjugate(prev); s2 += v.Magnitude * pa; }
                        prev = v; pa = v.Magnitude;
                    }
                    sc += s1.Magnitude / (s2 + 1e-9);
                }
                if (sc > best) { best = sc; bo = o; }
            }
            if (best / nf < 0.45) return false;
            // coarse carrier from the same differential sum, then refine with the equaliser's fit error
            var ws = new List<double>();
            for (var f = 0; f < nf; f++)
            {
                var b = bo + f * FrameLen; Complex s1 = 0; Complex prev = default;
                for (var k = 0; k < 80; k++) { var v = _z[b + k * Sps] * Sync[k]; if (k > 0) s1 += v * Complex.Conjugate(prev); prev = v; }
                ws.Add(Math.Atan2(s1.Imaginary, s1.Real));
            }
            ws.Sort(); var wi = ws[ws.Count / 2];
            double bestW = wi, bestM = double.MaxValue;
            for (var w = wi - 0.08; w <= wi + 0.08; w += 0.004) { var m = AvgFit(bo, w, nf - 2); if (m < bestM) { bestM = m; bestW = w; } }
            var w0 = bestW;
            for (var w = w0 - 0.004; w <= w0 + 0.004; w += 0.001) { var m = AvgFit(bo, w, nf - 2); if (m < bestM) { bestM = m; bestW = w; } }
            if (bestM > 0.3) return false;
            _w = bestW; _t = _zBase + bo + FrameLen;       // start with the second frame of the window (all of them are tracked from here)
            _t = _zBase + bo;
            while (_t < _zBase + 4 * FrameLen) _t += FrameLen;   // skip the very first frames (filter start-up)
            return true;
        }

        private double AvgFit(int offset, double w, int frames)
        {
            double sum = 0; var n = 0;
            for (var f = 1; f <= frames; f++)
            {
                var r = Fit(_zBase + offset + (long)f * FrameLen, w, out _);
                if (double.IsNaN(r)) continue; sum += r; n++;
            }
            return n == 0 ? double.MaxValue : sum / n;
        }

        // ---- one frame: equaliser trained on the known symbols -------------------------------------------------------------------
        private readonly Complex[,] _u = new Complex[FrameSyms, TapOffsets.Length];

        /// <summary>Fits the equaliser on the frame whose sync starts at absolute sample <paramref name="t"/>; returns the training error (mean square).</summary>
        private double Fit(long t, double w, out Complex[]? outSyms)
        {
            outSyms = null;
            var first = t + TapOffsets[0]; var last = t + (FrameSyms - 1) * Sps + TapOffsets[^1];
            if (first < _zBase || last >= _zBase + _z.Count) return double.NaN;
            var T = TapOffsets.Length;
            // derotate by the carrier offset (phase referenced to the frame start)
            for (var k = 0; k < FrameSyms; k++)
                for (var j = 0; j < T; j++)
                {
                    var idx = t + k * Sps + TapOffsets[j];
                    var rot = Complex.FromPolarCoordinates(1, -w * (idx - t) / Sps);
                    _u[k, j] = Z(idx) * rot;
                }
            // reference phase from the sync section on the centre tap
            Complex acc = 0; var mid = T / 2;
            for (var i = 0; i < 80; i++) acc += _u[i, mid] * Sync[i];
            var ph = Complex.Conjugate(acc / (acc.Magnitude + 1e-12));
            // normal equations (A^H A + lambda I) w = A^H d over the training rows
            var A = new Complex[T, T]; var bv = new Complex[T];
            for (var r = 0; r < TrainPos.Length; r++)
            {
                var p = TrainPos[r]; var d = TrainSym[r];
                for (var i = 0; i < T; i++)
                {
                    var ui = _u[p, i] * ph; var uc = Complex.Conjugate(ui);
                    bv[i] += uc * d;
                    for (var j = 0; j < T; j++) A[i, j] += uc * (_u[p, j] * ph);
                }
            }
            double tr = 0; for (var i = 0; i < T; i++) tr += A[i, i].Real;
            var lam = 1e-2 * tr / T + 1e-12;
            for (var i = 0; i < T; i++) A[i, i] += lam;
            var wv = SolveHermitian(A, bv, T);
            if (wv == null) return double.NaN;
            var y = new Complex[FrameSyms];
            for (var k = 0; k < FrameSyms; k++) { Complex s = 0; for (var j = 0; j < T; j++) s += _u[k, j] * ph * wv[j]; y[k] = s; }
            double err = 0; for (var r = 0; r < TrainPos.Length; r++) err += (y[TrainPos[r]] - TrainSym[r]).Magnitude * (y[TrainPos[r]] - TrainSym[r]).Magnitude;
            outSyms = y;
            return err / TrainPos.Length;
        }

        private static Complex[]? SolveHermitian(Complex[,] A, Complex[] b, int n)
        {
            // Gaussian elimination with partial pivoting on a copy
            var m = new Complex[n, n + 1];
            for (var i = 0; i < n; i++) { for (var j = 0; j < n; j++) m[i, j] = A[i, j]; m[i, n] = b[i]; }
            for (var c = 0; c < n; c++)
            {
                var piv = c; var pm = m[c, c].Magnitude;
                for (var r = c + 1; r < n; r++) if (m[r, c].Magnitude > pm) { pm = m[r, c].Magnitude; piv = r; }
                if (pm < 1e-18) return null;
                if (piv != c) for (var j = c; j <= n; j++) { var t = m[c, j]; m[c, j] = m[piv, j]; m[piv, j] = t; }
                for (var r = c + 1; r < n; r++)
                {
                    var f = m[r, c] / m[c, c];
                    if (f == Complex.Zero) continue;
                    for (var j = c; j <= n; j++) m[r, j] -= f * m[c, j];
                }
            }
            var x = new Complex[n];
            for (var i = n - 1; i >= 0; i--)
            {
                Complex s = m[i, n];
                for (var j = i + 1; j < n; j++) s -= m[i, j] * x[j];
                x[i] = s / m[i, i];
            }
            return x;
        }

        private const double GoodFit = 0.55;           // mean squared error of the 48 known symbols (noise alone gives about 0.85, a clean signal 0.01)

        private void TrackFrame()
        {
            // follow the timing (a few samples per frame at most) and the carrier
            double bestM = double.MaxValue, bestW = _w; long bestT = _t; Complex[]? bestY = null;
            for (var dt = -5; dt <= 5; dt++)
                foreach (var dw in new[] { -0.006, 0.0, 0.006 })
                {
                    var m = Fit(_t + dt, _w + dw, out var y);
                    if (double.IsNaN(m) || y == null) continue;
                    if (m < bestM) { bestM = m; bestW = _w + dw; bestT = _t + dt; bestY = y; }
                }
            _frames++;
            if (bestY == null) { _t += FrameLen; return; }
            if (bestM < GoodFit)
            {
                _w = bestW; _t = bestT + FrameLen; _bad = 0; _goodFrames++;
                _mseAvg = 0.9 * _mseAvg + 0.1 * bestM;
                DataFrame(bestY);
            }
            else
            {
                _t += FrameLen; _bad++;
                // a frame that does not fit still takes its place in the bit stream: the interleaver and the code need every frame in order, and a skipped one destroys the alignment for
                // the next 30 frames (at 8 dB a third of the frames missed the old limit of 0.25 on the training symbols just because of noise)
                if (_bad < 12) DataFrame(bestY);
                if (_bad >= 12)
                {
                    Flush();
                    Emit(string.Format("\n[{0:HH:mm:ss}] STANAG 4285 {1}\n", DateTime.UtcNow, Loc.T("segnale perso", "signal lost")));
                    _st = St.Search; _lastSearch = 0;
                    var keep = FrameLen * 2; if (_z.Count > keep) { var drop = (int)(_t - _zBase) - keep; if (drop > 0 && drop < _z.Count) { _z.RemoveRange(0, drop); _zBase += drop; } }
                    Status(Loc.T("STANAG 4285: in ascolto…", "STANAG 4285: listening…"));
                    return;
                }
            }
            ReportStatus();
        }

        private static readonly int[] Tri8 = { 1, 0, 2, 3, 6, 7, 5, 4 };       // 8-PSK: symbol number of tribit 000..111 (first bit = oldest)
        private static readonly int[] Di4 = { 0, 2, 6, 4 };                    // 4-PSK: symbol number of dibit 00, 01, 10, 11

        private void DataFrame(Complex[] y)
        {
            var nums = new int[DataPos.Length];
            Complex m2 = Complex.Zero, m4 = Complex.Zero;
            for (var i = 0; i < DataPos.Length; i++)
            {
                var p = DataPos[i];
                var d = y[p] * Complex.Conjugate(ScrSym[ScrIndex[p]]);
                var th = Math.Atan2(d.Imaginary, d.Real);
                var n = (int)(Math.Round(th / (Math.PI / 4)) % 8 + 8) % 8;
                nums[i] = n;
                m2 += Complex.FromPolarCoordinates(1, 2 * th); m4 += Complex.FromPolarCoordinates(1, 4 * th);
            }
            // Which constellation: the circular moments of the phase. BPSK (phases 0 / 180) has a strong 2nd moment; QPSK none in the 2nd but a strong 4th; 8-PSK neither. Counting symbols that fall
            // on odd 45 degree points mistakes a noisy BPSK for 8-PSK at 8 dB (the odd points are half way between the right ones, noise puts a third of the symbols there); the moments degrade smoothly.
            var r2 = m2.Magnitude / DataPos.Length; var r4 = m4.Magnitude / DataPos.Length;
            _oddAvg = _modKind < 0 ? r2 : 0.8 * _oddAvg + 0.2 * r2; _midAvg = _modKind < 0 ? r4 : 0.8 * _midAvg + 0.2 * r4;
            var decided = _oddAvg > 0.4 ? 1 : _midAvg > 0.2 ? 2 : 3;
            // physical limit: 8-PSK needs roughly 15 dB and QPSK 9 dB to be received at all; a weak signal is BPSK whatever the moments say (a phase slip or a deep fade spoils them)
            var snrNow = -10 * Math.Log10(Math.Max(_mseAvg, 1e-4));
            if (snrNow < 9) decided = 1; else if (snrNow < 14) decided = Math.Min(decided, 2);
            // a change of constellation must repeat for a few frames (a fade of a few symbols must not restart the code search)
            if (_modKind >= 0 && decided != _modKind) { if (decided == _kindCandidate) _kindRun++; else { _kindCandidate = decided; _kindRun = 1; } } else _kindRun = 0;
            var kind = _modKind < 0 ? decided : (_kindRun >= 6 ? decided : _modKind);
            if (kind != _modKind)
            {
                _kindRun = 0;
                Flush(); _modKind = kind;
                Emit(string.Format("[{0:HH:mm:ss}] {1}\n", DateTime.UtcNow, kind == 1 ? "BPSK (1200 bit/s " + Loc.T("senza codice, o 600-75 con codice", "uncoded, or 600-75 coded") + ")" : kind == 2 ? "QPSK (2400 bit/s " + Loc.T("senza codice, o 1200 con codice", "uncoded, or 1200 coded") + ")" : "8-PSK (3600 bit/s " + Loc.T("senza codice, o 2400 con codice", "uncoded, or 2400 coded") + ")"));
            }
            var bits = new List<byte>(384);
            foreach (var n in nums)
            {
                if (kind == 1) bits.Add((byte)(n == 4 || n == 3 || n == 5 ? 1 : 0));
                else if (kind == 2) { var d = Array.IndexOf(Di4, (n & 6) == n ? n : (n + 1) & 6); bits.Add((byte)(d >> 1)); bits.Add((byte)(d & 1)); }
                else { var t = Array.IndexOf(Tri8, n); bits.Add((byte)((t >> 2) & 1)); bits.Add((byte)((t >> 1) & 1)); bits.Add((byte)(t & 1)); }
            }
            // soft values for the code: for BPSK the signed distance from the decision line (a one is a negative real part), for the other constellations plain +-1
            var soft = new List<float>(bits.Count);
            if (kind == 1)
                foreach (var p in DataPos) { var d = y[p] * Complex.Conjugate(ScrSym[ScrIndex[p]]); soft.Add((float)Math.Clamp(-d.Real, -1.5, 1.5)); }
            else
                foreach (var b in bits) soft.Add(b == 1 ? 1f : -1f);
            _fec.Add(kind, soft, t => { Flush(); Emit(t); });
            if (_fec.Status == StanagFec.State.Locked) { _hold.Clear(); ReportStatus(); return; }
            if (_fec.Status == StanagFec.State.Collecting)
            {
                // the raw bits are held back while the code search runs, so that a coded signal does not fill the window with noise
                _hold.AddRange(bits);
                if (_hold.Count < 30000) return;
                _bitBuf.AddRange(_hold); _hold.Clear();
            }
            else
            {
                if (_hold.Count > 0) { _bitBuf.AddRange(_hold); _hold.Clear(); }
                _bitBuf.AddRange(bits);
            }
            BytesOut();
        }

        private void BytesOut()
        {
            // whole bytes out
            var nb = _bitBuf.Count / 8;
            if (nb == 0) return;
            var bytes = new byte[nb];
            for (var i = 0; i < nb; i++) { var v = 0; for (var k = 0; k < 8; k++) v = (v << 1) | _bitBuf[i * 8 + k]; bytes[i] = (byte)v; }
            _bitBuf.RemoveRange(0, nb * 8);
            var allZero = true; foreach (var b in bytes) if (b != 0) { allZero = false; break; }
            if (allZero) { if (++_zeroFrames >= 100) { Emit(string.Format("[{0}× {1}]\n", _zeroFrames, Loc.T("dati a zero (traffico nullo)", "all-zero data (null traffic)"))); _zeroFrames = 0; } return; }
            if (_zeroFrames > 0) { FlushLine(); Emit(string.Format("[{0}× {1}]\n", _zeroFrames, Loc.T("dati a zero (traffico nullo)", "all-zero data (null traffic)"))); _zeroFrames = 0; }
            foreach (var b in bytes)
            {
                _line.Append(b >= 32 && b < 127 ? (char)b : '.');          // characters only: a hex dump of raw bits says nothing
                if (_line.Length >= 64) FlushLine();
            }
        }

        private void Flush()
        {
            if (_zeroFrames > 0) { FlushLine(); Emit(string.Format("[{0}× {1}]\n", _zeroFrames, Loc.T("dati a zero (traffico nullo)", "all-zero data (null traffic)"))); _zeroFrames = 0; }
            FlushLine();
        }
        private void FlushLine() { if (_line.Length > 0) { Emit(_line.ToString().TrimEnd() + "\n"); _line.Clear(); } }
        private void Emit(string s) => Text?.Invoke(s);

        private void ReportStatus()
        {
            if (_frames % 5 != 0) return;
            var snr = -10 * Math.Log10(Math.Max(_mseAvg, 1e-4));
            var mod = _modKind == 1 ? "BPSK" : _modKind == 2 ? "QPSK" : _modKind == 3 ? "8-PSK" : "?";
            Status(string.Format(CultureInfo.InvariantCulture, "STANAG 4285 · {0} · {1:0.0} Hz · {2:0} dB · {3}/{4} {5}{6}",
                mod, _w * 2400 / (2 * Math.PI), snr, _goodFrames, _frames, Loc.T("trame", "frames"), _fec.Encrypted ? " · " + Loc.T("CIFRATO", "ENCRYPTED") : ""));
        }

        public void Dispose()
        {
            // a recording that ends while the code search is still open: show the raw bits after all
            if (_hold.Count > 0 && _fec.Status != StanagFec.State.Locked) { _bitBuf.AddRange(_hold); _hold.Clear(); BytesOut(); }
            Flush();
        }
    }
}
