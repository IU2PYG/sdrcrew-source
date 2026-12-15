using System;
using System.Collections.Generic;
using System.Globalization;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// DominoEX (4, 5, 8, 11, 16, 22): 18 tones, a new tone at every symbol; the information is the difference between one tone and
    /// the previous one (incremental frequency keying), so no carrier tracking is needed and the receiver does not care about drift.
    /// The block of 18 tones is located from the spectrum, the symbol timing from how cleanly one tone dominates, and the nibbles are
    /// turned into characters with the DominoEX varicode. Both sidebands are tried.
    /// </summary>
    public sealed class DominoDecoder : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate;
        private const int Tones = 18;
        private const int Margin = 10;                 // extra tones listened to on each side of the estimated band
        private const int Bank = Tones + 2 * Margin;
        private const int Phases = 8;

        private static readonly Dictionary<int, int> Decode = BuildTable();

        private readonly string _name;
        private readonly double _baud, _spacing, _symLen;
        private readonly AudioSpectrum _spectrum = new(8192, Fs, 0.7);
        private bool _locked; private double _fLow; private int _misses; private double _cand; private int _candRun;
        private readonly double[] _coeff = new double[Bank];
        private string _lastInfo = "";

        // sliding analysis: one window per symbol length, started at 8 different offsets
        private readonly List<short> _hist = new();
        private long _t;
        private double _nextWindow;
        private readonly double[] _purity = new double[Phases];
        private readonly int[] _lastTone = new int[Phases];
        private int _phaseBest;
        private readonly int[] _prevTone = new int[2];
        private readonly Chain[] _chains = { new(false), new(true) };
        private int _bestChain;

        public event Action<string>? Text;
        public event Action<string>? Info;

        public DominoDecoder(string name, double baud, double spacing)
        {
            _name = name; _baud = baud; _spacing = spacing; _symLen = Fs / baud;
            _spectrum.BlockDone += OnSpectrum;
            foreach (var c in _chains) c.Char += ch => { if (c == _chains[_bestChain]) Text?.Invoke(ch); };
            Info?.Invoke(Loc.T("In ascolto del segnale…", "Listening for the signal…"));
        }

        private static Dictionary<int, int> BuildTable()
        {
            var d = new Dictionary<int, int>();
            for (var c = 0; c < DominoVaricode.Codes.Length; c++)
            {
                var code = DominoVaricode.Codes[c];
                var nibbles = new List<int> { code[0] };
                for (var i = 1; i < 3; i++) { if ((code[i] & 8) != 0) nibbles.Add(code[i]); else break; }
                // the receiver keeps the newest nibble in the low position
                var key = 0;
                for (var i = 0; i < nibbles.Count; i++) key |= nibbles[nibbles.Count - 1 - i] << (4 * i);
                if (!d.ContainsKey(key)) d[key] = c;
            }
            return d;
        }

        // ------------------------------------------------------------------ finding the band of 18 tones

        private void OnSpectrum()
        {
            var p = _spectrum.Power; var n = p.Length;
            var width = Tones * _spacing;
            var lo = _spectrum.BinOf(300); var hi = _spectrum.BinOf(3300);
            var median = ModeDsp.Median(p, lo, hi) + 1e-9;
            // cumulative power for quick band sums
            var cum = new double[n + 1];
            for (var i = 0; i < n; i++) cum[i + 1] = cum[i] + p[i];
            double Mean(double f1, double f2) { var a = Math.Clamp(_spectrum.BinOf(f1), 0, n - 1); var b = Math.Clamp(_spectrum.BinOf(f2), a + 1, n); return (cum[b] - cum[a]) / (b - a); }
            double best = 0, bestF = 0;
            for (var f = 320.0; f + width < 3280; f += 2)
            {
                var inside = Mean(f, f + width);
                var outside = 0.5 * (Mean(f - width * 0.5, f - 3) + Mean(f + width + 3, f + width * 1.5));
                var m = inside - 1.5 * outside;
                if (m > best) { best = m; bestF = f; }
            }
            if (best / median < 6) { if (++_misses >= 6 && _locked) { _locked = false; SetInfo(Loc.T("Nessun segnale ", "No signal ") + _name); } return; }
            _misses = 0;
            // the band must be seen at the same place several times in a row before it is trusted, and once trusted it is only moved
            // when a clearly different place wins for a while
            var reference = _locked ? _fLow : _cand;
            if (Math.Abs(bestF - reference) <= 1.5 * _spacing) { _candRun++; _cand = _locked ? _cand : 0.5 * (_cand + bestF); if (_cand == 0) _cand = bestF; }
            else { _cand = bestF; _candRun = 1; }
            var need = _locked ? 8 : 4;
            if (_candRun >= need && (!_locked || Math.Abs(_cand - _fLow) > 0.7 * _spacing))
            {
                _fLow = Math.Round(_cand); _locked = true; _candRun = 0;
                for (var k = 0; k < Bank; k++) _coeff[k] = 2 * Math.Cos(2 * Math.PI * (_fLow + (k - Margin + 0.5) * _spacing) / Fs);
                foreach (var c in _chains) c.Reset();
                Array.Clear(_purity); _prevTone[0] = _prevTone[1] = -1;
                SetInfo(string.Format(CultureInfo.InvariantCulture, "{0} · {1:0}-{2:0} Hz", _name, _fLow, _fLow + width));
            }
        }

        private void SetInfo(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }

        // ------------------------------------------------------------------ symbols

        public void Feed(ReadOnlySpan<short> pcm)
        {
            _spectrum.Feed(pcm);
            foreach (var s in pcm)
            {
                _hist.Add(s); _t++;
                if (!_locked) { if (_hist.Count > 4 * (int)_symLen) _hist.RemoveRange(0, _hist.Count - 2 * (int)_symLen); continue; }
                // a window ends every symbol/8 samples; window k belongs to phase k mod 8
                if (_t >= _nextWindow && _hist.Count >= (int)_symLen)
                {
                    _nextWindow += _symLen / Phases;               // exact steps: rounding each one drifts away from the symbol clock
                    if (_nextWindow < _t - _symLen) _nextWindow = _t;
                    Window();
                }
                if (_hist.Count > 6 * (int)_symLen) _hist.RemoveRange(0, _hist.Count - 3 * (int)_symLen);
            }
        }

        private long _windowIndex;
        private long _lastDecision = -1000000;
        private long _phaseMoveAt;

        private void Window()
        {
            var len = (int)Math.Round(_symLen);
            var start = _hist.Count - len;
            var p = new double[Bank]; double total = 0;
            for (var k = 0; k < Bank; k++)
            {
                double s1 = 0, s2 = 0;
                for (var i = start; i < _hist.Count; i++) { var s0 = _hist[i] + _coeff[k] * s1 - s2; s2 = s1; s1 = s0; }
                p[k] = s1 * s1 + s2 * s2 - _coeff[k] * s1 * s2;
                total += p[k];
            }
            var best = 0; for (var k = 1; k < Bank; k++) if (p[k] > p[best]) best = k;
            var phase = (int)(_windowIndex % Phases);
            _windowIndex++;
            // symbol timing: a window that lies exactly on one symbol holds a single tone, one that straddles two symbols splits its power between
            // them, so the window phase with the most concentrated power (smoothed over many symbols) is the one aligned with the symbols
            if (total > 0) _purity[phase] = 0.97 * _purity[phase] + 0.03 * (p[best] / total);
            var bp = 0; for (var i = 1; i < Phases; i++) if (_purity[i] > _purity[bp]) bp = i;
            // follow the clock gently: one step towards the best phase at a time, and not more than once every few symbols, so a noisy symbol
            // cannot make the decision point jump and repeat or lose a tone
            if (_windowIndex >= _phaseMoveAt && bp != _phaseBest && _purity[bp] > 1.08 * _purity[_phaseBest])
            {
                var fwd = (bp - _phaseBest + Phases) % Phases;
                _phaseBest = fwd <= Phases / 2 ? (_phaseBest + 1) % Phases : (_phaseBest + Phases - 1) % Phases;
                _phaseMoveAt = _windowIndex + 4 * Phases;
            }
            // one decision per symbol: at least 3/4 of a symbol after the previous one
            if (phase == _phaseBest && _t - _lastDecision >= 0.75 * _symLen && total > 0 && p[best] / total > 0.3) { _lastDecision = _t; Symbol(best); }
        }

        private void Symbol(int tone)
        {
            // the nibble is the difference of two successive tones; the position of the band does not matter, only the sideband
            // (reversed = the tones run the other way, i.e. the difference changes sign)
            var prev = _prevTone[0];
            _prevTone[0] = tone;
            if (prev < 0) return;
            var diff = tone - prev;
            _chains[0].Nibble((((diff - 2) % Tones) + Tones) % Tones);
            _chains[1].Nibble((((-diff - 2) % Tones) + Tones) % Tones);
            _bestChain = _chains[1].Score > _chains[0].Score + 0.05 ? 1 : (_chains[0].Score > _chains[1].Score + 0.05 ? 0 : _bestChain);
        }

        public void Dispose() { }

        /// <summary>Nibbles to characters, with a running score of how plausible the text is (the wrong sideband gives rubbish).</summary>
        private sealed class Chain
        {
            private readonly List<int> _buf = new();
            private double _score;
            public double Score => _score;
            public event Action<string>? Char;

            public Chain(bool reversed) { }

            public void Reset() { _buf.Clear(); }

            public void Nibble(int c)
            {
                if (c >= 16) { _buf.Clear(); _score *= 0.98; return; }
                // a nibble with its top bit clear starts a new character: the one collected so far is complete
                if ((c & 8) == 0)
                {
                    if (_buf.Count is >= 1 and <= 3)
                    {
                        var key = 0;
                        for (var i = 0; i < _buf.Count; i++) key |= _buf[_buf.Count - 1 - i] << (4 * i);
                        var ok = false;
                        if (Decode.TryGetValue(key, out var ch))
                        {
                            var primary = ch < 256;
                            ok = primary && (ch >= 32 && ch < 127 || ch == 10 || ch == 13);
                            if (!primary) ok = true;                      // the idle (secondary) characters sent between texts are fine too
                            if (ok && primary && _score > 0.55) Char?.Invoke(ch == 13 ? "" : ((char)ch).ToString());
                        }
                        _score = 0.9 * _score + (ok ? 0.1 : 0);
                    }
                    _buf.Clear();
                }
                _buf.Add(c);
                if (_buf.Count > 4) _buf.Clear();
            }
        }
    }
}
