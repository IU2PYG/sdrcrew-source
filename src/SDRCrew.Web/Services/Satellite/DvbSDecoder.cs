using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// DVB-S (ETSI EN 300 421), as used by the ISS HamTV: QPSK soft symbols to an MPEG transport stream. Punctured convolutional code (1/2 to 7/8), the sync byte
    /// every 204 bytes, the convolutional de-interleaver (12 branches of 17), Reed-Solomon (204,188) and the energy-dispersal sequence.
    /// </summary>
    public sealed class DvbSDecoder
    {
        public static readonly string[] Rates = { "1/2", "2/3", "3/4", "5/6", "7/8" };
        public const int Packet = 188, Coded = 204;

        /// <summary>Which of the X and Y outputs are transmitted, for one period.</summary>
        public static (string X, string Y) Pattern(int rate) => rate switch
        { 0 => ("1", "1"), 1 => ("10", "11"), 2 => ("101", "110"), 3 => ("10101", "11010"), _ => ("1000101", "1111010") };

        private static int Sent(int rate) { var (x, y) = Pattern(rate); var n = 0; foreach (var c in x) n += c - '0'; foreach (var c in y) n += c - '0'; return n; }

        /// <summary>Case: rate (bits 8+), symbol turned by 90 degrees (bit 0), spectrum mirrored (bit 1), start in the serial stream (bits 2-7).</summary>
        public static IEnumerable<int> Cases()
        {
            for (var rate = 0; rate < Rates.Length; rate++)
                for (var start = 0; start < Sent(rate); start++)
                    for (var v = 0; v < 4; v++) yield return rate << 8 | start << 2 | v;
        }

        /// <summary>The decoded bit stream.</summary>
        public static byte[] Bits(ReadOnlySpan<float> soft, int c)
        {
            var rate = c >> 8; var start = (c >> 2) & 63; var turn = (c & 1) != 0; var mirror = (c & 2) != 0;
            var n = soft.Length / 2 * 2; var serial = new float[n];
            for (var i = 0; i < n; i += 2)
            {
                float a = soft[i], b = soft[i + 1];
                if (mirror) b = -b;
                if (turn) (a, b) = (b, -a);
                serial[i] = a; serial[i + 1] = b;
            }
            var (x, y) = Pattern(rate); var period = x.Length; var sent = Sent(rate);
            var periods = Math.Max(0, (n - start) / sent); var coded = new float[periods * period * 2]; var at = start;
            for (var p = 0; p < periods; p++)
                for (var k = 0; k < period; k++)
                {
                    float sx = x[k] == '1' ? serial[at++] : 0, sy = y[k] == '1' ? serial[at++] : 0;
                    // the CCSDS decoder takes (the 133 output, the 171 output inverted); DVB's Y is 133 and X is 171
                    coded[2 * (p * period + k)] = sy; coded[2 * (p * period + k) + 1] = -sx;
                }
            return Ccsds.Conv.Decode(coded);
        }

        private static int Byte(byte[] bits, int at)
        {
            var v = 0; for (var i = 0; i < 8; i++) v = v << 1 | bits[at + i];
            return v;
        }

        /// <summary>Bit position of the first sync byte and the share of packets that have one there.</summary>
        private static (int Offset, double Share) FindSync(byte[] bits)
        {
            var best = 0; var bestCount = 0; var total = 1;
            var packets = Math.Min(64, bits.Length / (Coded * 8) - 1); if (packets < 4) return (0, 0);
            for (var o = 0; o < Coded * 8; o++)
            {
                var straight = 0; var inverted = 0;
                for (var p = 0; p < packets; p++)
                {
                    var v = Byte(bits, o + p * Coded * 8);
                    if (v == 0x47 || v == 0xB8) { straight++; if (v == 0x47) inverted++; }
                }
                if (straight > bestCount) { bestCount = straight; best = o; total = packets; }
            }
            return (best, (double)bestCount / total);
        }

        /// <summary>The arrangement that shows the sync bytes, or -1.</summary>
        public static int Probe(float[] soft)
        {
            const int Length = 80_000;                     // about 24 packets at rate 1/2, more at the higher rates
            foreach (var from in new[] { 0, Math.Max(0, soft.Length / 2 - Length / 2) & ~1, Math.Max(0, soft.Length - Length) & ~1 })
            {
                var part = soft.AsSpan(from, Math.Min(Length, soft.Length - from)).ToArray();
                foreach (var c in Cases()) if (FindSync(Bits(part, c)).Share >= 0.8) return c;
            }
            return -1;
        }

        /// <summary>Transport-stream packets of one piece: only those the Reed-Solomon code accepted.</summary>
        public static List<CcsdsFrameDecoder.Frame> Decode(float[] soft, int c)
        {
            var o = new List<CcsdsFrameDecoder.Frame>(); var bits = Bits(soft, c);
            var (offset, share) = FindSync(bits); if (share < 0.5) return o;
            var bytes = new byte[(bits.Length - offset) / 8];
            for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)Byte(bits, offset + 8 * i);
            // the sync bytes of an inverted stream (the demodulator may be half a turn off) read as each other's complement
            var normal = 0; var flipped = 0;
            for (var i = 0; i + Coded <= bytes.Length; i += Coded) { if (bytes[i] == 0x47) normal++; else if (bytes[i] == 0xB8) flipped++; }
            if (flipped > normal) for (var i = 0; i < bytes.Length; i++) bytes[i] ^= 0xFF;

            var line = Deinterleave(bytes);
            var packets = line.Length / Coded; var groups = new int[8];
            for (var p = 0; p < packets; p++) if (line[p * Coded] == 0xB8) groups[p % 8]++;
            var first = 0; for (var g = 1; g < 8; g++) if (groups[g] > groups[first]) first = g;
            var prbs = Dispersal();
            for (var p = 0; p < packets; p++)
            {
                var block = line.AsSpan(p * Coded, Coded).ToArray();
                if (!Correct(block, out var fixedBytes)) continue;
                var k = ((p - first) % 8 + 8) % 8; var packet = block.AsSpan(0, Packet).ToArray();
                for (var i = 1; i < Packet; i++) packet[i] ^= prbs[k * Packet + i - 1];
                packet[0] = 0x47;
                o.Add(new CcsdsFrameDecoder.Frame(packet, true, fixedBytes));
            }
            return o;
        }

        private static byte[] Deinterleave(byte[] input)
        {
            const int I = 12, M = 17; var delay = I * M * (I - 1);
            var o = new byte[Math.Max(0, input.Length - delay)];
            // branch j was delayed by j*M bytes of that branch on the way out: the others are delayed to match
            for (var i = 0; i < o.Length; i++) o[i] = input[i + (i % I) * M * I];
            return o;
        }

        /// <summary>The randomizer of 1 + x^14 + x^15 over a group of 8 packets (starting after the inverted sync byte).</summary>
        public static byte[] Dispersal()
        {
            var o = new byte[8 * Packet - 1]; var reg = 0;
            var init = "100101010000000"; for (var i = 0; i < 15; i++) if (init[i] == '1') reg |= 1 << i;
            for (var n = 0; n < o.Length; n++)
            {
                var v = 0;
                for (var b = 0; b < 8; b++) { var bit = ((reg >> 13) ^ (reg >> 14)) & 1; reg = ((reg << 1) | bit) & 0x7FFF; v = v << 1 | bit; }
                // the sequence keeps running during the other sync bytes, which are not touched
                o[n] = (byte)((n + 1) % Packet == 0 ? 0 : v);
            }
            return o;
        }

        // ---- Reed-Solomon (204,188): GF(256) with x^8+x^4+x^3+x^2+1, roots a^0..a^15, shortened from (255,239)
        private static readonly byte[] Exp = new byte[512]; private static readonly int[] Log = new int[256];
        static DvbSDecoder()
        {
            var x = 1;
            for (var i = 0; i < 255; i++) { Exp[i] = Exp[i + 255] = (byte)x; Log[x] = i; x <<= 1; if (x >= 256) x ^= 0x11D; }
        }
        private static byte Mul(byte a, byte b) => a == 0 || b == 0 ? (byte)0 : Exp[Log[a] + Log[b]];

        public static byte[] Parity(byte[] data)
        {
            var g = new byte[] { 1 };
            for (var r = 0; r < 16; r++)
            {
                var next = new byte[g.Length + 1];
                for (var i = 0; i < g.Length; i++) { next[i] ^= g[i]; next[i + 1] ^= Mul(g[i], Exp[r]); }
                g = next;
            }
            var rem = new byte[16];
            foreach (var d in data)
            {
                var f = (byte)(d ^ rem[0]);
                for (var i = 0; i < 15; i++) rem[i] = (byte)(rem[i + 1] ^ Mul(f, g[i + 1]));
                rem[15] = Mul(f, g[16]);
            }
            return rem;
        }

        public static bool Correct(byte[] block, out int corrected)
        {
            corrected = 0; var s = new byte[16]; var any = false;
            for (var r = 0; r < 16; r++) { byte v = 0; foreach (var b in block) v = (byte)(Mul(v, Exp[r]) ^ b); s[r] = v; any |= v != 0; }
            if (!any) return true;
            // Berlekamp-Massey
            var lambda = new byte[17]; var prev = new byte[17]; lambda[0] = prev[0] = 1; int l = 0, m = 1; byte bb = 1;
            for (var n = 0; n < 16; n++)
            {
                var d = s[n]; for (var i = 1; i <= l; i++) d ^= Mul(lambda[i], s[n - i]);
                if (d == 0) { m++; continue; }
                var t = (byte[])lambda.Clone(); var f = Mul(d, Exp[255 - Log[bb]]);
                for (var i = 0; i + m < 17; i++) lambda[i + m] ^= Mul(f, prev[i]);
                if (2 * l <= n) { l = n + 1 - l; prev = t; bb = d; m = 1; } else m++;
            }
            if (l > 8) return false;
            var omega = new byte[16]; for (var i = 0; i < 16; i++) for (var j = 0; j <= i && j <= l; j++) omega[i] ^= Mul(lambda[j], s[i - j]);
            var found = 0;
            for (var p = 0; p < block.Length; p++)
            {
                var power = block.Length - 1 - p; var inv = (255 - power) % 255;          // log of X^-1
                byte val = 0; for (var i = 0; i <= l; i++) if (lambda[i] != 0) val ^= Exp[(Log[lambda[i]] + i * inv) % 255];
                if (val != 0) continue;
                byte num = 0; for (var i = 0; i < 16; i++) if (omega[i] != 0) num ^= Exp[(Log[omega[i]] + i * inv) % 255];
                byte den = 0; for (var i = 1; i <= l; i += 2) if (lambda[i] != 0) den ^= Exp[(Log[lambda[i]] + (i - 1) * inv) % 255];
                if (den == 0) return false;
                if (num != 0) { block[p] ^= Exp[(Log[num] + 255 - Log[den] + power) % 255]; corrected++; }
                found++;
            }
            if (found != l) return false;
            for (var r = 0; r < 16; r++) { byte v = 0; foreach (var b in block) v = (byte)(Mul(v, Exp[r]) ^ b); if (v != 0) return false; }
            return true;
        }
    }
}
