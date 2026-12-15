using System;

namespace SDRCrew.Web.Services.Tetra.Native
{
    /// <summary>
    /// From the dongle to the demodulator: 8-bit unsigned I/Q at the capture rate, tuned <paramref name="offsetHz"/> below the carrier (to keep the DC spike of the dongle out of the
    /// channel) -> frequency shift to zero -> low-pass and decimation to <see cref="OutputRateHz"/> (72 kHz = 4 samples per symbol). The capture rate must be a multiple of 72 kHz
    /// (1,8 Msps = 25 x 72 kHz). Decimation in two stages (5 x 5) with windowed-sinc filters.
    /// </summary>
    public sealed class TetraFrontEnd
    {
        public const int OutputRateHz = 72000;
        private readonly int _captureRate; private double _cosStep, _sinStep; private double _cos = 1, _sin; private int _renorm;
        private readonly Stage _s1, _s2;

        public TetraFrontEnd(int captureRateHz = 1_800_000, double offsetHz = 500_000)
        {
            if (captureRateHz % OutputRateHz != 0 || (captureRateHz / OutputRateHz) != 25) throw new ArgumentException("capture rate must be 25 x 72 kHz (1,8 Msps)");
            _captureRate = captureRateHz; OffsetHz = offsetHz; SetOffset(offsetHz);
            _s1 = new Stage(5, 45, 0.5 / 5 * 0.55);                 // 1,8 M -> 360 k: pass up to ~ 99 kHz relative (cut-off as a fraction of the input rate)
            _s2 = new Stage(5, 45, 0.5 / 5 * 0.62);                 // 360 k -> 72 k: pass ~ 22 kHz
        }

        /// <summary>The frequency (Hz, relative to the capture centre) that is brought to zero: the carrier is at +offset. Can be changed while running (automatic frequency control).</summary>
        public double OffsetHz { get; private set; }

        public void SetOffset(double offsetHz)
        {
            OffsetHz = offsetHz; var step = 2 * Math.PI * offsetHz / _captureRate;
            _cosStep = Math.Cos(step); _sinStep = Math.Sin(step);
        }

        /// <summary>Processes a block of interleaved unsigned 8-bit I/Q samples and returns baseband at 72 kHz.</summary>
        public (float[] i, float[] q) Process(ReadOnlySpan<byte> iq)
        {
            var n = iq.Length / 2; var bi = new float[n]; var bq = new float[n];
            for (var k = 0; k < n; k++)
            {
                var si = (iq[2 * k] - 127.5f) / 127.5f; var sq = (iq[2 * k + 1] - 127.5f) / 127.5f;
                var c = (float)_cos; var s = (float)_sin;
                bi[k] = si * c + sq * s; bq[k] = sq * c - si * s;
                // oscillator by rotation (no sin/cos per sample); renormalised now and then so the amplitude does not drift
                var nc = _cos * _cosStep - _sin * _sinStep; _sin = _cos * _sinStep + _sin * _cosStep; _cos = nc;
                if (++_renorm == 4096) { _renorm = 0; var g = 1.0 / Math.Sqrt(_cos * _cos + _sin * _sin); _cos *= g; _sin *= g; }
            }
            var (i1, q1) = _s1.Process(bi, bq);
            return _s2.Process(i1, q1);
        }

        private sealed class Stage
        {
            private readonly int _dec; private readonly float[] _h; private readonly float[] _hi, _hq; private int _pos, _phase;
            public Stage(int dec, int taps, double cutoff)
            {
                _dec = dec; var n = taps | 1; _h = new float[n]; double sum = 0;
                for (var k = 0; k < n; k++)
                {
                    var x = k - (n - 1) / 2.0;
                    var sinc = Math.Abs(x) < 1e-9 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * x) / (Math.PI * x);
                    var w = 0.42 - 0.5 * Math.Cos(2 * Math.PI * k / (n - 1)) + 0.08 * Math.Cos(4 * Math.PI * k / (n - 1));   // Blackman
                    _h[k] = (float)(sinc * w); sum += _h[k];
                }
                for (var k = 0; k < n; k++) _h[k] = (float)(_h[k] / sum);
                _hi = new float[n]; _hq = new float[n];
            }
            public (float[], float[]) Process(float[] i, float[] q)
            {
                var n = _h.Length; var oi = new System.Collections.Generic.List<float>(i.Length / _dec + 1); var oq = new System.Collections.Generic.List<float>(i.Length / _dec + 1);
                for (var k = 0; k < i.Length; k++)
                {
                    _hi[_pos] = i[k]; _hq[_pos] = q[k]; _pos = (_pos + 1) % n;
                    if (++_phase < _dec) continue;
                    _phase = 0; double ai = 0, aq = 0; var p = _pos;
                    for (var t = 0; t < n; t++) { ai += _hi[p] * _h[t]; aq += _hq[p] * _h[t]; if (++p == n) p = 0; }
                    oi.Add((float)ai); oq.Add((float)aq);
                }
                return (oi.ToArray(), oq.ToArray());
            }
        }
    }
}
