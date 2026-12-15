using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Sonde.Native
{
    /// <summary>
    /// Frame finder for 2-level FSK on FM-demodulated samples: it slices the stream at several symbol phases at once, looks for a sync word (up to 64 bits, tolerating some errors, in either polarity),
    /// and hands over the bits that follow it, read at the phase with the widest eye. Used by the radiosonde decoders whose frames start with a fixed word.
    /// </summary>
    public sealed class FskFramer
    {
        /// <summary>The bits after the sync word (one value 0/1 per element, polarity already corrected, in the order they were sent) and the polarity found.</summary>
        public event Action<byte[], bool>? Frame;
        /// <summary>Gain of the symbol timing loop used while a frame is read (0 = none): the sampling point follows the clock of the sonde.</summary>
        public double TrackGain { get; set; } = 0.12;

        private const int Phases = 8;
        private readonly double _sps; private readonly ulong _sync, _mask; private readonly int _syncBits, _frameBits, _tolerance;
        private readonly List<float> _y = new(); private long _base;
        private readonly double[] _next = new double[Phases]; private readonly ulong[] _sr = new ulong[Phases]; private readonly long[] _count = new long[Phases];
        private float _lp, _dc; private readonly float _lpA, _dcA;
        private struct Candidate { public double Start; public bool Inverted; public double Metric; public int Errors; }
        private readonly List<Candidate> _pending = new(); private double _blockedUntil;

        /// <param name="sync">the sync word as sent, the first bit sent being the most significant of the <paramref name="syncBits"/></param>
        /// <param name="frameBits">how many bits follow the sync word</param>
        /// <param name="dcSymbols">time constant of the baseline removal; longer for frames with long runs of equal bits</param>
        public FskFramer(double sampleRate, double baud, ulong sync, int syncBits, int frameBits, int tolerance, double lowPassHz, double dcSymbols = 8)
        {
            _sps = sampleRate / baud; if (_sps < 3) throw new ArgumentException("at least 3 samples per symbol are needed");
            _sync = sync; _syncBits = syncBits; _frameBits = frameBits; _tolerance = tolerance; _mask = syncBits >= 64 ? ulong.MaxValue : (1UL << syncBits) - 1;
            _lpA = (float)(1 - Math.Exp(-2 * Math.PI * lowPassHz / sampleRate));
            _dcA = (float)(1 - Math.Exp(-1 / (dcSymbols * _sps)));
            for (var j = 0; j < Phases; j++) _next[j] = _sps * j / Phases;
        }

        public void Process(ReadOnlySpan<float> fm)
        {
            foreach (var v in fm) { _lp += _lpA * (v - _lp); _dc += _dcA * (_lp - _dc); _y.Add(_lp - _dc); }
            Detect(); Finish(); Trim();
        }

        private float At(double pos)
        {
            var i = (long)Math.Floor(pos) - _base; var f = (float)(pos - Math.Floor(pos));
            if (i < 0 || i + 1 >= _y.Count) return 0;
            return _y[(int)i] * (1 - f) + _y[(int)i + 1] * f;
        }

        private void Detect()
        {
            var end = _base + _y.Count - 2;
            for (var j = 0; j < Phases; j++)
            {
                while (_next[j] < end)
                {
                    var pos = _next[j]; _next[j] += _sps;
                    _sr[j] = (_sr[j] << 1) | (At(pos) > 0 ? 1UL : 0UL); _count[j]++;
                    if (_count[j] < _syncBits || pos < _blockedUntil) continue;
                    var errs = System.Numerics.BitOperations.PopCount((_sr[j] ^ _sync) & _mask);
                    bool inv; if (errs <= _tolerance) inv = false; else if (errs >= _syncBits - _tolerance) inv = true; else continue;
                    double m = 0; for (var k = 0; k < _syncBits; k++) m += Math.Abs(At(pos - k * _sps));
                    _pending.Add(new Candidate { Start = pos + _sps, Inverted = inv, Metric = m / _syncBits, Errors = inv ? _syncBits - errs : errs });
                }
            }
        }

        private void Finish()
        {
            var end = _base + _y.Count - 2;
            // the candidates around one sync word (all phases, and near misses a few symbols away) form a group: the one with the fewest bit errors, then the widest eye, is the frame
            var window = 1.5 * _syncBits * _sps;
            while (_pending.Count > 0)
            {
                var first = _pending.Min(c => c.Start);
                if (end < first + window) return;
                var group = _pending.Where(c => c.Start <= first + window).ToList();
                var best = group.OrderBy(c => c.Errors).ThenByDescending(c => c.Metric).First();
                if (end < best.Start + (_frameBits + 1) * _sps) return;
                _pending.RemoveAll(c => c.Start <= first + window);
                var bits = new byte[_frameBits]; var pos = best.Start;
                for (var i = 0; i < _frameBits; i++)
                {
                    var v = Soft(pos); var b = v > 0 ? 1 : 0; if (best.Inverted) b ^= 1; bits[i] = (byte)b;
                    if (TrackGain > 0)
                    {
                        // timing recovery: a zero crossing between this symbol and the next should lie half a symbol away; move the sampling point by the error
                        var nx = Soft(pos + _sps);
                        if ((v > 0) != (nx > 0)) { var tz = pos + _sps * v / (v - nx); pos += TrackGain * (tz - (pos + _sps / 2)); }
                    }
                    pos += _sps;
                }
                Frame?.Invoke(bits, best.Inverted);
            }
        }

        /// <summary>The level around a symbol centre: a short weighted average (a cheap integrate and dump) so that noise matters less than at a single point.</summary>
        private float Soft(double pos) { var d = _sps / 4; return 0.25f * At(pos - d) + 0.5f * At(pos) + 0.25f * At(pos + d); }

        private void Trim()
        {
            var keep = (long)Math.Floor(_next.Min()) - (long)((_syncBits + 8) * _sps * 2);
            if (_pending.Count > 0) keep = Math.Min(keep, (long)(_pending.Min(c => c.Start) - (_syncBits + 8) * _sps));
            var drop = (int)Math.Max(0, keep - _base);
            if (drop > 50000) { _y.RemoveRange(0, drop); _base += drop; }
        }
    }
}
