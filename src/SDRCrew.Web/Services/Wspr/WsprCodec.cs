using System;
using System.Numerics;
using System.Text;

namespace SDRCrew.Web.Services.Wspr
{
    /// <summary>
    /// The WSPR message format (type 1: callsign, 4-character locator, power in dBm), the rate 1/2 constraint length 32 convolutional code, the bit interleaver and the 4-FSK symbol sequence.
    /// 50 information bits + 31 zero tail bits -> 162 coded bits -> interleaved -> each coded bit becomes a symbol 2*data + sync.
    /// </summary>
    public static class WsprCodec
    {
        public const int Symbols = 162, InfoBits = 81, MessageBits = 50;
        public const double SampleRate = 12000, SymbolSamples = 8192;
        public const double ToneSpacing = SampleRate / SymbolSamples;      // 1.46484375 Hz
        public const double SymbolSeconds = SymbolSamples / SampleRate;    // 0.68267 s

        /// <summary>The 162-bit pseudo-random synchronisation vector (the low bit of each tone number).</summary>
        public static readonly byte[] Sync = new byte[] { 1, 1, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 1, 1, 0, 0, 0, 1, 0, 0, 1, 0, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 1, 0, 1, 0, 0, 0, 0, 0, 0, 1, 0, 1, 1, 0, 0, 1, 1, 0, 1, 0, 0, 0, 1, 1, 0, 1, 0, 0, 0, 0, 1, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 0, 1, 0, 0, 1, 0, 1, 1, 0, 0, 0, 1, 1, 0, 1, 0, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 1, 0, 0, 1, 1, 1, 0, 1, 1, 0, 0, 1, 1, 0, 1, 0, 0, 0, 1, 1, 1, 0, 0, 0, 0, 0, 1, 0, 1, 0, 0, 1, 1, 0, 0, 0, 0, 0, 0, 0, 1, 1, 0, 1, 0, 1, 1, 0, 0, 0, 1, 1, 0, 0, 0 };

        private static byte[] ParseBits(string s) { var b = new byte[s.Length]; for (var i = 0; i < s.Length; i++) b[i] = (byte)(s[i] - '0'); return b; }

        public const uint Poly0 = 0xF2D05351, Poly1 = 0xE4613C47;

        /// <summary>Position in the 162-bit stream of the p-th coded bit: the first 162 of the bit-reversed (8 bit) sequence 0..255.</summary>
        public static readonly int[] Interleave = BuildInterleave();
        private static int[] BuildInterleave()
        {
            var t = new int[Symbols]; var p = 0;
            for (var i = 0; i < 256 && p < Symbols; i++)
            {
                var j = 0; for (var b = 0; b < 8; b++) if ((i >> b & 1) != 0) j |= 1 << (7 - b);
                if (j < Symbols) t[p++] = j;
            }
            return t;
        }

        private static int Parity(uint x) => BitOperations.PopCount(x) & 1;

        /// <summary>Coded bits (before interleaving, 162 of them) for 81 information bits.</summary>
        public static byte[] ConvEncode(byte[] info)
        {
            var o = new byte[2 * info.Length]; uint reg = 0;
            for (var i = 0; i < info.Length; i++)
            {
                reg = (reg << 1) | info[i];
                o[2 * i] = (byte)Parity(reg & Poly0); o[2 * i + 1] = (byte)Parity(reg & Poly1);
            }
            return o;
        }

        private static int CharCode(char c) => c >= '0' && c <= '9' ? c - '0' : c >= 'A' && c <= 'Z' ? c - 'A' + 10 : c == ' ' ? 36 : -1;

        /// <summary>Packs a type 1 message into 50 bits (28 callsign, 15 locator, 7 power); null if it does not fit.</summary>
        public static ulong? Pack(string call, string grid, int powerDbm)
        {
            call = call.ToUpperInvariant().Trim(); grid = grid.ToUpperInvariant().Trim();
            if (call.Length < 3 || call.Length > 6) return null;
            if (call.Length >= 2 && char.IsDigit(call[1]) && !(call.Length >= 3 && char.IsDigit(call[2]))) call = " " + call;  // third character must be the digit
            if (call.Length < 3 || !char.IsDigit(call[2])) return null;
            call = call.PadRight(6);
            if (call.Length != 6) return null;
            var c = new int[6]; for (var i = 0; i < 6; i++) { c[i] = CharCode(call[i]); if (c[i] < 0) return null; }
            if (c[0] == 36 && false) return null;
            for (var i = 3; i < 6; i++) if (c[i] < 10) return null;                   // letters or space only
            ulong n = (ulong)c[0]; n = n * 36 + (ulong)c[1]; n = n * 10 + (ulong)c[2];
            n = n * 27 + (ulong)(c[3] - 10); n = n * 27 + (ulong)(c[4] - 10); n = n * 27 + (ulong)(c[5] - 10);
            if (grid.Length != 4 || grid[0] < 'A' || grid[0] > 'R' || grid[1] < 'A' || grid[1] > 'R' || !char.IsDigit(grid[2]) || !char.IsDigit(grid[3])) return null;
            var ng = (179 - 10 * (grid[0] - 'A') - (grid[2] - '0')) * 180 + 10 * (grid[1] - 'A') + (grid[3] - '0');
            if (powerDbm < 0 || powerDbm > 60) return null;
            var m = (ulong)(ng * 128 + powerDbm + 64);
            return (n << 22) | m;
        }

        public static bool ValidPower(int p) => p >= 0 && p <= 60 && (p % 10 == 0 || p % 10 == 3 || p % 10 == 7);

        /// <summary>Reads 50 bits back as a type 1 message; false if it is not one (type 2 and 3 use out-of-range values) or it is not a plausible callsign.</summary>
        public static bool Unpack(ulong bits50, out string call, out string grid, out int power)
        {
            call = ""; grid = ""; power = 0;
            var m = (int)(bits50 & 0x3FFFFF); var n = bits50 >> 22;
            power = (m & 127) - 64; var ng = m >> 7;
            if (ng >= 32400 || !ValidPower(power) || n >= 262177560UL) return false;
            var c = new int[6];
            c[5] = (int)(n % 27) + 10; n /= 27; c[4] = (int)(n % 27) + 10; n /= 27; c[3] = (int)(n % 27) + 10; n /= 27;
            c[2] = (int)(n % 10); n /= 10; c[1] = (int)(n % 36); n /= 36; c[0] = (int)n;
            if (c[0] > 36) return false;
            var sb = new StringBuilder();
            for (var i = 0; i < 6; i++)
            {
                var v = c[i]; if (i >= 3 && v == 36) v = 36;                                                       // 26+10: space
                sb.Append(v <= 9 ? (char)('0' + v) : v <= 35 ? (char)('A' + v - 10) : ' ');
            }
            if (c[3] > 36 || c[4] > 36 || c[5] > 36) return false;
            call = sb.ToString().Trim();
            if (call.Length < 3) return false;
            var gl = ng % 180; var gt = ng / 180;                                                                  // ng = (179 - 10 a - c) * 180 + 10 b + d
            var a = (179 - gt) / 10; var cd = (179 - gt) % 10; var b = gl / 10; var d = gl % 10;
            if (a > 17 || b > 17) return false;
            grid = new string(new[] { (char)('A' + a), (char)('A' + b), (char)('0' + cd), (char)('0' + d) });
            return true;
        }

        /// <summary>The 162 tone numbers (0..3) of a type 1 message, or null if it does not fit.</summary>
        public static byte[]? Tones(string call, string grid, int powerDbm)
        {
            var p = Pack(call, grid, powerDbm); if (p == null) return null;
            var info = new byte[InfoBits];
            for (var i = 0; i < MessageBits; i++) info[i] = (byte)((p.Value >> (MessageBits - 1 - i)) & 1);
            return TonesFromInfo(info);
        }

        public static byte[] TonesFromInfo(byte[] info)
        {
            var coded = ConvEncode(info); var tones = new byte[Symbols];
            for (var p = 0; p < Symbols; p++) tones[Interleave[p]] = coded[p];
            for (var i = 0; i < Symbols; i++) tones[i] = (byte)(2 * tones[i] + Sync[i]);
            return tones;
        }
    }
}
