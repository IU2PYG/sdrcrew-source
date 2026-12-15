using System;
using System.Collections.Generic;
using System.Numerics;

namespace SDRCrew.Web.Services.Meteor
{
    /// <summary>One echo heard from a meteor trail (or something else that reflects the transmitter: an aircraft, a satellite).</summary>
    public sealed class MeteorPing
    {
        public DateTime TimeUtc { get; init; }
        public double DurationSec { get; init; }
        /// <summary>Strength of the echo above the noise of its own frequency, dB.</summary>
        public double PeakDb { get; init; }
        /// <summary>Frequency of the echo at its strongest, relative to the tuned carrier, Hz (Doppler plus the dongle's frequency error).</summary>
        public double OffsetHz { get; init; }
        /// <summary>How far the echo's frequency moved while it lasted, Hz.</summary>
        public double DriftHz { get; init; }
        /// <summary>A meteor trail echo is short; a long one is an aircraft or a satellite.</summary>
        public bool IsMeteor => DurationSec <= MeteorDetector.MaxMeteorSeconds;
    }

    /// <summary>
    /// Finds the echoes of a distant continuous transmitter (the GRAVES radar, 143.050 MHz) in a narrow slice of spectrum around it. The
    /// signal comes as complex baseband at 6 kS/s centred on the carrier; 1024-point spectra every 85 ms are averaged over four frames, and each
    /// frequency is compared with its own long-term level, so a steady carrier or a whistle is learnt and only what appears is reported.
    /// </summary>
    public sealed class MeteorDetector
    {
        public const int SampleRate = 6000;
        public const int FftSize = 1024;
        public const int Hop = FftSize / 2;
        public const double MaxMeteorSeconds = 15;
        private const int Average = 4;
        private const double HopSeconds = Hop / (double)SampleRate;
        private const double BinHz = SampleRate / (double)FftSize;

        private readonly Complex[] _fft = new Complex[FftSize];
        private readonly double[] _win = new double[FftSize];
        private readonly Complex[] _ring = new Complex[FftSize];
        private int _ringPos, _sinceFrame;
        private readonly double[][] _frames = new double[Average][];
        private int _frameCount;
        private readonly double[] _smooth = new double[FftSize];
        private readonly double[] _baseline = new double[FftSize];
        private bool _baselineReady;
        private readonly double[] _learn = new double[FftSize];
        private int _learned;
        private const int LearnFrames = (int)(20 / HopSeconds);
        private long _frameIndex;

        // detection
        private int _aboveRun, _belowRun;
        private bool _active;
        private double _peakRatio, _peakHz, _firstHz;
        private long _startFrame, _lastAboveFrame;
        private DateTime _startTime;
        private double _lastHz;

        /// <summary>Search range around the carrier, Hz either side.</summary>
        public double SearchHz { get; set; } = 1000;
        /// <summary>An echo must be this much above the level of its frequency, dB.</summary>
        public double ThresholdDb { get; set; } = 10;
        public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

        public event Action<MeteorPing>? Ping;
        /// <summary>The spectrum of the last frame within ±<see cref="DisplayHz"/>, in dB above the noise of each frequency (for the waterfall).</summary>
        public event Action<float[]>? Row;

        public const int DisplayHz = 500;
        public static int DisplayBins => 2 * (int)(DisplayHz / BinHz) + 1;
        public bool Active => _active;

        public MeteorDetector()
        {
            for (var i = 0; i < FftSize; i++) _win[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FftSize - 1));
            for (var i = 0; i < Average; i++) _frames[i] = new double[FftSize];
        }

        public void Reset() { _baselineReady = false; Array.Clear(_learn); _learned = 0; _frameCount = 0; _active = false; _aboveRun = _belowRun = 0; _sinceFrame = 0; Array.Clear(_ring); }

        public void Process(float[] re, float[] im, int n)
        {
            for (var i = 0; i < n; i++)
            {
                _ring[_ringPos] = new Complex(re[i], im[i]);
                _ringPos = (_ringPos + 1) % FftSize;
                if (++_sinceFrame == Hop) { _sinceFrame = 0; Frame(); }
            }
        }

        private void Frame()
        {
            for (var i = 0; i < FftSize; i++) _fft[i] = _ring[(_ringPos + i) % FftSize] * _win[i];
            Fft.Forward(_fft);
            var cur = _frames[(int)(_frameIndex % Average)];
            for (var b = 0; b < FftSize; b++) cur[b] = _fft[b].Real * _fft[b].Real + _fft[b].Imaginary * _fft[b].Imaginary;
            _frameIndex++;
            if (++_frameCount < Average) return;
            for (var b = 0; b < FftSize; b++)
            {
                double s = 0;
                for (var k = 0; k < Average; k++) s += _frames[k][b];
                _smooth[b] = s / Average;
            }
            if (!_baselineReady)
            {
                // the first seconds only learn the level of every frequency (a single spectrum is too noisy to be a reference)
                for (var b = 0; b < FftSize; b++) _learn[b] += _smooth[b];
                if (++_learned >= LearnFrames)
                {
                    for (var b = 0; b < FftSize; b++) _baseline[b] = Math.Max(_learn[b] / _learned, 1e-12);
                    Array.Clear(_learn); _learned = 0; _baselineReady = true;
                }
                return;
            }

            // each frequency against its own long-term level; the level is not updated while an echo is going on, and not from values far above it
            var searchBins = (int)(SearchHz / BinHz);
            var thr = Math.Pow(10, ThresholdDb / 10);
            var maxR = 0.0; var maxBin = 0;
            for (var o = -searchBins; o <= searchBins; o++)
            {
                var b = (o + FftSize) % FftSize;
                var r = _smooth[b] / _baseline[b];
                if (r > maxR) { maxR = r; maxBin = o; }
            }
            var alpha = HopSeconds / 40.0;
            for (var b = 0; b < FftSize; b++)
            {
                var r = _smooth[b] / _baseline[b];
                if (!_active && r < 3) _baseline[b] += (_smooth[b] - _baseline[b]) * alpha;
                else if (r < 1) _baseline[b] += (_smooth[b] - _baseline[b]) * alpha * 4;     // always follow it down
            }

            // the waterfall row
            var half = (int)(DisplayHz / BinHz);
            var row = new float[2 * half + 1];
            for (var o = -half; o <= half; o++)
                row[o + half] = (float)(10 * Math.Log10(Math.Max(_smooth[(o + FftSize) % FftSize] / _baseline[(o + FftSize) % FftSize], 1e-6)));
            Row?.Invoke(row);

            // peak frequency with a parabola through the three bins
            double hz = maxBin * BinHz;
            {
                var bm = (maxBin - 1 + FftSize) % FftSize; var b0 = (maxBin + FftSize) % FftSize; var bp = (maxBin + 1 + FftSize) % FftSize;
                double ym = Math.Log(_smooth[bm] + 1e-20), y0 = Math.Log(_smooth[b0] + 1e-20), yp = Math.Log(_smooth[bp] + 1e-20);
                var den = ym - 2 * y0 + yp;
                if (Math.Abs(den) > 1e-9) hz += 0.5 * (ym - yp) / den * BinHz;
            }

            if (!_active)
            {
                _aboveRun = maxR > thr ? _aboveRun + 1 : 0;
                if (_aboveRun >= 2)
                {
                    _active = true; _belowRun = 0;
                    _startFrame = _frameIndex - _aboveRun; _lastAboveFrame = _frameIndex;
                    _startTime = Clock() - TimeSpan.FromSeconds((_aboveRun + Average) * HopSeconds);
                    _peakRatio = maxR; _peakHz = hz; _firstHz = hz; _lastHz = hz;
                }
            }
            else
            {
                // the echo is followed around its last frequency: it fades in place and drifts slowly
                var lb = (int)Math.Round(_lastHz / BinHz);
                var localR = 0.0; var localBin = lb;
                for (var o = lb - 4; o <= lb + 4; o++)
                {
                    var rr = _smooth[(o + FftSize) % FftSize] / _baseline[(o + FftSize) % FftSize];
                    if (rr > localR) { localR = rr; localBin = o; }
                }
                if (localR > 3)
                {
                    _lastAboveFrame = _frameIndex; _belowRun = 0; _lastHz = localBin * BinHz;
                    if (localR > _peakRatio) { _peakRatio = localR; _peakHz = localBin * BinHz; }
                }
                else _belowRun++;
                var length = (_frameIndex - _startFrame) * HopSeconds;
                if (_belowRun >= 4 || length > 90)
                {
                    _active = false; _aboveRun = 0;
                    var duration = (_lastAboveFrame - _startFrame) * HopSeconds + Average * HopSeconds;
                    if (duration >= 0.15)
                        Ping?.Invoke(new MeteorPing { TimeUtc = _startTime, DurationSec = duration, PeakDb = 10 * Math.Log10(_peakRatio), OffsetHz = _peakHz, DriftHz = _lastHz - _firstHz });
                }
            }
        }
    }
}
