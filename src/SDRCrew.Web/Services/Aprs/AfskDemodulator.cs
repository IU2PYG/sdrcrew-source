using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Aprs
{
    /// <summary>
    /// Bell 202 AFSK (1200 Bd, mark 1200 Hz / space 2200 Hz) demodulator + HDLC deframer for APRS audio, written for the
    /// flat discriminator audio of rtl_fm. Several "slicers" run side by side with different mark/space balance (an FM
    /// discriminator makes the 2200 Hz tone louder than the 1200 Hz one, and the right balance depends on the transmitter):
    /// each has its own clock recovery and deframer, and a frame is accepted as soon as any of them gets a good CRC.
    /// </summary>
    public sealed class AfskDemodulator
    {
        private const double MarkHz = 1200, SpaceHz = 2200, Baud = 1200;
        private static readonly double[] SlicerGains = { 0.45, 0.6, 0.8, 1.0, 1.25, 1.6, 2.2 };

        private readonly int _fs;
        private readonly int _win;                // correlation window = one bit period (samples)
        private readonly double[,] _prod;         // [4, win] ring of the last products
        private readonly double[] _sums = new double[4];
        private int _pos;
        private long _n;
        private readonly Slicer[] _slicers;
        private readonly Dictionary<ulong, long> _recent = new();

        /// <summary>A frame whose CRC is good (without the two CRC bytes), reported once per transmission.</summary>
        public event Action<byte[]>? FrameDecoded;

        public AfskDemodulator(int sampleRate = 22050)
        {
            _fs = sampleRate;
            _win = Math.Max(4, (int)Math.Round(sampleRate / Baud));
            _prod = new double[4, _win];
            _slicers = new Slicer[SlicerGains.Length];
            for (var i = 0; i < _slicers.Length; i++) _slicers[i] = new Slicer(SlicerGains[i], sampleRate, OnFrame);
        }

        private double _markPhase, _spacePhase;

        public void Process(ReadOnlySpan<float> samples)
        {
            var markStep = 2 * Math.PI * MarkHz / _fs;
            var spaceStep = 2 * Math.PI * SpaceHz / _fs;
            foreach (var x in samples)
            {
                _markPhase += markStep; if (_markPhase > Math.PI * 2) _markPhase -= Math.PI * 2;
                _spacePhase += spaceStep; if (_spacePhase > Math.PI * 2) _spacePhase -= Math.PI * 2;
                var p0 = x * Math.Cos(_markPhase);
                var p1 = x * Math.Sin(_markPhase);
                var p2 = x * Math.Cos(_spacePhase);
                var p3 = x * Math.Sin(_spacePhase);
                _sums[0] += p0 - _prod[0, _pos]; _prod[0, _pos] = p0;
                _sums[1] += p1 - _prod[1, _pos]; _prod[1, _pos] = p1;
                _sums[2] += p2 - _prod[2, _pos]; _prod[2, _pos] = p2;
                _sums[3] += p3 - _prod[3, _pos]; _prod[3, _pos] = p3;
                _pos = (_pos + 1) % _win;
                _n++;

                var mark = Math.Sqrt(_sums[0] * _sums[0] + _sums[1] * _sums[1]);
                var space = Math.Sqrt(_sums[2] * _sums[2] + _sums[3] * _sums[3]);
                foreach (var s in _slicers) s.Feed(mark - s.Gain * space > 0);
            }
            // the running sums slowly accumulate rounding error: rebuild them now and then
            if ((_n & 0xFFFFF) < samples.Length) RebuildSums();
        }

        private void RebuildSums()
        {
            for (var k = 0; k < 4; k++)
            {
                double sum = 0;
                for (var i = 0; i < _win; i++) sum += _prod[k, i];
                _sums[k] = sum;
            }
        }

        private void OnFrame(byte[] frame)
        {
            // the same transmission is usually decoded by several slicers within a few samples of each other
            var hash = 1469598103934665603UL;
            foreach (var b in frame) { hash ^= b; hash *= 1099511628211UL; }
            if (_recent.TryGetValue(hash, out var at) && _n - at < _fs / 2) return;
            _recent[hash] = _n;
            if (_recent.Count > 64)
            {
                var old = new List<ulong>();
                foreach (var kv in _recent) if (_n - kv.Value > _fs * 5L) old.Add(kv.Key);
                foreach (var k in old) _recent.Remove(k);
            }
            FrameDecoded?.Invoke(frame);
        }

        // ---------------------------------------------------------------------------------------------------------
        private sealed class Slicer
        {
            private const int MaxFrame = 330;
            private readonly Action<byte[]> _emit;
            private readonly int _pllStep;
            private int _pll;
            private bool _prevData, _prevRaw;
            private int _lockedBits;

            // HDLC state
            private int _pat, _oacc, _olen, _len;
            private bool _open;
            private readonly byte[] _buf = new byte[MaxFrame];

            public double Gain { get; }

            public Slicer(double gain, int fs, Action<byte[]> emit)
            {
                Gain = gain;
                _emit = emit;
                _pllStep = unchecked((int)Math.Round(4294967296.0 * Baud / fs));
            }

            public void Feed(bool data)
            {
                var previous = _pll;
                _pll = unchecked(_pll + _pllStep);
                if (_pll < 0 && previous > 0) // wrapped: sample in the middle of the bit
                    Bit(data);
                if (data != _prevData)
                    _pll = (int)(_pll * (_lockedBits > 4 ? 0.89 : 0.74)); // pull the clock towards the transition
                _prevData = data;
            }

            private void Bit(bool raw)
            {
                // NRZI: no change = 1
                var bit = raw == _prevRaw;
                _prevRaw = raw;
                _lockedBits = Math.Min(_lockedBits + 1, 1000);
                _pat = (_pat >> 1) | (bit ? 0x80 : 0);

                if (_pat == 0x7E)
                {

                    if (_open && _olen == 7 && _len >= 17) Finish();
                    _open = true; _len = 0; _olen = 0; _oacc = 0;
                    return;
                }
                if (_pat == 0xFE) { _open = false; _lockedBits = 0; return; }   // 7 ones: abort
                if (!_open) return;
                if ((_pat & 0xFC) == 0x7C) return;                              // stuffed zero after five ones

                _oacc = (_oacc >> 1) | (bit ? 0x80 : 0);
                _olen++;
                if (_olen == 8)
                {
                    if (_len < MaxFrame) _buf[_len++] = (byte)_oacc; else _open = false;
                    _olen = 0;
                }
            }

            private void Finish()
            {
                // the frame ends with the 2-byte FCS: the CRC over data + FCS has the fixed value 0x0F47 (0xF0B8 before the final inversion)
                if (Crc16(_buf, _len) != 0x0F47) return;
                var frame = new byte[_len - 2];
                Array.Copy(_buf, frame, frame.Length);
                _emit(frame);
            }
        }

                public static ushort Crc16(byte[] data, int length)
        {
            var crc = 0xFFFF;
            for (var i = 0; i < length; i++)
            {
                crc ^= data[i];
                for (var b = 0; b < 8; b++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x8408 : crc >> 1;
            }
            return (ushort)(crc ^ 0xFFFF);
        }
    }
}
