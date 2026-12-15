using System;

namespace SDRCrew.Web.Services.Modes
{
    // Shared building blocks for the "utility station" decoders (CROWD36, XPA, XPA2, CIS 36-50, F06/F06a ...).
    // The protocols follow the descriptions and the open-source decoder Rivet by Ian Wraith (GPLv3) and the Priyom.org team; the
    // signal processing is our own (a symbol clock locked on the cleanest FFT window, and a bit clock on the FSK envelope).

    /// <summary>
    /// Reads a signal that sends ONE tone per symbol (CROWD36, XPA, XPA2...). Eight overlapping FFTs per symbol are computed over a
    /// window exactly one symbol long; the window that lines up with a symbol sees one clean tone, the others see two - so the offset
    /// with the purest spectrum is the symbol timing, with no start pattern needed.
    /// </summary>
    internal sealed class ToneSymbolReceiver
    {
        private const int Fs = ModeCatalog.InputRate;
        private const int Phases = 8;
        private readonly int _win, _fft, _hop;
        private readonly double[] _ring;
        private int _ringPos, _sinceHop;
        private long _hopIndex;
        private readonly double[] _re, _im, _hann, _power;
        private readonly double[] _purity = new double[Phases];
        private int _best;
        private readonly int _lo, _hi;
        private readonly double _minPurity;

        /// <summary>Raised once per symbol: frequency of the strongest tone in Hz, and how pure the spectrum was (0..1).</summary>
        public event Action<double, double>? Symbol;
        public double BestPurity => _purity[_best];
        public double BinHz => (double)Fs / _fft;

        public ToneSymbolReceiver(double baud, double lowHz, double highHz, double minPurity = 0.12)
        {
            var sps = Fs / baud;
            _win = (int)Math.Round(sps);
            _hop = Math.Max(1, (int)Math.Round(sps / Phases));
            _fft = 512; while (_fft < _win * 2) _fft *= 2;
            _ring = new double[_win];
            _re = new double[_fft]; _im = new double[_fft]; _power = new double[_fft / 2];
            _hann = ModeDsp.Hann(_win);
            _lo = Math.Max(2, (int)(lowHz / BinHz)); _hi = Math.Min(_fft / 2 - 3, (int)(highHz / BinHz));
            _minPurity = minPurity;
        }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            foreach (var s in pcm)
            {
                _ring[_ringPos] = s; _ringPos = (_ringPos + 1) % _win;
                if (++_sinceHop < _hop) continue;
                _sinceHop = 0;
                Analyse();
            }
        }

        private void Analyse()
        {
            for (var i = 0; i < _win; i++) { _re[i] = _ring[(_ringPos + i) % _win] * _hann[i]; _im[i] = 0; }
            for (var i = _win; i < _fft; i++) { _re[i] = 0; _im[i] = 0; }
            ModeDsp.Fft(_re, _im);
            double total = 0, peak = 0; var pk = _lo;
            for (var k = _lo; k <= _hi; k++)
            {
                var p = _re[k] * _re[k] + _im[k] * _im[k];
                _power[k] = p; total += p;
                if (p > peak) { peak = p; pk = k; }
            }
            // purity: the energy of the peak and its neighbours (the main lobe of the window) over the whole band
            var lobe = _power[pk] + _power[pk - 1] + _power[pk + 1] + (pk + 2 <= _hi ? _power[pk + 2] : 0) + (pk - 2 >= _lo ? _power[pk - 2] : 0);
            var purity = total > 0 ? lobe / total : 0;
            // the true frequency: parabolic interpolation on the log-power around the peak
            double a = Math.Log(_power[pk - 1] + 1e-9), b = Math.Log(_power[pk] + 1e-9), c = Math.Log(_power[pk + 1] + 1e-9);
            var den = a - 2 * b + c;
            var delta = Math.Abs(den) < 1e-9 ? 0 : 0.5 * (a - c) / den;
            var freq = (pk + Math.Clamp(delta, -1, 1)) * BinHz;

            var ph = (int)(_hopIndex % Phases);
            _purity[ph] = _purity[ph] * 0.85 + purity * 0.15;
            var bestNow = 0;
            for (var i = 1; i < Phases; i++) if (_purity[i] > _purity[bestNow]) bestNow = i;
            if (_purity[bestNow] > _purity[_best] * 1.08) _best = bestNow;
            if (ph == _best && _purity[_best] >= _minPurity && purity >= _minPurity * 0.8) Symbol?.Invoke(freq, purity);
            _hopIndex++;
        }
    }

    /// <summary>Turns the per-sample soft FSK value (+1 high tone, -1 low tone) into bits at a known baud rate with a zero-crossing clock.</summary>
    internal sealed class BitClock
    {
        private readonly double _sps;
        private double _phase;
        private bool _high;
        private double _acc;

        /// <summary>One bit: its value (true = high tone) and the average soft value, which tells how sure it was.</summary>
        public event Action<bool, double>? Bit;

        public BitClock(double baud) { _sps = ModeCatalog.InputRate / baud; }

        public void Reset() { _phase = 0; _acc = 0; }

        public void Push(double soft)
        {
            var now = _high ? soft > -0.15 : soft > 0.15;
            if (now != _high)
            {
                // a transition marks a bit boundary; the envelope filters delay it a little, so the target is a tenth of a bit after phase 0
                var err = _phase - 0.12;
                if (err > 0.5) err -= 1; else if (err < -0.5) err += 1;
                _phase -= 0.2 * err;
                _high = now;
            }
            if (_phase > 0.3 && _phase < 0.7) _acc += soft;
            _phase += 1.0 / _sps;
            if (_phase >= 1)
            {
                _phase -= 1;
                var mean = _acc / Math.Max(1.0, 0.4 * _sps);
                _acc = 0;
                Bit?.Invoke(mean > 0, mean);
            }
        }
    }
}
