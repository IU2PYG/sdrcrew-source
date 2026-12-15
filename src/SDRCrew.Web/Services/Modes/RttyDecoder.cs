using System;
using System.Globalization;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// RTTY (5-bit Baudot, 1 start, 1.5 or 2 stop bits) at a given baud rate. The two tones are found from the audio
    /// spectrum (any shift between 60 and 1000 Hz), each is demodulated with a quadrature mixer and a low-pass filter,
    /// and the difference of the two envelopes is the bit stream. Both polarities are decoded in parallel and the one
    /// with fewer framing errors is shown, so mark/space (USB/LSB, reverse) never has to be set by hand.
    /// </summary>
    public sealed class RttyDecoder : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate;
        private const int FftSize = 2048;

        private readonly double _baud;
        private readonly double _bit;               // samples per bit
        private readonly AudioSpectrum _spectrum = new(FftSize, Fs, 0.6);
        private readonly Uart[] _uarts;

        private bool _locked;
        private double _fLow, _fHigh;
        private double _phLow, _phHigh;
        private double _lowI1, _lowQ1, _lowI2, _lowQ2, _hiI1, _hiQ1, _hiI2, _hiQ2;
        private readonly double _alpha;
        private string _lastInfo = "";
        private int _best = 1;               // 1 = the lower tone is mark (the usual AFSK/USB convention)
        private int _misses;

        public event Action<string>? Text;
        public event Action<string>? Info;

        private readonly bool _ascii;

        public RttyDecoder(double baud, bool ascii = false, double[]? shifts = null, bool figuresOnly = false, string? label = null)
        {
            _ascii = ascii;
            if (shifts != null) _shifts = shifts;
            _label = label;
            _baud = baud;
            _bit = Fs / baud;
            var fc = baud * 0.85;
            _alpha = 1 - Math.Exp(-2 * Math.PI * fc / Fs);
            _uarts = new[] { new Uart(_bit, false, ascii ? 7 : 5, figuresOnly), new Uart(_bit, true, ascii ? 7 : 5, figuresOnly) };
            // show text only from the polarity that frames well (the first frames after a lock are often garbage)
            _uarts[0].Char += c => { if (_best == 0 && _uarts[0].Score < 0.42) Text?.Invoke(c); };
            _uarts[1].Char += c => { if (_best == 1 && _uarts[1].Score < 0.42) Text?.Invoke(c); };
            _spectrum.BlockDone += OnSpectrum;
            Info?.Invoke(Loc.T("In ascolto del segnale…", "Listening for the signal…"));
        }

        // ------------------------------------------------------------------ tone search

        private readonly double[] _shifts = { 85, 170, 200, 340, 425, 450, 850 };
        private readonly string? _label;

        private void OnSpectrum()
        {
            var raw = _spectrum.Power;
            var n = raw.Length;
            // smooth the spectrum over about half a baud so the lobes of fast signals become single humps
            var w = Math.Max(1, (int)Math.Round(_baud * 0.6 / _spectrum.BinHz));
            var p = new double[n];
            double run = 0;
            for (var i = 0; i < n; i++)
            {
                run += raw[i]; if (i >= w) run -= raw[i - w];
                p[i] = run / Math.Min(w, i + 1);
            }
            var lo = _spectrum.BinOf(300); var hi = _spectrum.BinOf(3500);
            var median = ModeDsp.Median(p, lo, hi) + 1e-9;
            double At(double hz)
            {
                var x = hz / _spectrum.BinHz; var i = (int)x; if (i < 1 || i >= n - 2) return 0;
                var fr = x - i; return p[i] * (1 - fr) + p[i + 1] * fr;
            }
            // find the pair of tones: for every standard shift, slide it over the audio band and keep the best sum of the two lobes
            double bestM = 0, bestF = 0, bestS = 0;
            foreach (var s0 in _shifts)
            {
                if (s0 < 0.9 * _baud) continue;           // tones closer than the baud rate cannot be told apart
                for (var f = 300.0; f + s0 < 3500; f += 2)
                {
                    var m = At(f) + At(f + s0);
                    if (m > bestM) { bestM = m; bestF = f; bestS = s0; }
                }
            }
            if (bestS == 0) { Miss(); return; }
            // refine both frequency and shift to 1 Hz
            double rM = 0, rF = bestF, rS = bestS;
            for (var f = bestF - 6; f <= bestF + 6; f += 1)
                for (var sh = bestS - 14; sh <= bestS + 14; sh += 1)
                {
                    var m = At(f) + At(f + sh);
                    if (m > rM) { rM = m; rF = f; rS = sh; }
                }
            double a1 = At(rF), a2 = At(rF + rS);
            if (Math.Min(a1, a2) / median < 8 || Math.Min(a1, a2) < 0.12 * Math.Max(a1, a2)) { Miss(); return; }
            _misses = 0;
            SetLocked(true, rF, rF + rS);
        }

        // the tones fade in and out with the keying and the noise: only give up after several blocks in a row (about 1.5 s)
        private void Miss() { if (++_misses >= 6) SetLocked(false, 0, 0); }

        private void SetLocked(bool locked, double fLow, double fHigh)
        {
            if (locked && (!_locked || Math.Abs(fLow - _fLow) > 12 || Math.Abs(fHigh - _fHigh) > 12))
            {
                var fresh = !_locked;
                _fLow = fLow; _fHigh = fHigh;
                foreach (var u in _uarts) u.Reset();
                _replayPending = fresh;      // only a new lock goes back over the audio: a small retune would repeat text already shown
            }
            _locked = locked;
            var info = locked
                ? string.Format(CultureInfo.InvariantCulture, (_label != null ? _label + " " : _ascii ? "ASCII " : "RTTY ") + "{0:0.##} Bd · {1:0} Hz ({2:0}/{3:0}){4}", _baud, _fHigh - _fLow, _fLow, _fHigh,
                    _uarts[_best].Frames >= 8 ? (_best == 0 ? " · " + Loc.T("invertito", "reversed") : "") : "")
                : Loc.T("Nessun segnale RTTY", "No RTTY signal");
            if (info != _lastInfo) { _lastInfo = info; Info?.Invoke(info); }
        }

        // ------------------------------------------------------------------ demodulation

        // the last second and a half of audio: the tones are found a little after the text starts, and the first characters would be lost,
        // so when the signal is locked the receiver goes back over what it has just heard
        private readonly System.Collections.Generic.List<short> _recent = new();
        private const int RecentSamples = Fs * 3 / 2;
        private bool _replayPending;

        public void Feed(ReadOnlySpan<short> pcm)
        {
            _spectrum.Feed(pcm);
            foreach (var s in pcm) _recent.Add(s);
            if (_recent.Count > RecentSamples) _recent.RemoveRange(0, _recent.Count - RecentSamples);
            if (!_locked) return;
            if (_replayPending) { _replayPending = false; Demodulate(_recent.ToArray()); }
            else Demodulate(pcm);
        }

        private void Demodulate(ReadOnlySpan<short> pcm)
        {
            var wLow = 2 * Math.PI * _fLow / Fs; var wHigh = 2 * Math.PI * _fHigh / Fs;
            foreach (var s in pcm)
            {
                double x = s;
                var cl = Math.Cos(_phLow); var sl = Math.Sin(_phLow);
                var ch = Math.Cos(_phHigh); var sh = Math.Sin(_phHigh);
                _phLow += wLow; if (_phLow > 2 * Math.PI) _phLow -= 2 * Math.PI;
                _phHigh += wHigh; if (_phHigh > 2 * Math.PI) _phHigh -= 2 * Math.PI;
                // two cascaded one-pole low-pass filters per quadrature arm
                _lowI1 += _alpha * (x * cl - _lowI1); _lowI2 += _alpha * (_lowI1 - _lowI2);
                _lowQ1 += _alpha * (x * -sl - _lowQ1); _lowQ2 += _alpha * (_lowQ1 - _lowQ2);
                _hiI1 += _alpha * (x * ch - _hiI1); _hiI2 += _alpha * (_hiI1 - _hiI2);
                _hiQ1 += _alpha * (x * -sh - _hiQ1); _hiQ2 += _alpha * (_hiQ1 - _hiQ2);
                var mLow = Math.Sqrt(_lowI2 * _lowI2 + _lowQ2 * _lowQ2);
                var mHigh = Math.Sqrt(_hiI2 * _hiI2 + _hiQ2 * _hiQ2);
                var d = (mHigh - mLow) / (mHigh + mLow + 1e-6);
                _uarts[0].Push(d); _uarts[1].Push(d);
            }
            _best = _uarts[1].Score < _uarts[0].Score - 0.05 && _uarts[1].Frames >= 6 ? 1 : (_uarts[0].Score < _uarts[1].Score - 0.05 && _uarts[0].Frames >= 6 ? 0 : _best);
        }

        public void Dispose() { }

        // ------------------------------------------------------------------ UART + Baudot

        private sealed class Uart
        {
            private static readonly char[] Ltrs = "\0E\nA SIU\rDRJNFCKTZLWHYPQOBG\0MXV\0".ToCharArray();
            private static readonly char[] Figs = "\03\n- \'87\r$4\a,!:(5+)2#6019?&\0./=\0".ToCharArray();

            private readonly double _bit;
            private readonly bool _invert;
            private long _t;
            private bool _lastBit = true;
            private bool _inFrame;
            private long _start;
            private int _bitIndex;       // 0 = start check, 1..5 data, 6 = stop
            private int _code;
            private bool _figures;
            private readonly double[] _hist;
            private int _histPos;
            private double _score = 0.5;

            public event Action<string>? Char;
            public double Score => _score;
            public int Frames { get; private set; }

            private readonly int _dataBits;

            private readonly bool _figuresOnly;
            public Uart(double bit, bool invert, int dataBits, bool figuresOnly = false) { _bit = bit; _invert = invert; _dataBits = dataBits; _figuresOnly = figuresOnly; _hist = new double[(int)(bit * 12) + 8]; }

            public void Reset() { _inFrame = false; _lastBit = true; _figures = false; }

            public void Push(double d)
            {
                if (_invert) d = -d;
                _hist[_histPos] = d; _histPos = (_histPos + 1) % _hist.Length;
                _t++;
                var bit = _lastBit ? d > -0.12 : d > 0.12;       // hysteresis around zero
                if (!_inFrame)
                {
                    if (_lastBit && !bit) { _inFrame = true; _start = _t; _bitIndex = 0; _code = 0; }
                    _lastBit = bit;
                    return;
                }
                _lastBit = bit;
                // sample instants, in samples after the start edge: 0.5 bit (start still low), then 1.5 .. 5.5 bits (data) and 6.5 bits (stop)
                var due = _bitIndex == 0 ? 0.5 * _bit : (_bitIndex + 0.5) * _bit;
                if (_t - _start < due) return;
                var v = d > 0;
                if (_bitIndex == 0)
                {
                    if (v) { _inFrame = false; return; }          // a glitch, not a start bit
                }
                else if (_bitIndex <= _dataBits)
                {
                    if (v) _code |= 1 << (_bitIndex - 1);
                }
                else
                {
                    // stop bit
                    Frames++;
                    if (v) { _score = 0.95 * _score; Emit(_code); }
                    else _score = 0.95 * _score + 0.05;
                    _inFrame = false;
                    return;
                }
                _bitIndex++;
            }

            private void Emit(int code)
            {
                if (_dataBits == 7)
                {
                    // asynchronous ASCII: 7 data bits, LSB first
                    if (code == 10) Char?.Invoke("\n");
                    else if (code >= 32 && code < 127) Char?.Invoke(((char)code).ToString());
                    return;
                }
                if (_figuresOnly) { if (code == 0x1F || code == 0x1B) return; }
                else switch (code)
                {
                    case 0x1F: _figures = false; return;
                    case 0x1B: _figures = true; return;
                }
                var c = _figures || _figuresOnly ? Figs[code] : Ltrs[code];
                if (c == '\0' || c == '\a') return;
                if (c == '\r') return;
                Char?.Invoke(c.ToString());
            }
        }
    }
}
