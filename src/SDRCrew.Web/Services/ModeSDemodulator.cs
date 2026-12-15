using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services
{
    // Software Mode S (1090 MHz) demodulator for raw 8-bit IQ at 2 Msps - what rtl_adsb.exe used to
    // do, so ADS-B can share the always-open dongle instead of needing the USB device to itself.
    // Same approach as dump1090: magnitude, then look for the 8us preamble (pulses at 0/1/3.5/4.5us)
    // and slice the PPM bits (a pulse in the first or second half of each 1us bit cell).
    //
    // Every kind of Mode S downlink is accepted, short (56 bit) and long (112 bit), and only frames that pass the Mode S
    // CRC-24 are reported, so noise never reaches the aircraft table:
    //   DF17 / DF18 (extended squitter), DF11 (all-call reply, interrogator code in the parity): the CRC is zero (DF11: below 128).
    //   DF0 / DF4 / DF5 / DF16 / DF20 / DF21 (replies to radar and ACAS interrogations): the parity field carries the aircraft address XOR the CRC,
    //   so the remainder of the CRC IS the address. It is only believed when that address was already heard in a squitter (DF17/18/11) in the last
    //   minutes (the same rule dump1090 uses). For these frames the last three bytes of the frame handed to the decoder are replaced with that address.
    public sealed class ModeSDemodulator
    {
        private const int PreambleSamples = 16;
        private const int LongBits = 112;
        private const int ShortBits = 56;
        private const int FrameSamples = PreambleSamples + LongBits * 2; // 240 at 2 Msps
        private static readonly TimeSpan KnownAddressAge = TimeSpan.FromMinutes(5);

        private ushort[] _mag = new ushort[1 << 16];
        private int _count;
        private int _pendingI = -1;
        private readonly Dictionary<int, long> _known = new();      // aircraft address -> Environment.TickCount64 of the last squitter
        private long _lastPrune;

        public long FramesOk { get; private set; }
        /// <summary>Frames accepted, by downlink format (index = DF).</summary>
        public long[] DfCounts { get; } = new long[32];
        /// <summary>Time source in milliseconds (replaced by the self-test).</summary>
        public Func<long> Clock { get; set; } = () => Environment.TickCount64;

        public void Process(byte[] iq, int length, Action<byte[]> onFrame)
        {
            EnsureCapacity(_count + length / 2 + 2);

            var i = 0;
            if (_pendingI >= 0 && length > 0)
            {
                _mag[_count++] = Magnitude(_pendingI, iq[0]);
                _pendingI = -1;
                i = 1;
            }
            for (; i + 1 < length; i += 2)
                _mag[_count++] = Magnitude(iq[i], iq[i + 1]);
            if (i < length) _pendingI = iq[i];

            var m = _mag;
            var last = _count - FrameSamples - 2;
            var j = 0;
            for (; j < last; j++)
            {
                if (!(m[j] > m[j + 1] && m[j + 1] < m[j + 2] && m[j + 2] > m[j + 3] && m[j + 3] < m[j] &&
                      m[j + 4] < m[j] && m[j + 5] < m[j] && m[j + 6] < m[j] &&
                      m[j + 7] > m[j + 8] && m[j + 8] < m[j + 9] && m[j + 9] > m[j + 6]))
                    continue;

                var high = (m[j] + m[j + 2] + m[j + 7] + m[j + 9]) / 6;
                if (m[j + 4] >= high || m[j + 5] >= high) continue;
                if (m[j + 11] >= high || m[j + 12] >= high || m[j + 13] >= high || m[j + 14] >= high) continue;

                var frame = new byte[LongBits / 8];
                for (var b = 0; b < LongBits; b++)
                {
                    var low = m[j + PreambleSamples + 2 * b];
                    var hi = m[j + PreambleSamples + 2 * b + 1];
                    if (low > hi) frame[b >> 3] |= (byte)(0x80 >> (b & 7));
                }

                var df = frame[0] >> 3;
                var bits = df >= 16 ? LongBits : ShortBits;
                var accepted = Validate(df, frame, bits, out var outFrame);
                if (accepted)
                {
                    FramesOk++;
                    DfCounts[df & 31]++;
                    onFrame(outFrame);
                    j += PreambleSamples + bits * 2 - 1;
                }
            }

            // Keep the unscanned tail (a frame may straddle this block and the next).
            var keep = _count - j;
            if (keep > 0 && j > 0) Array.Copy(_mag, j, _mag, 0, keep);
            _count = Math.Max(0, keep);
        }

        // Decides whether the sliced bits are a real frame of that downlink format.
        private bool Validate(int df, byte[] frame, int bits, out byte[] result)
        {
            result = frame;
            switch (df)
            {
                case 17:
                case 18:
                {
                    if (Crc24(frame, LongBits) != 0) return false;
                    Remember(Address(frame));
                    return true;
                }
                case 11:
                {
                    var rem = Crc24(frame, ShortBits);
                    if (rem == 0) { Remember(Address(frame)); result = Trim(frame, ShortBits); return true; }
                    // a reply to an all-call interrogation carries the interrogator code in the parity (remainder below 128)
                    if (rem < 128 && IsKnown(Address(frame))) { result = Trim(frame, ShortBits); return true; }
                    return false;
                }
                case 0:
                case 4:
                case 5:
                case 16:
                case 20:
                case 21:
                {
                    var n = bits / 8;
                    var rem = Crc24(frame, bits);
                    if (rem == 0 || !IsKnown(rem)) return false;
                    var r = Trim(frame, bits);
                    r[n - 3] = (byte)(rem >> 16); r[n - 2] = (byte)(rem >> 8); r[n - 1] = (byte)rem;
                    result = r;
                    return true;
                }
                default:
                    return false;
            }
        }

        private static byte[] Trim(byte[] frame, int bits)
        {
            var r = new byte[bits / 8];
            Array.Copy(frame, r, r.Length);
            return r;
        }

        private static int Address(byte[] frame) => (frame[1] << 16) | (frame[2] << 8) | frame[3];

        private void Remember(int address)
        {
            var now = Clock();
            _known[address] = now;
            if (now - _lastPrune > 30_000 || _known.Count > 8192)
            {
                _lastPrune = now;
                var old = new List<int>();
                foreach (var kv in _known) if (now - kv.Value > KnownAddressAge.TotalMilliseconds) old.Add(kv.Key);
                foreach (var k in old) _known.Remove(k);
            }
        }

        private bool IsKnown(int address) => _known.TryGetValue(address, out var t) && Clock() - t <= KnownAddressAge.TotalMilliseconds;

        private static ushort Magnitude(int i, int q)
        {
            var dx = i - 127.5;
            var dy = q - 127.5;
            return (ushort)(Math.Sqrt(dx * dx + dy * dy) * 32);
        }

        private void EnsureCapacity(int needed)
        {
            if (_mag.Length >= needed) return;
            Array.Resize(ref _mag, Math.Max(needed, _mag.Length * 2));
        }

        /// <summary>Mode S CRC-24 (generator 0xFFF409) of the data bits, XORed with the parity field (the last 24 bits): 0 for a clean squitter, the aircraft address for a reply whose parity carries it.</summary>
        public static int Crc24(byte[] frame, int bits)
        {
            var crc = 0;
            for (var b = 0; b < bits - 24; b++)
            {
                var bit = (frame[b >> 3] >> (7 - (b & 7))) & 1;
                var top = ((crc >> 23) & 1) ^ bit;
                crc = (crc << 1) & 0xFFFFFF;
                if (top == 1) crc ^= 0xFFF409;
            }
            var n = bits / 8;
            return crc ^ ((frame[n - 3] << 16) | (frame[n - 2] << 8) | frame[n - 1]);
        }
    }
}
