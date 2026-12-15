using System;
using System.Text;
using SDRCrew.Web.Services.Dsp;
using SDRCrew.Web.Services.Modes;

namespace SDRCrew.Web.Services.Vor
{
    public enum NavSignal { None, Vor, Localizer }

    /// <summary>What the receiver measured in the last second of one navigation channel (108-118 MHz).</summary>
    public sealed class NavReport
    {
        public NavSignal Kind { get; init; }
        /// <summary>Carrier level, dB relative to the full scale of the 8-bit samples.</summary>
        public double CarrierDb { get; init; }
        /// <summary>Radial of the receiver from the station, degrees (magnetic, clockwise from north); only for a VOR.</summary>
        public double? RadialDeg { get; init; }
        /// <summary>Depth of the 30 Hz variable signal and deviation of the 9960 Hz reference subcarrier (a VOR: about 30 % and 480 Hz).</summary>
        public double Depth30 { get; init; }
        public double DeviationHz { get; init; }
        public double SubcarrierDepth { get; init; }
        /// <summary>Depth of the 90 and 150 Hz tones of a localizer (each about 20 % on the course line).</summary>
        public double Depth90 { get; init; }
        public double Depth150 { get; init; }
        /// <summary>Difference in depth of modulation, 90 Hz minus 150 Hz (percent of full modulation): positive = left of the course line.</summary>
        public double DdmPercent => (Depth90 - Depth150) * 100;
        public string Ident { get; init; } = "";
        public DateTime Time { get; init; } = DateTime.Now;
    }

    /// <summary>
    /// Receiver of one VOR or ILS localizer channel, from the unsigned 8-bit IQ of a dongle tuned a little off the carrier. The carrier
    /// is AM-detected; from the modulation a VOR gives its radial (the phase difference between the 30 Hz AM signal that rotates with
    /// the bearing and the 30 Hz tone that frequency-modulates a 9960 Hz subcarrier), a localizer gives the 90 and 150 Hz depths, and
    /// both give the Morse identification (1020 Hz).
    /// </summary>
    public sealed class VorIlsReceiver
    {
        public const int InputRate = 240_000;          // dongle sample rate
        public const int OffsetHz = 40_000;            // the carrier is tuned this far from the centre (away from the DC spike)
        public const int Rate = 24_000;                // after the channel filter: one report per second = 24000 samples
        private const int Window = Rate;

        private readonly ChannelDownconverter _down = new(InputRate, OffsetHz, boxcar: 5, firDecimation: 2, cutoffHz: 12_500, taps: 63);
        private readonly float[] _re = new float[InputRate / 10 / 10 + 8], _im = new float[InputRate / 10 / 10 + 8];

        private const double CarrierAlpha = 0.0005;     // the carrier level is followed with a time constant of about 80 ms
        private double _carrier;
        private bool _carrierKnown;

        private readonly MorseKeyer _keyer = new(Rate);
        private DateTime _lastIdentAt = DateTime.MinValue;

        // subcarrier branch: mixed down to zero, low-passed
        private readonly Biquad _sub1I = Biquad.LowPass(2500, Rate), _sub1Q = Biquad.LowPass(2500, Rate), _sub2I = Biquad.LowPass(2500, Rate), _sub2Q = Biquad.LowPass(2500, Rate);
        private double _subPhase, _prevSubRe, _prevSubIm;

        // projections over the 1 s window
        private int _n;
        private double _varRe, _varIm, _refRe, _refIm, _a90Re, _a90Im, _a150Re, _a150Im, _subMag, _levelSum;
        private int _subCount;

        public event Action<NavReport>? Report;
        /// <summary>The Morse identification decoded so far (the most recent complete one).</summary>
        public string Ident => _identShown;
        public string IdentDiagnostic => _keyer.LastRaw;
        private string _identShown = "";

        private readonly double _refPhaseFix, _carrierPhaseLead;

        public VorIlsReceiver()
        {
            _keyer.Decoded += _ => { _identShown = _keyer.Best; _lastIdentAt = DateTime.Now; };
            // delay of the two low-pass sections of the subcarrier branch at 30 Hz, in samples, plus half a sample for the phase step
            var delay = 2 * _sub1I.GroupDelaySamples(2 * Math.PI * 30 / Rate) + 0.5;
            _refPhaseFix = 2 * Math.PI * 30 / Rate * delay;
            var z1 = new System.Numerics.Complex(Math.Cos(2 * Math.PI * 30 / Rate), -Math.Sin(2 * Math.PI * 30 / Rate));
            _carrierPhaseLead = (1 - CarrierAlpha / (1 - (1 - CarrierAlpha) * z1)).Phase;
        }

        public void Reset()
        {
            _carrierKnown = false; _n = 0; _subCount = 0;
            _varRe = _varIm = _refRe = _refIm = _a90Re = _a90Im = _a150Re = _a150Im = _subMag = _levelSum = 0;
            _keyer.Reset(); _identShown = "";
        }

        /// <summary>Takes IQ as the dongle delivers it (unsigned 8 bit); `frames` = number of IQ pairs.</summary>
        public void Process(byte[] iq, int frames)
        {
            var offset = 0;
            // the downconverter output buffers hold at most 2400 samples per call: feed in slices
            const int slice = 20_000;
            var tmp = _slice ??= new byte[slice * 2];
            while (offset < frames)
            {
                var c = Math.Min(slice, frames - offset);
                Buffer.BlockCopy(iq, offset * 2, tmp, 0, c * 2);
                var n = _down.Process(tmp, c, _re, _im);
                for (var i = 0; i < n; i++) Sample(_re[i], _im[i]);
                offset += c;
            }
            if (DateTime.Now - _lastIdentAt > TimeSpan.FromSeconds(75)) _identShown = "";
        }
        private byte[]? _slice;

        private void Sample(double re, double im)
        {
            var a = Math.Sqrt(re * re + im * im);
            if (!_carrierKnown) { _carrier = a; _carrierKnown = true; }
            _carrier += (a - _carrier) * CarrierAlpha;
            var m = _carrier > 1e-9 ? a / _carrier - 1 : 0;

            _keyer.Feed(m);

            // 30 Hz variable (AM), 90 and 150 Hz tones: projections over whole cycles
            var w = 2 * Math.PI * _n / Rate;
            double c30 = Math.Cos(30 * w), s30 = Math.Sin(30 * w);
            _varRe += m * c30; _varIm -= m * s30;
            _a90Re += m * Math.Cos(90 * w); _a90Im -= m * Math.Sin(90 * w);
            _a150Re += m * Math.Cos(150 * w); _a150Im -= m * Math.Sin(150 * w);

            // 9960 Hz subcarrier: down to zero, low-pass, frequency = phase step
            _subPhase += 2 * Math.PI * 9960 / Rate;
            if (_subPhase > 2 * Math.PI) _subPhase -= 2 * Math.PI;
            var si = _sub2I.Process(_sub1I.Process(m * Math.Cos(_subPhase)));
            var sq = _sub2Q.Process(_sub1Q.Process(-m * Math.Sin(_subPhase)));
            var mag = Math.Sqrt(si * si + sq * sq);
            if (_n > 2000)
            {
                _subMag += mag; _subCount++;
                if (mag > 0.01)
                {
                    var dphi = Math.Atan2(sq * _prevSubRe - si * _prevSubIm, si * _prevSubRe + sq * _prevSubIm);
                    var dev = dphi * Rate / (2 * Math.PI);
                    _refRe += dev * c30; _refIm -= dev * s30;
                }
            }
            _prevSubRe = si; _prevSubIm = sq;
            _levelSum += a;

            if (++_n == Window) Finish();
        }

        private void Finish()
        {
            var N = (double)Window;
            var d30 = 2 * Math.Sqrt(_varRe * _varRe + _varIm * _varIm) / N;
            var d90 = 2 * Math.Sqrt(_a90Re * _a90Re + _a90Im * _a90Im) / N;
            var d150 = 2 * Math.Sqrt(_a150Re * _a150Re + _a150Im * _a150Im) / N;
            var subDepth = _subCount > 0 ? 2 * _subMag / _subCount : 0;
            var nRef = Math.Max(1, _subCount);
            var dev = 2 * Math.Sqrt(_refRe * _refRe + _refIm * _refIm) / nRef;
            var level = _levelSum / N;

            var vor = d30 > 0.12 && subDepth > 0.12 && dev is > 120 and < 900;
            var loc = !vor && d90 > 0.06 && d150 > 0.06 && subDepth < 0.08;
            double? radial = null;
            if (vor)
            {
                // following the carrier makes a high-pass of the detected signal: it turns the 30 Hz phase forward a little, taken back here
                var phVar = Math.Atan2(_varIm, _varRe) - _carrierPhaseLead;
                // the reference passes the subcarrier filters (and the one-sample phase difference), so it is late by their delay at 30 Hz
                var phRef = Math.Atan2(_refIm, _refRe) + _refPhaseFix;
                // the variable phase lags the reference by the bearing: they are in phase at magnetic north
                radial = ((phRef - phVar) * 180 / Math.PI % 360 + 360) % 360;
            }
            Report?.Invoke(new NavReport
            {
                Kind = vor ? NavSignal.Vor : loc ? NavSignal.Localizer : NavSignal.None,
                CarrierDb = level > 0 ? 20 * Math.Log10(level) : -120,
                RadialDeg = radial, Depth30 = d30, DeviationHz = dev, SubcarrierDepth = subDepth,
                Depth90 = d90, Depth150 = d150, Ident = _identShown,
            });

            _n = 0; _subCount = 0;
            _varRe = _varIm = _refRe = _refIm = _a90Re = _a90Im = _a150Re = _a150Im = _subMag = _levelSum = 0;
        }

        /// <summary>Second-order low-pass (Butterworth) filter.</summary>
        private sealed class Biquad
        {
            private double _b0, _b1, _b2, _a1, _a2, _z1, _z2;

            public static Biquad LowPass(double fc, double fs)
            {
                var w = 2 * Math.PI * fc / fs; var cw = Math.Cos(w); var alpha = Math.Sin(w) / (2 * 0.70710678);
                var a0 = 1 + alpha;
                return new Biquad { _b0 = (1 - cw) / 2 / a0, _b1 = (1 - cw) / a0, _b2 = (1 - cw) / 2 / a0, _a1 = -2 * cw / a0, _a2 = (1 - alpha) / a0 };
            }

            /// <summary>Group delay in samples at the angular frequency w (radians per sample), from the phase of the response.</summary>
            public double GroupDelaySamples(double w)
            {
                double Phase(double ww)
                {
                    var z1 = new System.Numerics.Complex(Math.Cos(ww), -Math.Sin(ww));      // z^-1
                    var z2 = z1 * z1;
                    var h = (_b0 + _b1 * z1 + _b2 * z2) / (1 + _a1 * z1 + _a2 * z2);
                    return h.Phase;
                }
                const double d = 1e-4;
                return -(Phase(w + d) - Phase(w - d)) / (2 * d);
            }

            public double Process(double x)
            {
                var y = _b0 * x + _z1;
                _z1 = _b1 * x - _a1 * y + _z2;
                _z2 = _b2 * x - _a2 * y;
                return y;
            }
        }
    }
}
