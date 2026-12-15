using System;
using System.Collections.Generic;
using SDRCrew.Web.Services.Dsp;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// 9600 baud G3RUH packet radio (the "9k6" of amateur satellites and cubesats): FSK/GMSK -> FM discriminator -> slicer and clock
    /// recovery -> self-synchronising descrambler (1 + x^12 + x^17) -> NRZI -> HDLC -> CRC-16. Takes the raw 8-bit IQ of the dongle
    /// (2.048 MS/s by default), picks the channel at the tuned frequency (the Doppler is followed by retuning) and delivers AX.25
    /// frames with a good CRC. Several slicers with different thresholds run side by side, as a drifting transmitter is never
    /// centred. The descrambler and NRZI make the result independent of the signal polarity.
    /// </summary>
    public sealed class G3ruhDemodulator
    {
        private const int Baud = 9600;
        private static readonly double[] ThresholdOffsets = { 0, -0.4, 0.4 };
        private static readonly double[] Inertias = { 0.6, 0.8, 0.92 };

        private readonly int _fs;
        private readonly ChannelDownconverter _down;
        private readonly Slicer[] _slicers;
        private readonly Dictionary<ulong, long> _recent = new();
        private readonly float[] _re, _im;
        private float _prevRe, _prevIm;
        private double _lp, _lp2, _mean, _amp;
        private readonly double _lpAlpha;
        private long _n;

        /// <summary>An AX.25 frame whose CRC is good (the two CRC bytes removed), reported once per transmission.</summary>
        public event Action<byte[]>? FrameDecoded;

        /// <summary>Frames that passed the CRC since the start.</summary>
        public long FrameCount { get; private set; }

        /// <param name="inputRate">IQ sample rate; must be a multiple of 32 so that it divides down to ~64 kS/s.</param>
        public G3ruhDemodulator(int inputRate = 2_048_000, double offsetHz = 0)
        {
            _down = new ChannelDownconverter(inputRate, offsetHz, boxcar: 8, firDecimation: 4, cutoffHz: 8_500, taps: 255);
            _fs = _down.OutputRate;
            _lpAlpha = 1 - Math.Exp(-2 * Math.PI * 7000 / _fs);
            _re = new float[65536 / 32 + 8];
            _im = new float[65536 / 32 + 8];
            _slicers = new Slicer[ThresholdOffsets.Length * Inertias.Length];
            for (var i = 0; i < _slicers.Length; i++) _slicers[i] = new Slicer(ThresholdOffsets[i % ThresholdOffsets.Length], Inertias[i / ThresholdOffsets.Length], _fs, OnFrame);
        }

        /// <summary>For audio that already went through an FM discriminator (a recording of the receiver's audio output): no channel filter, no IQ.</summary>
        public static G3ruhDemodulator ForAudio(int audioRate) => new G3ruhDemodulator(audioRate, true);

        private G3ruhDemodulator(int audioRate, bool _)
        {
            _down = null!; _fs = audioRate;
            _lpAlpha = 1 - Math.Exp(-2 * Math.PI * 7000 / _fs);
            _re = Array.Empty<float>(); _im = Array.Empty<float>();
            _slicers = new Slicer[ThresholdOffsets.Length * Inertias.Length];
            for (var i = 0; i < _slicers.Length; i++) _slicers[i] = new Slicer(ThresholdOffsets[i % ThresholdOffsets.Length], Inertias[i / ThresholdOffsets.Length], _fs, OnFrame);
        }

        /// <summary>Feeds demodulated audio samples (see <see cref="ForAudio"/>).</summary>
        public void ProcessAudio(ReadOnlySpan<float> audio)
        {
            foreach (var a in audio)
            {
                _lp += _lpAlpha * (a - _lp);
                _mean += (_lp - _mean) * 0.002;
                _amp += (Math.Abs(_lp - _mean) - _amp) * 0.002;
                foreach (var sl in _slicers) sl.Feed(_lp > _mean + sl.Offset * _amp);
                _n++;
            }
        }

        /// <summary>Feeds <paramref name="frames"/> IQ pairs (interleaved unsigned 8-bit).</summary>
        public void ProcessIq(byte[] iq, int frames)
        {
            // the downconverter output buffers are sized for 65536 input frames at most
            for (var off = 0; off < frames; off += 65536)
            {
                var chunk = Math.Min(65536, frames - off);
                var tmp = off == 0 && chunk == frames ? iq : Slice(iq, off, chunk);
                ProcessBaseband(_re, _im, _down.Process(tmp, chunk, _re, _im));
            }
        }

        private static byte[] Slice(byte[] iq, int frameOffset, int frames)
        {
            var b = new byte[frames * 2];
            Buffer.BlockCopy(iq, frameOffset * 2, b, 0, b.Length);
            return b;
        }

        /// <summary>Feeds complex baseband already at the demodulator's sample rate (used by the tests).</summary>
        public void ProcessBaseband(float[] re, float[] im, int count)
        {
            for (var i = 0; i < count; i++)
            {
                // FM discriminator: phase step between consecutive samples (clipped so that a noise spike cannot poison the trackers)
                var d = Math.Atan2(im[i] * _prevRe - re[i] * _prevIm, re[i] * _prevRe + im[i] * _prevIm);
                _prevRe = re[i]; _prevIm = im[i];
                d = Math.Clamp(d, -1.2, 1.2);
                _lp += _lpAlpha * (d - _lp);
                _lp2 = _lp;
                _mean += (_lp2 - _mean) * 0.002;
                _amp += (Math.Abs(_lp2 - _mean) - _amp) * 0.002;
                foreach (var s in _slicers) s.Feed(_lp2 > _mean + s.Offset * _amp);
                _n++;
            }
        }

        /// <summary>Sample rate of the baseband the discriminator works on.</summary>
        public int BasebandRate => _fs;

        private void OnFrame(byte[] frame)
        {
            ulong hash = 1469598103934665603UL;
            foreach (var b in frame) { hash ^= b; hash *= 1099511628211UL; }
            if (_recent.TryGetValue(hash, out var at) && _n - at < _fs / 2) return;
            _recent[hash] = _n;
            if (_recent.Count > 64)
            {
                var old = new List<ulong>();
                foreach (var kv in _recent) if (_n - kv.Value > _fs * 5L) old.Add(kv.Key);
                foreach (var k in old) _recent.Remove(k);
            }
            FrameCount++;
            FrameDecoded?.Invoke(frame);
        }

        // ---------------------------------------------------------------------------------------------------------
        private sealed class Slicer
        {
            private const int MaxBits = 2800;       // 330 bytes plus stuffing
            private readonly Action<byte[]> _emit;
            private readonly int _pllStep;
            private int _pll;
            private bool _prevData, _prevDescrambled;
            private uint _lfsr;
            private int _pat, _count;
            private bool _open;
            private readonly bool[] _bits = new bool[MaxBits];

            public double Offset { get; }
            private readonly double _inertia;

            public Slicer(double offset, double inertia, int fs, Action<byte[]> emit)
            {
                Offset = offset; _inertia = inertia;
                _emit = emit;
                _pllStep = unchecked((int)Math.Round(4294967296.0 * Baud / fs));
            }

            public void Feed(bool data)
            {
                var previous = _pll;
                _pll = unchecked(_pll + _pllStep);
                if (_pll < 0 && previous > 0) Bit(data);
                if (data != _prevData) _pll = (int)(_pll * _inertia);
                _prevData = data;
            }

            private void Bit(bool raw)
            {
                // descrambler 1 + x^12 + x^17, then NRZI (no change = 1)
                var inBit = raw ? 1u : 0u;
                var descrambled = (((_lfsr >> 16) ^ (_lfsr >> 11) ^ inBit) & 1) != 0;
                _lfsr = (_lfsr << 1) | inBit;
                var bit = descrambled == _prevDescrambled;
                _prevDescrambled = descrambled;
                _pat = (_pat >> 1) | (bit ? 0x80 : 0);

                if (_pat == 0x7E)
                {
                    // the flag's first seven bits were stored as data
                    var n = _count - 7;
                    if (_open && n >= 17 * 8 && n % 8 == 0) Finish(n);
                    _open = true; _count = 0;
                    return;
                }
                if (_pat == 0xFE) { _open = false; return; }
                if (!_open) return;
                if ((_pat & 0xFC) == 0x7C) return;               // stuffed zero after five ones
                if (_count < MaxBits) _bits[_count++] = bit; else _open = false;
            }

            private void Finish(int n)
            {
                // CRC-16/X.25 over every byte (LSB first), FCS included: a fixed residue when the frame is intact
                var crc = 0xFFFF;
                var bytes = new byte[n / 8];
                for (var i = 0; i < n; i += 8)
                {
                    var b = 0;
                    for (var k = 0; k < 8; k++) if (_bits[i + k]) b |= 1 << k;
                    bytes[i / 8] = (byte)b;
                    crc ^= b;
                    for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x8408 : crc >> 1;
                }
                if ((crc ^ 0xFFFF) != 0x0F47) return;
                var payload = new byte[bytes.Length - 2];
                Array.Copy(bytes, payload, payload.Length);
                _emit(payload);
            }
        }
    }
}
