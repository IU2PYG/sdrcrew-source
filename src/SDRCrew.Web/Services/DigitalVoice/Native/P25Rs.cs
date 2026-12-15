using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// Reed-Solomon codes over GF(2^6) (primitive polynomial x^6 + x + 1, first root alpha^1) shortened from (63, k): the P25 link control word RS(24,12,13), the encryption sync
    /// RS(24,16,9) and the header word RS(36,20,17). Symbols are hexbits, the first symbol is the highest power. Berlekamp-Massey decoder with Chien search and Forney.
    /// </summary>
    public static class P25Rs
    {
        private static readonly int[] Exp = new int[126], Log = new int[64];
        static P25Rs()
        {
            var x = 1; for (var i = 0; i < 63; i++) { Exp[i] = x; Exp[i + 63] = x; Log[x] = i; x <<= 1; if ((x & 64) != 0) x ^= 0x43; }
        }
        private static int Mul(int a, int b) => a == 0 || b == 0 ? 0 : Exp[Log[a] + Log[b]];
        private static int Inv(int a) => Exp[63 - Log[a]];

        /// <summary>Parity symbols (n - k of them) for the information symbols (systematic encoder, generator = product of (x - alpha^i), i = 1..n-k).</summary>
        public static int[] Parity(int[] info, int nsym)
        {
            var g = new int[nsym + 1]; g[0] = 1;                       // g[i] = coefficient of x^i
            for (var r = 1; r <= nsym; r++)
            {
                var root = Exp[r]; var ng = new int[nsym + 1];
                for (var i = 0; i <= nsym; i++) { if (g[i] == 0) continue; ng[i] ^= Mul(g[i], root); if (i + 1 <= nsym) ng[i + 1] ^= g[i]; }
                g = ng;
            }
            var reg = new int[nsym];
            foreach (var d in info)
            {
                var fb = d ^ reg[nsym - 1];
                for (var i = nsym - 1; i > 0; i--) reg[i] = reg[i - 1] ^ Mul(fb, g[i]);
                reg[0] = Mul(fb, g[0]);
            }
            var p = new int[nsym]; for (var i = 0; i < nsym; i++) p[i] = reg[nsym - 1 - i];
            return p;
        }

        /// <summary>Corrects the codeword in place. <paramref name="erasures"/> are positions known to be bad (punctured or unreliable symbols); 2 x errors + erasures up to nsym. Returns the number of corrected symbols, or -1 when it cannot be corrected.</summary>
        public static int Decode(int[] cw, int nsym, IReadOnlyList<int>? erasures = null)
        {
            var n = cw.Length; var s = new int[nsym + 1]; var any = false;
            for (var j = 1; j <= nsym; j++)
            {
                var acc = 0; for (var i = 0; i < n; i++) acc = Mul(acc, Exp[j]) ^ cw[i];      // Horner, first symbol = highest power
                s[j] = acc; if (acc != 0) any = true;
            }
            if (!any) return 0;
            // Berlekamp-Massey
            var C = new int[nsym + 2]; C[0] = 1; var f = erasures?.Count ?? 0;
            if (f > nsym) return -1;
            for (var e = 0; e < f; e++) { var x = Exp[(n - 1 - erasures![e]) % 63]; for (var i = e + 1; i > 0; i--) C[i] ^= Mul(C[i - 1], x); }   // erasure locator
            var B = (int[])C.Clone(); var L = f; var m = 1; var b = 1;
            for (var nn = f; nn < nsym; nn++)
            {
                var d = s[nn + 1]; for (var i = 1; i <= L; i++) d ^= Mul(C[i], s[nn + 1 - i]);
                if (d == 0) { m++; continue; }
                var T = (int[])C.Clone(); var coef = Mul(d, Inv(b));
                for (var i = 0; i + m < C.Length; i++) C[i + m] ^= Mul(coef, B[i]);
                if (2 * L <= nn + f) { L = nn + 1 + f - L; B = T; b = d; m = 1; } else m++;
            }
            if (2 * L - f > nsym) return -1;
            // Chien search: error locators X = alpha^(n-1-pos); the root of C is X^-1
            var pos = new System.Collections.Generic.List<int>();
            for (var p = 0; p < n; p++)
            {
                var xinv = Exp[(63 - ((n - 1 - p) % 63)) % 63]; var v = 0; var pw = 1;
                for (var i = 0; i <= L; i++) { v ^= Mul(C[i], pw); pw = Mul(pw, xinv); }
                if (v == 0) pos.Add(p);
            }
            if (pos.Count != L) return -1;
            // error evaluator omega = S(x) C(x) mod x^nsym, S(x) = sum S_j x^(j-1)
            var omega = new int[nsym];
            for (var i = 0; i < nsym; i++) for (var j = 0; j <= L && j <= i; j++) omega[i] ^= Mul(C[j], s[i - j + 1]);
            foreach (var p in pos)
            {
                var xl = Exp[(n - 1 - p) % 63]; var xinv = Inv(xl);
                var num = 0; var pw = 1; for (var i = 0; i < nsym; i++) { num ^= Mul(omega[i], pw); pw = Mul(pw, xinv); }
                var den = 0; pw = 1; for (var i = 1; i <= L; i += 2) { den ^= Mul(C[i], pw); pw = Mul(pw, Mul(xinv, xinv)); }   // derivative: odd terms
                // pw after the loop started at xinv^0 for i = 1 -> C[1] * x^0 ; the formal derivative of C at xinv is sum over odd i of C[i] * xinv^(i-1)
                if (den == 0) return -1;
                cw[p] ^= Mul(num, Inv(den));              // first root alpha^1: error value = omega(X^-1) / C'(X^-1)
            }
            // verify
            for (var j = 1; j <= nsym; j++) { var acc = 0; for (var i = 0; i < n; i++) acc = Mul(acc, Exp[j]) ^ cw[i]; if (acc != 0) return -1; }
            return pos.Count;
        }
    }
}
