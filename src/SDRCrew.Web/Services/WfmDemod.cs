using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// Mono broadcast-FM demodulator for the SDR tab, on the complex baseband (normalised to +-1). The old one took the phase step of every sample at 2.048 MS/s
    /// behind a single one-pole filter and then kept every 64th sample: the noise of the whole 2 MHz band folded into the audio (a hiss, worse with a wider
    /// channel setting) and the stereo pilot at 19 kHz folded to 13 kHz. This one does it the usual way:
    ///   1. a band-limiting FIR (cutoff = half the channel bandwidth) that decimates to 256 kS/s,
    ///   2. the phase discriminator at 256 kS/s,
    ///   3. the 50 us de-emphasis,
    ///   4. a long FIR (15 kHz pass, 19 kHz stop) that decimates to 32 kS/s, so that the pilot, the stereo subcarrier and the RDS cannot fold into the audio.
    /// </summary>
    internal sealed class WfmDemod
    {
        public const int MidRate = 256_000, OutRate = 32_000;
        private const int D2 = MidRate / OutRate;                    // 8

        private int _inRate, _bw = -1, _d1;
        private double[] _t1 = Array.Empty<double>(), _t2 = Array.Empty<double>();
        private double[] _ri = Array.Empty<double>(), _rq = Array.Empty<double>(), _ra = Array.Empty<double>();   // delay lines, written twice (position and position + length)
        private int _p1, _c1, _p2, _c2;
        private double _prevI = 1, _prevQ, _deemph;
        private static readonly double DeAlpha = 1 - Math.Exp(-1.0 / (MidRate * 50e-6));

        public void Reset()
        {
            Array.Clear(_ri); Array.Clear(_rq); Array.Clear(_ra);
            _p1 = _c1 = _p2 = _c2 = 0; _prevI = 1; _prevQ = 0; _deemph = 0;
        }

        private static double[] WindowedSinc(int taps, double cutoffHz, double sampleRate)
        {
            var h = new double[taps];
            var m = (taps - 1) / 2.0;
            var fc = cutoffHz / sampleRate;
            double sum = 0;
            for (var i = 0; i < taps; i++)
            {
                var t = i - m;
                var s = Math.Abs(t) < 1e-9 ? 2 * fc : Math.Sin(2 * Math.PI * fc * t) / (Math.PI * t);
                var w = 0.42 - 0.5 * Math.Cos(2 * Math.PI * i / (taps - 1)) + 0.08 * Math.Cos(4 * Math.PI * i / (taps - 1));   // Blackman
                h[i] = s * w; sum += h[i];
            }
            for (var i = 0; i < taps; i++) h[i] /= sum;               // unity gain at DC
            return h;
        }

        private void Design(int inRate, int bandwidthHz)
        {
            _inRate = inRate; _bw = bandwidthHz;
            _d1 = Math.Max(1, inRate / MidRate);
            // 1: pass up to half the channel bandwidth (at most 100 kHz, at least 30 kHz); stop at the first alias, MidRate - cutoff
            var cutoff = Math.Clamp(bandwidthHz / 2.0, 30_000, 100_000);
            var transition = Math.Max(20_000, MidRate - 2 * cutoff);
            var taps1 = (int)Math.Clamp(5.5 * inRate / transition, 31, 301) | 1;
            _t1 = WindowedSinc(taps1, cutoff + transition / 4, inRate);
            _ri = new double[2 * taps1]; _rq = new double[2 * taps1];
            // 4: 16 kHz centre, about 4 kHz wide: 15 kHz passes, the 19 kHz pilot is far into the stop band
            var taps2 = (int)(5.5 * MidRate / 4_000) | 1;
            _t2 = WindowedSinc(taps2, 16_000, MidRate);
            _ra = new double[2 * taps2];
            _p1 = _c1 = _p2 = _c2 = 0;
        }

        /// <summary>x: interleaved I/Q, +-1. Appends the audio (32 kS/s, about +-1 at full deviation before the caller's gain) to <paramref name="audio"/>.</summary>
        public void Process(float[] x, int count, int inRate, int bandwidthHz, List<double> audio)
        {
            if (inRate != _inRate || bandwidthHz != _bw || _t1.Length == 0) Design(inRate, bandwidthHz);
            var l1 = _t1.Length; var l2 = _t2.Length;
            for (var n = 0; n < count; n++)
            {
                _ri[_p1] = _ri[_p1 + l1] = x[2 * n]; _rq[_p1] = _rq[_p1 + l1] = x[2 * n + 1];
                if (++_p1 == l1) _p1 = 0;
                if (++_c1 < _d1) continue;
                _c1 = 0;
                // the newest sample is at _p1 - 1; the filter is symmetric, so the order of the taps does not matter
                double i1 = 0, q1 = 0;
                for (var k = 0; k < l1; k++) { var t = _t1[k]; i1 += t * _ri[_p1 + k]; q1 += t * _rq[_p1 + k]; }
                var cross = _prevI * q1 - _prevQ * i1;
                var dot = _prevI * i1 + _prevQ * q1;
                _prevI = i1; _prevQ = q1;
                var d = Math.Atan2(cross, dot);
                _deemph += DeAlpha * (d - _deemph);
                _ra[_p2] = _ra[_p2 + l2] = _deemph;
                if (++_p2 == l2) _p2 = 0;
                if (++_c2 < D2) continue;
                _c2 = 0;
                double a = 0;
                for (var k = 0; k < l2; k++) a += _t2[k] * _ra[_p2 + k];
                audio.Add(a);
            }
        }
    }
}
