using System;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// Finds the two tones of an FSK signal in the audio spectrum and turns the audio into a soft bit stream: one value per sample,
    /// +1 when the higher tone is stronger and -1 when the lower one is (the envelope difference of two quadrature demodulators).
    /// </summary>
    public sealed class FskFrontEnd
    {
        private const int Fs = ModeCatalog.InputRate;
        private readonly double _baud;
        private readonly double[] _shifts;
        private readonly AudioSpectrum _spectrum = new(2048, Fs, 0.6);
        private int _misses;
        private double _phLow, _phHigh;
        private double _lowI1, _lowQ1, _lowI2, _lowQ2, _hiI1, _hiQ1, _hiI2, _hiQ2;
        private readonly double _alpha, _minShift;

        public bool Locked { get; private set; }
        public double FLow { get; private set; }
        public double FHigh { get; private set; }
        /// <summary>Envelope of the two tones at the last sample (for bursty signals that must be told from silence).</summary>
        public double MagLow { get; private set; }
        public double MagHigh { get; private set; }
        public event Action<bool>? LockChanged;

        private bool _fixed;

        /// <param name="filterHz">Bandwidth of the two tone filters; 0 = 0.85 x the baud rate (right for shifts wider than the baud rate).</param>
        public FskFrontEnd(double baud, double[] shifts, double minShiftRatio = 0.9, double filterHz = 0)
        {
            _baud = baud; _shifts = shifts; _minShift = minShiftRatio;
            _alpha = 1 - Math.Exp(-2 * Math.PI * (filterHz > 0 ? filterHz : baud * 0.85) / Fs);
            _spectrum.BlockDone += OnSpectrum;
        }

        /// <summary>For a channel whose two tones are standardised (VHF DSC): lock on them for good, no search in the spectrum.</summary>
        public void LockTo(double fLow, double fHigh)
        {
            _fixed = true; FLow = fLow; FHigh = fHigh; Locked = true;
        }

        private void OnSpectrum()
        {
            if (_fixed) return;
            var raw = _spectrum.Power; var n = raw.Length;
            var w = Math.Max(1, (int)Math.Round(_baud * (_minShift < 0.9 ? 0.2 : 0.6) / _spectrum.BinHz));
            var p = new double[n]; double run = 0;
            for (var i = 0; i < n; i++) { run += raw[i]; if (i >= w) run -= raw[i - w]; p[i] = run / Math.Min(w, i + 1); }
            var lo = _spectrum.BinOf(300); var hi = _spectrum.BinOf(3500);
            var median = ModeDsp.Median(p, lo, hi) + 1e-9;
            double At(double hz) { var x = hz / _spectrum.BinHz; var i = (int)x; if (i < 1 || i >= n - 2) return 0; var fr = x - i; return p[i] * (1 - fr) + p[i + 1] * fr; }
            if (_minShift < 0.9)
            {
                // shift narrower than the baud rate (HF packet): the two tones cannot be told apart in the spectrum, only the middle of the
                // signal can be found; the tones are put half the (single, known) shift either side of it
                var wide = Math.Max(1, (int)Math.Round(_baud * 0.8 / _spectrum.BinHz));
                double runW = 0, bestW = 0; var bestBin = 0;
                for (var i = 0; i < n; i++)
                {
                    runW += raw[i]; if (i >= wide) runW -= raw[i - wide];
                    if (i >= wide && i < _spectrum.BinOf(3500) + wide / 2 && runW > bestW) { bestW = runW; bestBin = i - wide / 2; }
                }
                var centre = bestBin * _spectrum.BinHz;
                var avg = bestW / wide;
                if (centre < 300 + _shifts[0] || avg / median < 8) { Miss(); return; }
                _misses = 0;
                var nl0 = centre - _shifts[0] / 2; var nh0 = centre + _shifts[0] / 2;
                if (!Locked || Math.Abs(nl0 - FLow) > 15) { FLow = nl0; FHigh = nh0; var was0 = Locked; Locked = true; if (!was0) LockChanged?.Invoke(true); }
                return;
            }
            double bestM = 0, bestF = 0, bestS = 0;
            foreach (var s0 in _shifts)
            {
                if (s0 < _minShift * _baud) continue;
                for (var f = 300.0; f + s0 < 3500; f += 2) { var m = At(f) + At(f + s0); if (m > bestM) { bestM = m; bestF = f; bestS = s0; } }
            }
            if (bestS == 0) { Miss(); return; }
            double rM = 0, rF = bestF, rS = bestS;
            for (var f = bestF - 6; f <= bestF + 6; f += 1)
                for (var sh = bestS - 14; sh <= bestS + 14; sh += 1) { var m = At(f) + At(f + sh); if (m > rM) { rM = m; rF = f; rS = sh; } }
            double a1 = At(rF), a2 = At(rF + rS);
            if (Math.Min(a1, a2) / median < 8 || Math.Min(a1, a2) < 0.12 * Math.Max(a1, a2)) { Miss(); return; }
            _misses = 0;
            if (!Locked || Math.Abs(rF - FLow) > 12 || Math.Abs(rF + rS - FHigh) > 12) { FLow = rF; FHigh = rF + rS; var was = Locked; Locked = true; if (!was) LockChanged?.Invoke(true); }
        }

        private void Miss() { if (++_misses >= 6 && Locked) { Locked = false; LockChanged?.Invoke(false); } }

        /// <summary>Feeds audio; calls <paramref name="soft"/> with one soft bit value per sample while the tones are locked.</summary>
        public void Feed(ReadOnlySpan<short> pcm, Action<double> soft)
        {
            _spectrum.Feed(pcm);
            if (!Locked) return;
            var wLow = 2 * Math.PI * FLow / Fs; var wHigh = 2 * Math.PI * FHigh / Fs;
            foreach (var s in pcm)
            {
                double x = s;
                var cl = Math.Cos(_phLow); var sl = Math.Sin(_phLow); var ch = Math.Cos(_phHigh); var sh = Math.Sin(_phHigh);
                _phLow += wLow; if (_phLow > 2 * Math.PI) _phLow -= 2 * Math.PI;
                _phHigh += wHigh; if (_phHigh > 2 * Math.PI) _phHigh -= 2 * Math.PI;
                _lowI1 += _alpha * (x * cl - _lowI1); _lowI2 += _alpha * (_lowI1 - _lowI2);
                _lowQ1 += _alpha * (x * -sl - _lowQ1); _lowQ2 += _alpha * (_lowQ1 - _lowQ2);
                _hiI1 += _alpha * (x * ch - _hiI1); _hiI2 += _alpha * (_hiI1 - _hiI2);
                _hiQ1 += _alpha * (x * -sh - _hiQ1); _hiQ2 += _alpha * (_hiQ1 - _hiQ2);
                var mLow = Math.Sqrt(_lowI2 * _lowI2 + _lowQ2 * _lowQ2); var mHigh = Math.Sqrt(_hiI2 * _hiI2 + _hiQ2 * _hiQ2);
                MagLow = mLow; MagHigh = mHigh;
                soft((mHigh - mLow) / (mHigh + mLow + 1e-6));
            }
        }
    }
}
