using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.Satellite
{
    public enum DvbMod { Qpsk = 2, Psk8 = 3, Apsk16 = 4, Apsk32 = 5 }

    /// <summary>
    /// DVB-S2 (ETSI EN 302 307-1 V1.4.1) 8PSK, 16APSK and 32APSK: MODCOD table, constellations (8PSK labels of figure 10, 16APSK of figure 11 with ring ratio from table 9, 32APSK of figure 12 with
    /// ratios from table 10; the label positions were read from the coordinates of the labels in the figures), bit interleaver of section 5.3.3 (written by column, read by row, columns 3/4/5;
    /// for 8PSK rate 3/5 the columns are read in reverse order, i.e. the first column is read third) and a max-log soft demapper.
    /// </summary>
    public static class DvbS2Mod
    {
        public static readonly string[] Rates = { "1/4", "1/3", "2/5", "1/2", "3/5", "2/3", "3/4", "4/5", "5/6", "8/9", "9/10" };
        private static readonly string[] R8 = { "3/5", "2/3", "3/4", "5/6", "8/9", "9/10" }, R16 = { "2/3", "3/4", "4/5", "5/6", "8/9", "9/10" }, R32 = { "3/4", "4/5", "5/6", "8/9", "9/10" };
        private static readonly double[] G16 = { 3.15, 2.85, 2.75, 2.70, 2.60, 2.57 };
        private static readonly (double, double)[] G32 = { (2.84, 5.27), (2.72, 4.87), (2.64, 4.64), (2.54, 4.33), (2.53, 4.30) };

        /// <summary>Modulation, code rate and the 1-based index of the rate in <see cref="Rates"/> for a MODCOD (1..28); null for dummy/reserved values and for the 9/10 rate of short frames.</summary>
        public static (DvbMod Mod, string Rate, int RateIdx)? Info(int mc, bool shortFrame = false)
        {
            (DvbMod, string)? v = mc switch
            {
                >= 1 and <= 11 => (DvbMod.Qpsk, Rates[mc - 1]),
                >= 12 and <= 17 => (DvbMod.Psk8, R8[mc - 12]),
                >= 18 and <= 23 => (DvbMod.Apsk16, R16[mc - 18]),
                >= 24 and <= 28 => (DvbMod.Apsk32, R32[mc - 24]),
                _ => null,
            };
            if (v == null) return null; var (m, r) = v.Value; if (shortFrame && r == "9/10") return null;
            return (m, r, Array.IndexOf(Rates, r) + 1);
        }

        public static int Bits(DvbMod m) => (int)m;
        public static int Rows(DvbMod m, bool shortFrame) => (shortFrame ? DvbS2.NShort : DvbS2.N) / Bits(m);

        /// <summary>Constellation indexed by the bit label (first bit = most significant) with unit average symbol energy.</summary>
        public static Complex[] Constellation(DvbMod m, string rate)
        {
            Complex P(double r, double deg) => Complex.FromPolarCoordinates(r, deg * Math.PI / 180);
            switch (m)
            {
                case DvbMod.Qpsk: return new[] { P(1, 45), P(1, -45), P(1, 135), P(1, -135) };            // 00 01 10 11 -> (I = MSB, Q = LSB), I,Q = +- 1/sqrt 2 with 0 -> +
                case DvbMod.Psk8: { double[] a = { 45, 0, 180, 225, 90, 315, 135, 270 }; return a.Select(d => P(1, d)).ToArray(); }
                case DvbMod.Apsk16:
                    {
                        var g = G16[Array.IndexOf(R16, rate)]; var r1 = Math.Sqrt(4 / (1 + 3 * g * g)); var r2 = g * r1; var c = new Complex[16];
                        double[] outer = { 45, 315, 135, 225, 15, 345, 165, 195, 75, 285, 105, 255 }; for (var i = 0; i < 12; i++) c[i] = P(r2, outer[i]);
                        double[] inner = { 45, 315, 135, 225 }; for (var i = 0; i < 4; i++) c[12 + i] = P(r1, inner[i]); return c;
                    }
                default:
                    {
                        var (g1, g2) = G32[Array.IndexOf(R32, rate)]; var r1 = Math.Sqrt(8 / (1 + 3 * g1 * g1 + 4 * g2 * g2)); var r2 = g1 * r1; var r3 = g2 * r1; var c = new Complex[32];
                        void Set(string label, double r, double deg) => c[Convert.ToInt32(label, 2)] = P(r, deg);
                        Set("10001", r1, 45); Set("10101", r1, 135); Set("10111", r1, 225); Set("10011", r1, 315);
                        Set("10000", r2, 15); Set("00000", r2, 45); Set("00001", r2, 75); Set("00101", r2, 105); Set("00100", r2, 135); Set("10100", r2, 165);
                        Set("10110", r2, 195); Set("00110", r2, 225); Set("00111", r2, 255); Set("00011", r2, 285); Set("00010", r2, 315); Set("10010", r2, 345);
                        Set("11000", r3, 0); Set("01000", r3, 22.5); Set("11001", r3, 45); Set("01001", r3, 67.5); Set("01101", r3, 90); Set("11101", r3, 112.5); Set("01100", r3, 135); Set("11100", r3, 157.5);
                        Set("11110", r3, 180); Set("01110", r3, 202.5); Set("11111", r3, 225); Set("01111", r3, 247.5); Set("01011", r3, 270); Set("11011", r3, 292.5); Set("01010", r3, 315); Set("11010", r3, 337.5);
                        return c;
                    }
            }
        }

        /// <summary>Transmit side (tests): bit interleaver output order for one FECFRAME.</summary>
        public static byte[] Interleave(byte[] bits, DvbMod m, string rate, bool shortFrame)
        {
            var cols = Bits(m); var rows = bits.Length / cols; var o = new byte[bits.Length]; var rev = m == DvbMod.Psk8 && rate == "3/5";
            for (var r = 0; r < rows; r++) for (var c = 0; c < cols; c++) o[r * cols + c] = bits[(rev ? cols - 1 - c : c) * rows + r];
            return o;
        }

        /// <summary>Receive side: LLRs in transmission order (symbol after symbol) back to the codeword order.</summary>
        public static float[] Deinterleave(float[] llr, DvbMod m, string rate)
        {
            var cols = Bits(m); var rows = llr.Length / cols; var o = new float[llr.Length]; var rev = m == DvbMod.Psk8 && rate == "3/5";
            for (var r = 0; r < rows; r++) for (var c = 0; c < cols; c++) o[(rev ? cols - 1 - c : c) * rows + r] = llr[r * cols + c];
            return o;
        }

        /// <summary>Transmit side (tests): bits (already interleaved) to symbols.</summary>
        public static Complex[] Map(byte[] bits, DvbMod m, string rate)
        {
            var cons = Constellation(m, rate); var b = Bits(m); var o = new Complex[bits.Length / b];
            for (var i = 0; i < o.Length; i++) { var idx = 0; for (var k = 0; k < b; k++) idx = (idx << 1) | bits[i * b + k]; o[i] = cons[idx]; }
            return o;
        }

        /// <summary>Max-log LLRs (positive = bit 0, scaled by 1/noiseVar) of received symbols, in transmission order.</summary>
        public static float[] Demap(IReadOnlyList<Complex> sym, DvbMod m, string rate, double noiseVar)
        {
            var cons = Constellation(m, rate); var b = Bits(m); var o = new float[sym.Count * b]; var inv = 1 / Math.Max(1e-6, noiseVar);
            for (var i = 0; i < sym.Count; i++)
            {
                for (var k = 0; k < b; k++)
                {
                    double d0 = double.MaxValue, d1 = double.MaxValue; var bit = b - 1 - k;
                    for (var p = 0; p < cons.Length; p++) { var d = (sym[i] - cons[p]).MagnitudeSquared(); if (((p >> bit) & 1) == 0) { if (d < d0) d0 = d; } else if (d < d1) d1 = d; }
                    o[i * b + k] = (float)((d1 - d0) * inv);
                }
            }
            return o;
        }
        private static double MagnitudeSquared(this Complex c) => c.Real * c.Real + c.Imaginary * c.Imaginary;
    }
}
