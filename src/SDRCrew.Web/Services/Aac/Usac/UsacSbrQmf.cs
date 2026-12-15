// Complex QMF analysis (16 or 32 bands) and synthesis (64 bands) of the USAC eSBR tool.
// Filter structure after ISO/IEC 23003-3 7.5.6 / ISO/IEC 14496-3 4.6.18.4; the constants (analysis gain, phase offset) were determined against
// Ittiam libxaac (Apache License 2.0, Copyright (c) 2018 Ittiam Systems Pvt. Ltd., see THIRD_PARTY_NOTICES.md), which is the reference output.
using System;

namespace SDRCrew.Web.Services.Aac.Usac
{
    /// <summary>Complex analysis QMF with <c>M</c> bands (16 for the 4:1 ratio, 32 for 2:1). One call = one slot of M input samples.</summary>
    internal sealed class UsacQmfAnalysis
    {
        private readonly int _m;
        private readonly double[] _win;           // 10*M taps (every (64/M)*... -th tap of the 640-tap prototype)
        private readonly double[] _cos, _sin;     // [k * 2M + n]
        private readonly double[] _x;             // 10*M history, newest first
        private readonly double[] _u;

        public int Bands => _m;

        /// <summary>
        /// Phase offset a of the modulation exp(i*pi/(2M)*(k+1/2)*(2n+a)): -M/64, i.e. -1/4 for 16 bands and -1/2 for 32 bands
        /// (both measured against libxaac, relative error 2e-6; the gain is 64/M).
        /// </summary>
        public static double PhaseOffsetFor(int bands) => -bands / 64.0;

        public UsacQmfAnalysis(int bands)
        {
            _m = bands;
            var step = 640 / (10 * bands);
            _win = new double[10 * bands];
            for (var i = 0; i < _win.Length; i++) _win[i] = UsacQmfWindow.C[step * i];
            _x = new double[10 * bands];
            _u = new double[2 * bands];
            _cos = new double[bands * 2 * bands];
            _sin = new double[bands * 2 * bands];
            var gain = 64.0 / bands;           // 4.0 for M = 16 (measured), 2.0 for M = 32
            for (var k = 0; k < bands; k++)
                for (var n = 0; n < 2 * bands; n++)
                {
                    var ang = Math.PI / (2 * bands) * (k + 0.5) * (2 * n + PhaseOffsetFor(bands));
                    _cos[k * 2 * bands + n] = gain * Math.Cos(ang);
                    _sin[k * 2 * bands + n] = gain * Math.Sin(ang);
                }
        }

        public void Reset() => Array.Clear(_x, 0, _x.Length);

        /// <summary>Filters <c>M</c> samples starting at <paramref name="input"/>[<paramref name="pos"/>] into one complex slot.</summary>
        public void Process(float[] input, int pos, float[] outRe, float[] outIm)
        {
            var m = _m;
            Array.Copy(_x, 0, _x, m, 9 * m);
            for (var i = 0; i < m; i++) _x[i] = input[pos + m - 1 - i];
            for (var n = 0; n < 2 * m; n++)
            {
                double acc = 0;
                for (var j = 0; j < 5; j++) acc += _x[n + 2 * m * j] * _win[n + 2 * m * j];
                _u[n] = acc;
            }
            for (var k = 0; k < m; k++)
            {
                double re = 0, im = 0;
                var o = k * 2 * m;
                for (var n = 0; n < 2 * m; n++) { re += _u[n] * _cos[o + n]; im += _u[n] * _sin[o + n]; }
                outRe[k] = (float)re; outIm[k] = (float)im;
            }
        }
    }

    /// <summary>64-band complex-input synthesis QMF producing 64 real samples per slot (gain 1/64 as in libxaac).</summary>
    internal sealed class UsacQmfSynthesis
    {
        private readonly double[] _v = new double[1280];
        private readonly double[] _cos = new double[128 * 64], _sin = new double[128 * 64];   // [n * 64 + k]
        private readonly double[] _tmp = new double[128];

        public UsacQmfSynthesis()
        {
            for (var n = 0; n < 128; n++)
                for (var k = 0; k < 64; k++)
                {
                    var ang = Math.PI / 128 * (k + 0.5) * (2 * n - 255);
                    _cos[n * 64 + k] = Math.Cos(ang) / 64.0;
                    _sin[n * 64 + k] = Math.Sin(ang) / 64.0;
                }
        }

        public void Reset() => Array.Clear(_v, 0, _v.Length);

        /// <summary>Synthesizes one slot (64 complex sub-band samples) into 64 output samples.</summary>
        public void Process(float[] re, float[] im, float[] output, int pos)
        {
            Array.Copy(_v, 0, _v, 128, 1152);
            for (var n = 0; n < 128; n++)
            {
                double acc = 0;
                var o = n * 64;
                for (var k = 0; k < 64; k++) acc += re[k] * _cos[o + k] - im[k] * _sin[o + k];
                _v[n] = acc;
            }
            var c = UsacQmfWindow.C;
            for (var i = 0; i < 64; i++)
            {
                double acc = 0;
                for (var j = 0; j < 5; j++)
                {
                    acc += _v[256 * j + i] * c[128 * j + i];
                    acc += _v[256 * j + 192 + i] * c[128 * j + 64 + i];
                }
                output[pos + i] = (float)acc;
            }
        }
    }

    /// <summary>The 640-tap QMF prototype filter (ISO/IEC 14496-3 table 4.A.87), shared with the classic SBR decoder.</summary>
    internal static class UsacQmfWindow
    {
        public static readonly double[] C = Build();
        private static double[] Build()
        {
            var t = SDRCrew.Web.Services.Aac.SbrFilterbankTable.qmf_c;
            var c = new double[640];
            for (var i = 0; i < 640; i++) c[i] = t[i];
            return c;
        }
    }
}
