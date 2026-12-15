using System;
using System.Threading;

namespace SDRCrew.Web.Services.Dab
{
    /// <summary>
    /// Software gain control for an RTL-SDR (R820T tuner) feeding a DAB decoder. The tuner's own AGC reacts to the whole input and
    /// is known to do badly with DAB (the engine always had to be forced to a fixed manual gain); a fixed gain, in turn, overloads
    /// the front end on a strong multiplex (it syncs but never decodes) and starves a weak one. Measured on a real dongle: the same
    /// multiplex that never resolved at 49.6 dB decodes at 38.6 dB.
    ///
    /// The decision is taken on the raw 8-bit samples of the stream itself, the way other DAB receivers do it: the power of the
    /// samples relative to full scale and the share of samples stuck at 0 or 255. Too strong or clipping -> step down; far too weak
    /// -> step up; in between -> creep up one step when there is room. After a reduction the gain is held for a while so it does not
    /// hunt, and a change is given time to reach the samples (the data already in the TCP pipe still has the old gain).
    /// </summary>
    public sealed class RtlSoftwareAgc
    {
        // tuner gains the R820T accepts, in tenths of dB (rtl_test lists them)
        public static readonly int[] GainTableTenthsDb = { 0, 9, 14, 27, 37, 77, 87, 125, 144, 157, 166, 197, 207, 229, 254, 280, 297, 328, 338, 364, 372, 386, 402, 421, 434, 439, 445, 480, 496 };

        // levels in dB relative to full scale (power of the I and Q bytes around 128)
        public double HighLevelDb { get; init; } = -12;
        public double HysteresisDb { get; init; } = 1;
        public double JumpDistanceDb { get; init; } = 6;
        public double OverloadRatio { get; init; } = 1e-3;
        public double MaxStepDb { get; init; } = 12;
        public int WindowMs { get; init; } = 250;
        public int HoldoffMs { get; init; } = 2000;
        public int SettleMs { get; init; } = 400;
        private double JumpTargetDb => HighLevelDb - 3;

        private readonly int _bytesPerMs;
        private readonly object _lock = new();
        private long _settleLeft, _holdoffLeft;
        private long _count, _clipped;
        private double _sum, _sumSq;
        private readonly double[] _stepDb;            // measured effect of stepping from i to i+1 (table difference until learned)
        private double _levelBeforeStep; private int _stepFrom = -1, _stepDirection;

        private long _lastChangeTick = Environment.TickCount64;
        /// <summary>Milliseconds since the gain was last changed (or the control started): how long the stream has been steady.</summary>
        public long QuietMilliseconds => Environment.TickCount64 - Volatile.Read(ref _lastChangeTick);
        public double LevelDb { get; private set; } = -100;
        public double ClippedRatio { get; private set; }

        public RtlSoftwareAgc(int sampleRateHz = 2_048_000)
        {
            _bytesPerMs = sampleRateHz * 2 / 1000;
            _stepDb = new double[GainTableTenthsDb.Length];
            for (var i = 0; i + 1 < _stepDb.Length; i++) _stepDb[i] = (GainTableTenthsDb[i + 1] - GainTableTenthsDb[i]) / 10.0;
            GainChanged();
        }

        /// <summary>Index of the table entry nearest to (not above) the given gain.</summary>
        public static int IndexForGain(double gainDb)
        {
            var best = 0;
            for (var i = 0; i < GainTableTenthsDb.Length; i++) if (GainTableTenthsDb[i] / 10.0 <= gainDb + 1e-6) best = i;
            return best;
        }

        /// <summary>Raw interleaved unsigned 8-bit I/Q, straight from the socket (called from the reader's thread).</summary>
        public void Process(byte[] raw, int length)
        {
            lock (_lock)
            {
                var start = 0;
                if (_settleLeft > 0)
                {
                    var skip = (int)Math.Min(_settleLeft, length);
                    _settleLeft -= skip; start = skip;
                }
                double sum = 0, sumSq = 0; long clipped = 0;
                for (var i = start; i < length; i++)
                {
                    var b = raw[i];
                    var v = b - 128;
                    sum += v; sumSq += (double)v * v;
                    if (b == 0 || b == 255) clipped++;
                }
                var n = length - start;
                _sum += sum; _sumSq += sumSq; _clipped += clipped; _count += n;
                if (_holdoffLeft > 0) _holdoffLeft = Math.Max(0, _holdoffLeft - length);
            }
        }

        /// <summary>The gain was changed from outside: forget what was measured and wait for the new gain to reach the samples.</summary>
        public void GainChanged()
        {
            lock (_lock)
            {
                _settleLeft = (long)SettleMs * _bytesPerMs;
                _count = 0; _sum = 0; _sumSq = 0; _clipped = 0;
            }
        }

        /// <summary>Takes the measurement of the last window (if a full one is ready) and returns the gain index to use next.</summary>
        public int NextGainIndex(int current)
        {
            double level, clippedRatio;
            lock (_lock)
            {
                if (_count < (long)WindowMs * _bytesPerMs) return current;
                var mean = _sum / _count;
                var variance = Math.Max(0, _sumSq / _count - mean * mean);
                level = variance > 0 ? 10 * Math.Log10(variance / (128.0 * 128.0)) : -100;
                clippedRatio = (double)_clipped / _count;
                _count = 0; _sum = 0; _sumSq = 0; _clipped = 0;
            }
            LevelDb = level; ClippedRatio = clippedRatio;

            // learn what the step we just made really did (the table is only nominal, up to a few dB off)
            if (_stepFrom >= 0 && clippedRatio < 1e-4)
                _stepDb[_stepFrom] = Math.Clamp((level - _levelBeforeStep) * _stepDirection, 0, MaxStepDb);

            var max = GainTableTenthsDb.Length - 1;
            var next = current;
            var gainDb = GainTableTenthsDb[current] / 10.0;
            if (level > HighLevelDb + JumpDistanceDb)
            {
                next = Math.Min(IndexForGain(gainDb - (level - JumpTargetDb)), current - 1);
            }
            else if (level > HighLevelDb || clippedRatio > OverloadRatio)
            {
                next = current - 1;
            }
            else if (level < JumpTargetDb - JumpDistanceDb)
            {
                // far too weak: jump, but only after the hold-off (a reduction was just made for a reason)
                if (_holdoffLeft == 0) next = Math.Max(IndexForGain(gainDb + (JumpTargetDb - level)), current + 1);
            }
            else if (_holdoffLeft == 0 && current < max)
            {
                var step = _stepDb[current];
                if (level + step <= HighLevelDb - HysteresisDb) next = current + 1;
            }
            next = Math.Clamp(next, 0, max);

            if (next != current)
            {
                _levelBeforeStep = level;
                Volatile.Write(ref _lastChangeTick, Environment.TickCount64);
                if (Math.Abs(next - current) == 1) { _stepFrom = Math.Min(current, next); _stepDirection = next > current ? 1 : -1; }
                else _stepFrom = -1;
                if (next < current) lock (_lock) { _holdoffLeft = (long)HoldoffMs * _bytesPerMs; }
                GainChanged();
            }
            else _stepFrom = -1;
            return next;
        }
    }
}
