using System;
using System.Text;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// D-STAR (DV mode) channel coding, receive side: the header chain (K=3 convolutional code, 24-column interleaver, scrambler, CRC-16), the scrambler of the slow data
    /// and the arrangement of the 72 voice bits of a frame into the AMBE code words. The header chain is checked against bursts produced by the MMDVM firmware's own encoder
    /// (see DStarNativeTests); the layout of the voice bits follows the public tables of DSD and is checked on the null (silence) frame every MMDVM transmitter sends.
    /// </summary>
    public static class DStarFec
    {
        public const int HeaderBits = 660, HeaderBytes = 41;
        /// <summary>The 20 bits before the header FEC: the end of the bit sync, the 15 bit frame sync and four zeros (time order).</summary>
        public const uint HeaderSync = 0x57650; public const int HeaderSyncBits = 20;
        /// <summary>The slow data of voice frame 0 of every 21 frame cycle (0x55 0x2D 0x16, each byte sent LSB first), time order.</summary>
        public const uint DataSync = 0xAAB468; public const int DataSyncBits = 24;
        /// <summary>The 48 bits that end a transmission (0x55 0x55 0x55 0x55 0xC8 0x7A, LSB first), time order.</summary>
        public const ulong EndSync = 0xAAAAAAAA135EUL;

        /// <summary>The scrambling sequence x^7 + x^4 + 1 from the all-ones state; header bits and the slow data bits of the voice frames are XORed with it from their first bit.</summary>
        public static byte[] Pn(int n)
        {
            var o = new byte[n]; var s = 0x7F;
            for (var i = 0; i < n; i++) { var b = ((s >> 6) ^ (s >> 3)) & 1; o[i] = (byte)b; s = ((s << 1) | b) & 0x7F; }
            return o;
        }
        private static readonly byte[] PnTable = Pn(HeaderBits);

        /// <summary>For each on-air position, the index of the coded bit sent there: the 660 coded bits fill rows of 24 and are sent column by column.</summary>
        public static readonly int[] Interleave = BuildInterleave();
        private static int[] BuildInterleave()
        {
            var t = new int[HeaderBits]; var k = 0;
            for (var c = 0; c < 24; c++) for (var r = 0; r < 28; r++) { var i = r * 24 + c; if (i < HeaderBits) t[k++] = i; }
            return t;
        }

        /// <summary>CRC-16 CCITT as the header uses it: reflected, initial value 0xFFFF, result inverted, low byte first.</summary>
        public static int Crc16(byte[] b, int len)
        {
            var crc = 0xFFFF;
            for (var i = 0; i < len; i++) { crc ^= b[i]; for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x8408 : crc >> 1; }
            return crc ^ 0xFFFF;
        }
        public static bool HeaderCrcOk(byte[] h) => h.Length >= HeaderBytes && Crc16(h, 39) == (h[39] | (h[40] << 8));

        /// <summary>Encodes 41 header bytes (CRC included) to the 660 on-air bits that follow the frame sync (test and synthetic signals).</summary>
        public static byte[] EncodeHeader(byte[] h41)
        {
            var coded = new byte[HeaderBits]; int d1 = 0, d2 = 0;
            for (var i = 0; i < 330; i++)
            {
                var d = i < 328 ? (h41[i / 8] >> (i % 8)) & 1 : 0;
                coded[2 * i] = (byte)(d ^ d1 ^ d2); coded[2 * i + 1] = (byte)(d ^ d2); d2 = d1; d1 = d;
            }
            var o = new byte[HeaderBits]; for (var k = 0; k < HeaderBits; k++) o[k] = (byte)(coded[Interleave[k]] ^ PnTable[k]);
            return o;
        }

        /// <summary>Recovers the 41 header bytes from the 660 on-air bits after the sync; <paramref name="cost"/> is the number of channel bits the Viterbi decoder had to change.</summary>
        public static byte[] DecodeHeader(byte[] air, out int cost)
        {
            var one = new float[HeaderBits]; for (var k = 0; k < HeaderBits; k++) one[k] = air[k];
            var h = DecodeHeaderSoft(one);
            var again = EncodeHeader(h); cost = 0; for (var k = 0; k < HeaderBits; k++) if (again[k] != air[k]) cost++;
            return h;
        }

        /// <summary>The same from soft symbols: for each on-air bit the probability (0..1) that it is a one. Soft decision Viterbi decoder, as in DSD-neo (dstar_header_utils.c).</summary>
        public static byte[] DecodeHeaderSoft(float[] one)
        {
            var coded = new float[HeaderBits]; for (var k = 0; k < HeaderBits; k++) coded[Interleave[k]] = PnTable[k] != 0 ? 1 - one[k] : one[k];
            var pm = new float[4]; var back = new byte[330, 4];
            for (var t = 0; t < 330; t++)
            {
                var s1 = coded[2 * t]; var s0 = coded[2 * t + 1]; var np = new[] { float.MaxValue, float.MaxValue, float.MaxValue, float.MaxValue };
                for (var s = 0; s < 4; s++)
                {
                    int d1 = s >> 1, d2 = s & 1;
                    for (var d = 0; d < 2; d++)
                    {
                        var m = pm[s] + Math.Abs(s1 - (d ^ d1 ^ d2)) + Math.Abs(s0 - (d ^ d2)); var ns = (d << 1) | d1;
                        if (m < np[ns]) { np[ns] = m; back[t, ns] = (byte)s; }
                    }
                }
                pm = np;
            }
            var st = 0; for (var s = 1; s < 4; s++) if (pm[s] < pm[st]) st = s;
            var bits = new byte[330]; for (var t = 329; t >= 0; t--) { bits[t] = (byte)(st >> 1); st = back[t, st]; }
            var h = new byte[HeaderBytes]; for (var i = 0; i < 328; i++) h[i / 8] |= (byte)(bits[i] << (i % 8));
            return h;
        }

        // ---- voice: the sub-vector (C0..C3) and the cell of each of the 72 voice bits, in time order (DSD's tables for D-STAR)
        private static readonly byte[] DW =
        {
            0, 0, 3, 2, 1, 1, 0, 0, 1, 1, 0, 0,  3, 2, 1, 1, 3, 2, 1, 1, 0, 0, 3, 2,  0, 0, 3, 2, 1, 1, 0, 0, 1, 1, 0, 0,
            3, 2, 1, 1, 3, 2, 1, 1, 0, 0, 3, 2,  0, 0, 3, 2, 1, 1, 0, 0, 1, 1, 0, 0,  3, 2, 1, 1, 3, 3, 2, 1, 0, 0, 3, 3
        };
        private static readonly byte[] DX =
        {
            10, 22, 11, 9, 10, 22, 11, 23, 8, 20, 9, 21,  10, 8, 9, 21, 8, 6, 7, 19, 8, 20, 9, 7,  6, 18, 7, 5, 6, 18, 7, 19, 4, 16, 5, 17,
            6, 4, 5, 17, 4, 2, 3, 15, 4, 16, 5, 3,  2, 14, 3, 1, 2, 14, 3, 15, 0, 12, 1, 13,  2, 0, 1, 13, 0, 12, 10, 11, 0, 12, 1, 13
        };

        /// <summary>The 72 voice bits of a frame (time order) spread over the code words C0..C3 (24, 23, 11 and 14 bits).</summary>
        public static byte[,] Deinterleave(ReadOnlySpan<byte> bits72)
        {
            var f = new byte[4, 24]; for (var i = 0; i < 72; i++) f[DW[i], DX[i]] = bits72[i]; return f;
        }

        public static string Text(byte[] b, int at, int len) { var sb = new StringBuilder(); for (var i = 0; i < len; i++) { var c = (char)b[at + i]; sb.Append(c >= 32 && c < 127 ? c : ' '); } return sb.ToString(); }
    }

    public sealed partial class AmbePlus2Decoder
    {
        /// <summary>Removes the channel coding of one AMBE frame given as the four code words (as <see cref="DStarFec.Deinterleave"/> returns them): Golay on C0, C0-seeded descrambling and Golay on C1.
        /// Returns the 49 parameter bits and the number of corrected bits.</summary>
        public static byte[] RemoveFec(byte[,] fr, out int errors)
        {
            var w = new byte[23]; for (var j = 0; j < 23; j++) w[j] = fr[0, j + 1];
            var errs = Golay2312(w); for (var j = 0; j < 23; j++) fr[0, j + 1] = w[j];
            uint foo = 0; for (var i = 23; i >= 12; i--) { foo <<= 1; foo |= fr[0, i]; }
            var pr = new uint[24]; pr[0] = 16 * foo;
            for (var i = 1; i < 24; i++) pr[i] = (173 * pr[i - 1] + 13849) & 0xFFFF;
            for (var i = 1; i < 24; i++) pr[i] /= 32768;
            var k = 1; for (var j = 22; j >= 0; j--) { fr[1, j] ^= (byte)pr[k]; k++; }
            var d = new byte[49]; var n = 0;
            for (var j = 23; j > 11; j--) d[n++] = fr[0, j];
            var g = new byte[23]; for (var j = 0; j < 23; j++) g[j] = fr[1, j];
            errs += Golay2312(g);
            for (var j = 22; j > 10; j--) d[n++] = g[j];
            for (var j = 10; j >= 0; j--) d[n++] = fr[2, j];
            for (var j = 13; j >= 0; j--) d[n++] = fr[3, j];
            errors = errs; return d;
        }
    }
}
