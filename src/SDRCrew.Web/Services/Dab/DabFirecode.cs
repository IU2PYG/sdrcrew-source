namespace SDRCrew.Web.Services.Dab
{
    // DAB+ superframe "firecode" check (ETSI TS 102 563 clause 6.1): a 16-bit CRC-like check over
    // the first 11 bytes of a superframe, computed BEFORE Reed-Solomon correction - a cheap, fast
    // way to confirm superframe byte-alignment (and, for this project, a ground-truth validator
    // for the MSC extraction/deinterleave/deconvolve/descramble pipeline, the same role FIC's own
    // CRC-16 played in proving the front-end correct - see README "Aggiornamento 22"). Ported
    // directly from dab-cmdline's firecode-checker.cpp (itself adapted from GNU Radio), including
    // its specific non-sequential byte processing order (bytes 2-3 seed the state, then 4-10, then
    // 0-1 last) - not a bug, just how the reference implementation evaluates the polynomial.
    public static class DabFirecode
    {
        // g(x) = (x^11+1)(x^5+x^3+x^2+x+1) = 1+x+x^2+x^3+x^5+x^11+x^12+x^13+x^14+x^16
        private static readonly byte[] G = { 1, 1, 1, 1, 0, 1, 0, 0, 0, 0, 0, 1, 1, 1, 1, 0 };
        private static readonly ushort[] Tab = BuildTable();

        private static ushort Run8(byte[] regs)
        {
            for (var i = 0; i < 8; i++)
            {
                var z = regs[15];
                for (var j = 15; j > 0; j--) regs[j] = (byte)(regs[j - 1] ^ (z & G[j]));
                regs[0] = z;
            }
            ushort v = 0;
            for (var i = 15; i >= 0; i--) v = (ushort)((v << 1) | regs[i]);
            return v;
        }

        private static ushort[] BuildTable()
        {
            var itab = new ushort[8];
            for (var i = 0; i < 8; i++)
            {
                var regs = new byte[16];
                regs[8 + i] = 1;
                itab[i] = Run8(regs);
            }
            var tab = new ushort[256];
            for (var i = 0; i < 256; i++)
            {
                ushort v = 0;
                for (var j = 0; j < 8; j++)
                    if ((i & (1 << j)) != 0) v ^= itab[j];
                tab[i] = v;
            }
            return tab;
        }

        // Checks 11 bytes starting at x[offset]. True = firecode matches (superframe is correctly
        // aligned and, for the first 11 bytes at least, byte-exact even before RS correction).
        public static bool Check(byte[] x, int offset)
        {
            var state = (ushort)((x[offset + 2] << 8) | x[offset + 3]);
            for (var i = 4; i < 11; i++)
            {
                var istate = Tab[state >> 8];
                state = (ushort)(((istate & 0x00ff) ^ x[offset + i]) | ((istate ^ (state << 8)) & 0xff00));
            }
            for (var i = 0; i < 2; i++)
            {
                var istate = Tab[state >> 8];
                state = (ushort)(((istate & 0x00ff) ^ x[offset + i]) | ((istate ^ (state << 8)) & 0xff00));
            }
            return state == 0;
        }
    }
}
