using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Acars
{
    /// <summary>One decoded ACARS message (ARINC 618 VHF block).</summary>
    public sealed class AcarsMessage
    {
        public DateTime Time { get; init; } = DateTime.Now;
        public double FrequencyMHz { get; init; }
        public char Mode { get; init; }
        /// <summary>The aircraft registration (downlink) or the address the block is sent to (uplink), without the leading dot.</summary>
        public string Registration { get; init; } = "";
        public char Ack { get; init; }
        public string Label { get; init; } = "";
        public char BlockId { get; init; }
        public string Text { get; init; } = "";
        public string? MessageNumber { get; init; }
        public string? FlightId { get; init; }
        public bool EndOfMessage { get; init; }

        /// <summary>Downlink blocks (aircraft to ground) carry a digit as block id, uplinks a letter.</summary>
        public bool IsDownlink => BlockId >= '0' && BlockId <= '9';
    }

    /// <summary>Frames an ACARS block out of a bit stream: SYN SYN SOH, the heading, text, suffix, BCS (CRC-16) and parity.</summary>
    public sealed class AcarsFramer
    {
        private const int Syn = 0x16, Soh = 0x01, Stx = 0x02, Etx = 0x83, Etb = 0x97, MaxBytes = 300;

        private enum State { Hunt, Soh, Body, Crc1, Crc2 }

        private State _state = State.Hunt;
        private int _shift;           // last 16 bits received (oldest in the low bits)
        private int _bits, _acc;      // bits of the character being assembled (LSB first)
        private readonly byte[] _buf = new byte[MaxBytes];
        private int _len;
        private int _crcBytes;
        private readonly Action<byte[], int, float[]> _onBlock;
        private readonly float[] _soft = new float[MaxBytes * 8];
        private int _softPos;
        private float _lastSoft;

        // onBlock receives the raw bytes after SOH up to and including the two BCS bytes, and for each of their bits how
        // trustworthy the decision was (the tone measurement it came from; small = doubtful)
        public AcarsFramer(Action<byte[], int, float[]> onBlock) { _onBlock = onBlock; }

        public void Feed(bool bit, float soft = 1f)
        {
            _lastSoft = soft;
            if (_state == State.Hunt)
            {
                _shift = (_shift >> 1) | (bit ? 0x8000 : 0);
                // two SYN characters, each sent least significant bit first: byte 0 occupies the low half
                if (_shift == ((Syn << 8) | Syn))
                {
                    _state = State.Soh; _bits = 0; _acc = 0;
                }
                return;
            }

            _acc |= (bit ? 1 : 0) << _bits;
            if (_state is State.Body or State.Crc1 or State.Crc2 && _softPos < _soft.Length) _soft[_softPos++] = soft;
            if (++_bits < 8) return;
            var ch = _acc; _bits = 0; _acc = 0;

            switch (_state)
            {
                case State.Soh:
                    if (ch == Syn) return;               // more SYN characters before the SOH
                    if (ch == Soh) { _state = State.Body; _len = 0; _softPos = 0; }
                    else Reset();
                    break;
                case State.Body:
                    if (_len >= MaxBytes - 3) { Reset(); return; }
                    _buf[_len++] = (byte)ch;
                    if (ch == Etx || ch == Etb) { _state = State.Crc1; _crcBytes = 0; }
                    break;
                case State.Crc1:
                    _buf[_len++] = (byte)ch;
                    _state = State.Crc2;
                    break;
                case State.Crc2:
                    _buf[_len++] = (byte)ch;
                    _onBlock(_buf, _len, _soft);
                    Reset();
                    break;
            }
        }

        private void Reset()
        {
            _state = State.Hunt;
            _shift = 0;
            _bits = 0; _acc = 0;
        }
    }

    public static class AcarsDecoder
    {
        private const int Etx = 0x83, Etb = 0x97, Stx = 0x02;

        // CRC-16 (CCITT polynomial, reflected, initial value 0): the block check sequence
        public static ushort Crc(byte[] data, int length)
        {
            var crc = 0;
            for (var i = 0; i < length; i++)
            {
                crc ^= data[i];
                for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x8408 : crc >> 1;
            }
            return (ushort)crc;
        }

        // Checks parity and CRC of a framed block (bytes after SOH, with the two BCS bytes) and decodes it. A block that fails
        // is repaired if possible. The demodulator turns the tones into bits by a running XNOR, so ONE wrong tone decision
        // inverts every bit after it (parity stays right, the CRC does not), and two of them invert the stretch between them.
        // The doubtful tone decisions (smallest measurement) are the likely culprits: flipping combinations of the least
        // certain ones until the CRC matches is the classic Chase decoding. For framings where the bits are read directly a
        // wrong decision is just one wrong bit.
        public static AcarsMessage? Decode(byte[] block, int length, double frequencyMHz, float[]? soft = null, bool integrating = true)
        {
            if (length < 2 + 1 + 7 + 1 + 2 + 1 + 1 + 2) return null;
            var direct = DecodeExact(block, length, frequencyMHz);
            if (direct != null) return direct;
            return Repair(block, length, frequencyMHz, soft, integrating);
        }

        private static AcarsMessage? Repair(byte[] block, int length, double frequencyMHz, float[]? soft, bool integrating)
        {
            var bits = length * 8;
            var work = new byte[length];

            // positions ordered by doubt (without soft information: every position, which only suits short blocks)
            int[] order;
            if (soft != null) order = Enumerable.Range(0, Math.Min(bits, soft.Length)).OrderBy(i => soft[i]).Take(18).ToArray();
            else if (bits <= 400) order = Enumerable.Range(0, bits).ToArray();
            else return null;
            Array.Sort(order);   // ascending position: the flips are applied as toggles along the block

            bool Try(int[] chosen)
            {
                Array.Copy(block, work, length);
                if (integrating)
                {
                    // each chosen tone error toggles the inversion of everything after it
                    for (var i = 0; i < chosen.Length; i += 2) FlipRange(work, chosen[i], i + 1 < chosen.Length ? chosen[i + 1] : bits);
                }
                else foreach (var q in chosen) FlipRange(work, q, q + 1);
                return Crc(work, length) == 0;
            }

            var maxFlips = soft != null ? 4 : 2;
            for (var k = 1; k <= maxFlips; k++)
                if (SearchCombos(order, k, Try) && DecodeExact(work, length, frequencyMHz) is { } m) return m;
            return null;
        }

        // bits are numbered in transmission order: byte 0 first, each byte least significant bit first
        private static void FlipRange(byte[] data, int from, int to)
        {
            for (var b = from; b < to; b++) data[b >> 3] ^= (byte)(1 << (b & 7));
        }

        // all k-element combinations of `order` (ascending), stopping at the first for which `test` succeeds
        private static bool SearchCombos(int[] order, int k, Func<int[], bool> test)
        {
            if (k > order.Length) return false;
            var idx = new int[k];
            for (var i = 0; i < k; i++) idx[i] = i;
            var chosen = new int[k];
            while (true)
            {
                for (var i = 0; i < k; i++) chosen[i] = order[idx[i]];
                if (test(chosen)) return true;
                var p = k - 1;
                while (p >= 0 && idx[p] == order.Length - k + p) p--;
                if (p < 0) return false;
                idx[p]++;
                for (var i = p + 1; i < k; i++) idx[i] = idx[i - 1] + 1;
            }
        }

        private static AcarsMessage? DecodeExact(byte[] block, int length, double frequencyMHz)
        {
            if (length < 2 + 1 + 7 + 1 + 2 + 1 + 1 + 2) return null;       // mode, address, ack, label, id, suffix, BCS at least
            if (Crc(block, length) != 0) return null;

            var n = length - 2;                                              // without BCS
            for (var i = 0; i < n; i++)
                if ((System.Numerics.BitOperations.PopCount(block[i]) & 1) == 0) return null;   // odd parity on every character
            var end = block[n - 1];
            if (end != Etx && end != Etb) return null;

            string Ch(int from, int count)
            {
                var sb = new StringBuilder();
                for (var i = from; i < from + count; i++) sb.Append((char)(block[i] & 0x7F));
                return sb.ToString();
            }

            var mode = (char)(block[0] & 0x7F);
            var address = Ch(1, 7).TrimStart('.');
            var ack = (char)(block[8] & 0x7F);
            var label = Ch(9, 2);
            if (label.Length == 2 && label[1] == 0x7F) label = label.Substring(0, 1) + "d";   // "_<DEL>" is written "_d" by every ACARS tool
            var blockId = (char)(block[11] & 0x7F);

            var text = "";
            string? msgNo = null, flight = null;
            if (n > 12 && block[12] == Stx)
            {
                text = Ch(13, n - 13 - 1);
                // downlinks begin with the message sequence number (M01A) and the flight identifier (XX1234)
                if (blockId >= '0' && blockId <= '9' && text.Length >= 10)
                {
                    msgNo = text.Substring(0, 4);
                    flight = text.Substring(4, 6);
                    text = text.Substring(10);
                }
            }
            return new AcarsMessage
            {
                FrequencyMHz = frequencyMHz,
                Mode = mode,
                Registration = address,
                Ack = ack == 0x15 ? '!' : ack,
                Label = label,
                BlockId = blockId,
                Text = text,
                MessageNumber = msgNo,
                FlightId = flight?.Trim(),
                EndOfMessage = end == Etx,
            };
        }
    }
}
