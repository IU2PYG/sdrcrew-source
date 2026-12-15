// SPDX-License-Identifier: GPL-3.0-or-later
// Radio path of DSD-neo (https://github.com/arancormonk/dsd-neo, Copyright (C) arancormonk and contributors), ported to C#: the channel filter of
// demod_pipeline.cpp and the FSK discriminator of fsk_modem.c. It is what DSD-neo runs when it is connected to a radio, in front of its symbol sampler.
using System;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// Baseband I/Q of one channel in, discriminator samples at 48 kHz out: channel low-pass filter, FM discriminator, slow removal of the carrier offset
    /// (a mistuned signal is brought back to the middle) and DSD-neo's scale of 5 counts per Hz, not clipped.
    /// </summary>
    internal sealed class DsdNeoFrontEnd
    {
        public const double Cutoff6k25 = 3125 + 600, Cutoff12k5 = 6250 + 600;   // channel edge plus half the transition of 1200 Hz

        private readonly Action<float> _feed; private readonly double _rate;
        private readonly float[] _taps, _hi, _hq; private int _at;
        private float _prevI, _prevQ, _prevDisc, _dc; private double _phase;
        private readonly float _dcStep, _scale;

        public DsdNeoFrontEnd(double sampleRateHz, double cutoffHz, Action<float> feed)
        {
            _rate = sampleRateHz; _feed = feed;
            _dcStep = (float)(0.00025 * 48000 / sampleRateHz);
            _scale = (float)(30000.0 / 6000.0 * sampleRateHz / (2 * Math.PI));
            var n = (int)(74 * sampleRateHz / (22 * 1200.0)) | 1; _taps = new float[n]; _hi = new float[n]; _hq = new float[n]; double sum = 0;   // Blackman window design
            for (var k = 0; k < n; k++)
            {
                var x = k - (n - 1) / 2; var h = x == 0 ? 2 * cutoffHz / sampleRateHz : Math.Sin(2 * Math.PI * cutoffHz * x / sampleRateHz) / (Math.PI * x);
                h *= 0.42 - 0.5 * Math.Cos(2 * Math.PI * k / (n - 1)) + 0.08 * Math.Cos(4 * Math.PI * k / (n - 1));
                _taps[k] = (float)h; sum += h;
            }
            for (var k = 0; k < n; k++) _taps[k] /= (float)sum;
        }

        public void Process(ReadOnlySpan<float> i, ReadOnlySpan<float> q)
        {
            var nt = _taps.Length;
            for (var n = 0; n < i.Length; n++)
            {
                _hi[_at] = i[n]; _hq[_at] = q[n]; if (++_at == nt) _at = 0;
                float a = 0, b = 0; var p = _at;
                for (var k = 0; k < nt; k++) { a += _hi[p] * _taps[k]; b += _hq[p] * _taps[k]; if (++p == nt) p = 0; }
                var freq = MathF.Atan2(b * _prevI - a * _prevQ, a * _prevI + b * _prevQ); _prevI = a; _prevQ = b;
                _dc += _dcStep * (freq - _dc);
                var disc = (freq - _dc) * _scale;
                if (_rate == 48000) _feed(disc);
                else
                {
                    var step = _rate / 48000;
                    while (_phase < 1) { _feed(_prevDisc + (float)_phase * (disc - _prevDisc)); _phase += step; }
                    _phase -= 1; _prevDisc = disc;
                }
            }
        }
    }
}
