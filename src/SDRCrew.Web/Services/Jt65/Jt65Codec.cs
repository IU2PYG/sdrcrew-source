using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Jt65
{
    /// <summary>
    /// The JT65 channel code: a 72 bit message is 12 six-bit symbols, extended by a Reed-Solomon (63,12) code over GF(64) (field polynomial x^6+x+1, roots alpha^3 .. alpha^53, 51 parity symbols) to 63
    /// symbols, interleaved (a 7 x 9 transposition), Gray coded and sent as 64-FSK data tones (tone 2..65 above the sync tone) between the 63 sync symbols of a fixed pseudo-random pattern.
    /// Written from the public description of the format (WSJT-X, GPL-3; facts only).
    /// </summary>
    public static class Jt65Codec
    {
        public const int Symbols = 126, DataSymbols = 63, MessageSymbols = 12, Parity = 51;

        /// <summary>1 = a sync symbol (tone 0), 0 = a data symbol.</summary>
        public static readonly byte[] SyncPattern =
        {
            1,0,0,1,1,0,0,0,1,1,1,1,1,1,0,1,0,1,0,0,
            0,1,0,1,1,0,0,1,0,0,0,1,1,1,0,0,1,1,1,1,
            0,1,1,0,1,1,1,1,0,0,0,1,1,0,1,0,1,0,1,1,
            0,0,1,1,0,1,0,1,0,1,0,0,1,0,0,0,0,0,0,1,
            1,0,0,0,0,0,0,0,1,1,0,1,0,0,1,0,1,1,0,1,
            0,1,0,1,0,0,1,1,0,0,1,0,0,1,0,0,0,0,1,1,
            1,1,1,1,1,1,
        };

        // ------------------------------------------------------------------ GF(64)
        private const int Gf = 64, Nn = 63, Fcr = 3;
        private static readonly int[] Exp = new int[2 * Gf], Log = new int[Gf];
        private static readonly int[] Gen = BuildGenerator();

        private static int[] BuildGenerator()
        {
            var x = 1;
            for (var i = 0; i < Nn; i++) { Exp[i] = x; Log[x] = i; x <<= 1; if ((x & Gf) != 0) x ^= 0x43; }
            for (var i = Nn; i < 2 * Gf; i++) Exp[i] = Exp[i - Nn];
            // g(x) = prod_{i=0}^{50} (x + alpha^(3+i)); coefficients low to high
            var g = new int[Parity + 1]; g[0] = 1; var deg = 0;
            for (var i = 0; i < Parity; i++)
            {
                var root = Exp[(Fcr + i) % Nn]; var ng = new int[Parity + 1];
                for (var k = 0; k <= deg + 1; k++) ng[k] = (k > 0 ? g[k - 1] : 0) ^ (k <= deg ? Mul(g[k], root) : 0);
                g = ng; deg++;
            }
            return g;
        }

        private static int Mul(int a, int b) => a == 0 || b == 0 ? 0 : Exp[Log[a] + Log[b]];
        private static int Div(int a, int b) => a == 0 ? 0 : Exp[(Log[a] - Log[b] + Nn) % Nn];
        private static int Inv(int a) => Exp[(Nn - Log[a]) % Nn];

        /// <summary>The 63 code symbols sent (sent[k] is the coefficient of x^k): 51 parity symbols, then the 12 message symbols in order.</summary>
        public static int[] RsEncode(int[] message12)
        {
            var c = new int[Nn];
            for (var i = 0; i < MessageSymbols; i++) c[Parity + i] = message12[i];
            // remainder of m(x) x^51 divided by g(x), long division from the top
            var r = new int[Nn]; Array.Copy(c, r, Nn);
            for (var i = Nn - 1; i >= Parity; i--)
            {
                var coef = r[i]; if (coef == 0) continue;
                for (var j = 0; j <= Parity; j++) r[i - Parity + j] ^= Mul(coef, Gen[j]);
            }
            for (var i = 0; i < Parity; i++) c[i] = r[i];
            return c;
        }

        /// <summary>Syndromes S_j = c(alpha^(3 + j)) for j = 0..50.</summary>
        private static int[] Syndromes(int[] c)
        {
            var s = new int[Parity];
            for (var j = 0; j < Parity; j++)
            {
                var acc = 0; var rootLog = (Fcr + j) % Nn;
                for (var k = Nn - 1; k >= 0; k--) acc = (acc == 0 ? 0 : Exp[Log[acc] + rootLog]) ^ c[k];     // Horner
                s[j] = acc;
            }
            return s;
        }

        [ThreadStatic] private static int[]? _gam, _t, _cp, _bp, _tmp, _lam, _omega;

        /// <summary>Syndromes of a received word (51 values); the same for every erasure set tried on that word.</summary>
        public static int[] ComputeSyndromes(int[] received) => Syndromes(received);

        /// <summary>
        /// Errors and erasures decoding. <paramref name="received"/> is the 63 symbols as sent, <paramref name="erasures"/> the positions (indices into it) known to be unreliable.
        /// <paramref name="syndromes"/> may be given when they were computed before for this word (erasures do not change them).
        /// Returns the corrected word, or null if more than (51 - erasures) / 2 further errors are there.
        /// </summary>
        public static int[]? RsDecode(int[] received, IReadOnlyList<int>? erasures = null, int[]? syndromes = null)
        {
            var era = erasures ?? Array.Empty<int>(); var ne = era.Count;
            if (ne > Parity) return null;
            var s = syndromes ?? Syndromes(received); var any = false; foreach (var v in s) if (v != 0) { any = true; break; }
            if (!any) return (int[])received.Clone();
            const int T2 = Parity;
            var gam = _gam ??= new int[T2 + 2]; var t = _t ??= new int[T2]; var cpoly = _cp ??= new int[T2 + 2]; var bpoly = _bp ??= new int[T2 + 2];
            var tmp = _tmp ??= new int[T2 + 2]; var lam = _lam ??= new int[T2 + 2]; var omega = _omega ??= new int[T2];
            Array.Clear(gam); gam[0] = 1; var gdeg = 0;
            foreach (var pos in era)
            {
                var xe = Exp[pos % Nn];
                for (var k = gdeg + 1; k >= 1; k--) gam[k] ^= Mul(gam[k - 1], xe);
                gdeg++;
            }
            for (var i = 0; i < T2; i++) { var acc = 0; for (var j = 0; j <= Math.Min(i, gdeg); j++) acc ^= Mul(gam[j], s[i - j]); t[i] = acc; }
            Array.Clear(cpoly); cpoly[0] = 1; Array.Clear(bpoly); bpoly[0] = 1; var L = 0; var m = 1; var bb = 1;
            for (var n = 0; n < T2 - ne; n++)
            {
                var d = t[ne + n];
                for (var i = 1; i <= L; i++) d ^= Mul(cpoly[i], t[ne + n - i]);
                if (d == 0) { m++; continue; }
                var coef = Div(d, bb);
                if (2 * L <= n)
                {
                    Array.Copy(cpoly, tmp, cpoly.Length);
                    for (var i = 0; i + m < cpoly.Length; i++) cpoly[i + m] ^= Mul(coef, bpoly[i]);
                    L = n + 1 - L; Array.Copy(tmp, bpoly, tmp.Length); bb = d; m = 1;
                }
                else
                {
                    for (var i = 0; i + m < cpoly.Length; i++) cpoly[i + m] ^= Mul(coef, bpoly[i]);
                    m++;
                }
            }
            if (2 * L + ne > T2) return null;
            Array.Clear(lam);
            for (var i = 0; i <= L; i++) for (var j = 0; j <= gdeg; j++) if (i + j < lam.Length) lam[i + j] ^= Mul(cpoly[i], gam[j]);
            var degLam = 0; for (var i = 0; i < lam.Length; i++) if (lam[i] != 0) degLam = i;
            if (degLam != L + ne) return null;
            Span<int> locs = stackalloc int[Parity + 1]; var nloc = 0;
            for (var k = 0; k < Nn; k++)
            {
                var xinvLog = (Nn - k) % Nn; var acc = 0;
                for (var i = 0; i <= degLam; i++) if (lam[i] != 0) acc ^= Exp[(Log[lam[i]] + i * xinvLog) % Nn];
                if (acc == 0) { if (nloc > Parity) return null; locs[nloc++] = k; }
            }
            if (nloc != degLam) return null;
            for (var i = 0; i < T2; i++) { var acc = 0; for (var j = 0; j <= Math.Min(i, degLam); j++) acc ^= Mul(lam[j], s[i - j]); omega[i] = acc; }
            var c = (int[])received.Clone();
            for (var q = 0; q < nloc; q++)
            {
                var k = locs[q]; var xinvLog = (Nn - k) % Nn; var num = 0;
                for (var i = 0; i < T2; i++) if (omega[i] != 0) num ^= Exp[(Log[omega[i]] + i * xinvLog) % Nn];
                var den = 0;
                for (var i = 1; i <= degLam; i += 2) if (lam[i] != 0) den ^= Exp[(Log[lam[i]] + (i - 1) * xinvLog) % Nn];
                if (den == 0) return null;
                var xPowLog = (int)(((long)k * (1 - Fcr)) % Nn + Nn) % Nn;
                var err = Mul(num == 0 ? 0 : Exp[(Log[num] + xPowLog) % Nn], Inv(den));
                c[k] ^= err;
            }
            foreach (var v in Syndromes(c)) if (v != 0) return null;
            return c;
        }

        // ------------------------------------------------------------------ interleave, Gray, tones

        /// <summary>The 7 x 9 interleaver: sent order -> transmitted order (forward) or back.</summary>
        public static int[] Interleave(int[] d, bool forward)
        {
            var o = new int[Nn];
            if (forward) { for (var i = 0; i < 7; i++) for (var j = 0; j < 9; j++) o[j + 9 * i] = d[i + 7 * j]; }
            else { for (var i = 0; i < 7; i++) for (var j = 0; j < 9; j++) o[i + 7 * j] = d[j + 9 * i]; }
            return o;
        }

        public static int Gray(int v) => v ^ (v >> 1);
        public static int UnGray(int g) { var v = g; for (var s = 1; s < 6; s <<= 1) v ^= v >> s; return v; }

        /// <summary>The 126 tone numbers (0 = sync tone, 2..65 data) of 12 message symbols.</summary>
        public static int[] Tones(int[] message12)
        {
            var sent = Interleave(RsEncode(message12), true);
            for (var i = 0; i < Nn; i++) sent[i] = Gray(sent[i]);
            var t = new int[Symbols]; var k = 0;
            for (var j = 0; j < Symbols; j++) t[j] = SyncPattern[j] == 0 ? sent[k++] + 2 : 0;
            return t;
        }
    }
}
