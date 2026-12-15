using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// The outer BCH code of DVB-S2 (EN 302 307 table 5): binary, correcting t = 8, 10 or 12 errors, over GF(2^16) for normal frames (primitive polynomial 1+x^2+x^3+x^5+x^16)
    /// and GF(2^14) for short frames (1+x+x^3+x^5+x^14). The generator is the product of the minimal polynomials of alpha^1, alpha^3 ... alpha^(2t-1); they are computed here
    /// from the field instead of being typed in (the degree, 16 or 14 per polynomial, checks the field). Codeword bit 0 is the highest power of x: message bits first, then n-k parity bits.
    /// </summary>
    public sealed class DvbS2Bch
    {
        private readonly int _m, _t; private readonly int[] _exp, _log; private readonly byte[] _gen;   // generator coefficients, index = power
        public int ParityBits => _gen.Length - 1;
        public int T => _t;
        /// <summary>Generator coefficients, index = power of x (for checking against the standard's tables 6a/6b).</summary>
        public ReadOnlySpan<byte> Generator => _gen;

        private static readonly Dictionary<(bool, int), DvbS2Bch> Cache = new();

        /// <summary>The code for a frame type and error-correcting power t.</summary>
        public static DvbS2Bch For(bool shortFrame, int t)
        {
            lock (Cache) { if (!Cache.TryGetValue((shortFrame, t), out var c)) Cache[(shortFrame, t)] = c = new DvbS2Bch(shortFrame ? 14 : 16, shortFrame ? 0x402B : 0x1002D, t); return c; }
        }

        /// <summary>t from the lengths: parity = Kldpc - Kbch = m * t.</summary>
        public static int TFor(bool shortFrame, int kldpc, int kbch) => (kldpc - kbch) / (shortFrame ? 14 : 16);

        private DvbS2Bch(int m, int poly, int t)
        {
            _m = m; _t = t; var size = 1 << m; _exp = new int[2 * size]; _log = new int[size];
            var x = 1; for (var i = 0; i < size - 1; i++) { _exp[i] = x; _log[x] = i; x <<= 1; if ((x & size) != 0) x ^= poly; }
            for (var i = size - 1; i < 2 * size; i++) _exp[i] = _exp[i - (size - 1)];
            // generator = product of the distinct minimal polynomials of alpha^i, i odd 1..2t-1
            var g = new List<byte> { 1 }; var seen = new HashSet<int>();
            for (var i = 1; i <= 2 * t - 1; i += 2)
            {
                if (seen.Contains(i)) continue;
                var conj = new List<int>(); var c = i; do { conj.Add(c); seen.Add(c); c = c * 2 % (size - 1); } while (c != i);
                // minimal polynomial over GF(2^m): product of (x + alpha^c)
                var mp = new List<int> { 1 };
                foreach (var cj in conj)
                {
                    var next = new int[mp.Count + 1];
                    for (var k = 0; k < mp.Count; k++) { next[k + 1] ^= mp[k]; if (mp[k] != 0) next[k] ^= _exp[(_log[mp[k]] + cj) % (size - 1)]; }
                    mp = new List<int>(next);
                }
                var bin = new byte[mp.Count]; for (var k = 0; k < mp.Count; k++) { if (mp[k] > 1) throw new InvalidOperationException("minimal polynomial not binary"); bin[k] = (byte)mp[k]; }
                var prod = new byte[g.Count + bin.Length - 1];
                for (var a = 0; a < g.Count; a++) if (g[a] != 0) for (var b = 0; b < bin.Length; b++) prod[a + b] ^= bin[b];
                g = new List<byte>(prod);
            }
            _gen = g.ToArray();
        }

        /// <summary>The parity bits (n-k of them, highest power first) of <paramref name="message"/> (k bits, one per byte, 0/1).</summary>
        public byte[] Parity(ReadOnlySpan<byte> message)
        {
            var r = ParityBits; var reg = new byte[r];     // reg[0] = highest power of the remainder
            foreach (var bit in message)
            {
                var fb = (byte)(bit ^ reg[0]);
                for (var i = 0; i < r - 1; i++) reg[i] = (byte)(reg[i + 1] ^ (fb != 0 ? _gen[r - 1 - i] : 0));
                reg[r - 1] = (byte)(fb != 0 ? _gen[0] : 0);
            }
            return reg;
        }

        /// <summary>
        /// Corrects <paramref name="word"/> (k message bits then the parity, 0/1 per byte) in place over its first <paramref name="length"/> bits.
        /// Returns the number of bits corrected, 0 when it was already a codeword, or -1 when it holds more than t errors (the word is left as it was).
        /// </summary>
        public int Correct(byte[] word, int length)
        {
            var size = (1 << _m) - 1; var s = new int[2 * _t + 1]; var any = false;
            for (var j = 1; j <= 2 * _t; j++)
            {
                var acc = 0; var aj = j % size;   // Horner with alpha^j
                for (var i = 0; i < length; i++)
                {
                    if (acc != 0) acc = _exp[(_log[acc] + aj) % size];
                    if (word[i] != 0) acc ^= 1;
                }
                s[j] = acc; if (acc != 0) any = true;
            }
            if (!any) return 0;
            // Berlekamp-Massey
            var lam = new int[2 * _t + 2]; var b = new int[2 * _t + 2]; lam[0] = 1; b[0] = 1; var L = 0; var mm = 1; var bd = 1;
            for (var nn = 0; nn < 2 * _t; nn++)
            {
                var d = s[nn + 1]; for (var i = 1; i <= L; i++) if (lam[i] != 0 && s[nn + 1 - i] != 0) d ^= _exp[(_log[lam[i]] + _log[s[nn + 1 - i]]) % size];
                if (d == 0) { mm++; continue; }
                var coef = _exp[(_log[d] - _log[bd] + size) % size]; var tmp = (int[])lam.Clone();
                for (var i = 0; i + mm < lam.Length; i++) if (b[i] != 0) lam[i + mm] ^= _exp[(_log[b[i]] + _log[coef]) % size];
                if (2 * L <= nn) { L = nn + 1 - L; b = tmp; bd = d; mm = 1; } else mm++;
            }
            if (L > _t) return -1;
            // Chien search: position p (power of x) is in error when lambda(alpha^-p) = 0
            var found = new List<int>();
            for (var p = 0; p < length; p++)
            {
                var acc = 0; for (var i = 0; i <= L; i++) if (lam[i] != 0) acc ^= _exp[(_log[lam[i]] + (long)(size - p % size) * i) % size];
                if (acc == 0) found.Add(p);
            }
            if (found.Count != L) return -1;
            foreach (var p in found) word[length - 1 - p] ^= 1;
            return L;
        }
    }
}
