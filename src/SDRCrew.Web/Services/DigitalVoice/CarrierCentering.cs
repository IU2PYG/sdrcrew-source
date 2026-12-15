using System;

namespace SDRCrew.Web.Services.DigitalVoice
{
    /// <summary>
    /// Automatic frequency correction for the digital voice channel. A transmitter or a dongle a few kHz off pushes part of the signal outside the channel filter, so the error must be removed
    /// <b>before</b> that filter: this class looks at the filtered 48 kHz baseband and says how far the carrier is from the centre, and the caller retunes its mixer by <see cref="CorrectionHz"/>.
    /// Only stretches with a nearly constant amplitude are used (a carrier of an FM / FSK signal; noise alone varies much more), so noise does not move the correction, and the value found is kept
    /// while the channel is silent.
    /// </summary>
    public sealed class CarrierCentering
    {
        public const double LimitHz = 4_000;
        private const int Window = 960;                 // 20 ms at 48 kHz
        private const int WindowsToTrust = 3;           // noise looks like a carrier for one window now and then, hardly for three in a row
        private const int WindowsToForget = 25;         // half a second without carrier: the next transmission is acquired quickly again
        private const double MaxAmplitudeSpread = 1.45; // mean of |x|^4 over (mean of |x|^2)^2: 1 for a constant carrier, 2 for noise

        private double _p2, _p4, _cr, _ci;
        private float _pi, _pq;
        private int _count, _run, _missed, _used;

        /// <summary>How far the carrier is from the tuned frequency; add it to the offset of the mixer.</summary>
        public double CorrectionHz { get; private set; }

        public void Reset() { CorrectionHz = 0; _p2 = _p4 = _cr = _ci = 0; _count = _run = _missed = _used = 0; }

        /// <summary>Feeds one block of the filtered baseband produced with the current correction; true when the correction changed.</summary>
        public bool Process(ReadOnlySpan<float> i, ReadOnlySpan<float> q)
        {
            var before = CorrectionHz;
            for (var n = 0; n < i.Length; n++)
            {
                double p = i[n] * i[n] + q[n] * q[n];
                _p2 += p; _p4 += p * p;
                _cr += i[n] * _pi + q[n] * _pq; _ci += q[n] * _pi - i[n] * _pq;      // x[n] * conj(x[n-1])
                _pi = i[n]; _pq = q[n];
                if (++_count < Window) continue;
                if (_p2 > 0 && _p4 * Window / (_p2 * _p2) < MaxAmplitudeSpread)
                {
                    _missed = 0;
                    if (++_run >= WindowsToTrust)
                    {
                        var residual = Math.Atan2(_ci, _cr) * 48_000 / (2 * Math.PI);
                        var step = Math.Max(0.08, 1.0 / ++_used);                    // the first windows of a transmission move at once, later ones smooth out the data
                        CorrectionHz = Math.Clamp(CorrectionHz + step * residual, -LimitHz, LimitHz);
                    }
                }
                else { _run = 0; if (++_missed >= WindowsToForget) _used = 0; }
                _count = 0; _p2 = _p4 = _cr = _ci = 0;
            }
            return CorrectionHz != before;
        }
    }
}
