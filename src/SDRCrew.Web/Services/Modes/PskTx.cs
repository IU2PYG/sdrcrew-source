using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// Transmitter side of the PSK family exactly as fldigi builds it (psk.cxx, GPL-3): differential phase, raised cosine symbol shaping, PSK varicode with a "00" between characters,
    /// and for QPSK the rate 1/2 K=5 convolutional code. It exists to test the receivers (and to check them against fldigi's own decoder), not to transmit.
    /// </summary>
    public static class PskTx
    {
        /// <summary>Audio (16 bit, mono) of <paramref name="text"/> as BPSK or QPSK at the given baud rate and carrier frequency.</summary>
        public static short[] Generate(string text, double baud, double carrierHz, bool qpsk, int rate = 8000, int idleSymbols = 64, int tailSymbols = 64)
        {
            var symLen = (int)Math.Round(rate / baud);
            var shape = new double[symLen]; for (var i = 0; i < symLen; i++) shape[i] = 0.5 * Math.Cos(i * Math.PI / symLen) + 0.5;
            var syms = new List<int>();   // 0..3 for QPSK (phase step in quarter turns), 0/2 for BPSK (half turns)
            var enc = new FecEncoder(5, 0x17, 0x19);
            void Bit(int b) { if (qpsk) syms.Add(enc.Encode(b) & 3); else syms.Add(b != 0 ? 0 : 2); }   // BPSK: bit 1 = no reversal (sym 0), bit 0 = reversal (sym 2)
            for (var i = 0; i < idleSymbols; i++) Bit(0);
            foreach (var ch in text)
            {
                var code = PskVaricode.Codes[(byte)ch & 0xFF];
                foreach (var c in code) Bit(c - '0');
                Bit(0); Bit(0);
            }
            for (var i = 0; i < tailSymbols; i++) Bit(0);
            var o = new short[syms.Count * symLen]; double pr = 1, pi = 0, acc = 0; var delta = 2 * Math.PI * carrierHz / rate; var n = 0;
            foreach (var s in syms)
            {
                var step = qpsk ? Math.PI + ((4 - s) & 3) * (Math.PI / 2) : s * (Math.PI / 2);   // fldigi's vector table starts at 180 degrees and the QPSK symbol is inverted unless "reverse" is set
                double cr = pr * Math.Cos(step) - pi * Math.Sin(step), ci = pr * Math.Sin(step) + pi * Math.Cos(step);
                for (var i = 0; i < symLen; i++)
                {
                    var a = shape[i]; var b = 1 - a; var iv = a * pr + b * cr; var qv = a * pi + b * ci;
                    o[n++] = (short)(0.7 * 32767 * (iv * Math.Cos(acc) + qv * Math.Sin(acc)) / 1.0);
                    acc += delta; if (acc > 2 * Math.PI) acc -= 2 * Math.PI;
                }
                pr = cr; pi = ci;
            }
            return o;
        }

        /// <summary>PSK-R / PSK63F audio as fldigi sends it: MFSK varicode bits, rate 1/2 K=7 code, interleaver (not for PSK63F: depth 0), two BPSK symbols per coded bit.</summary>
        public static short[] GeneratePskr(string text, double baud, double carrierHz, int depth, int rate = 8000, int preamble = 128, int tailBits = 64)
        {
            var symLen = (int)Math.Round(rate / baud);
            var shape = new double[symLen]; for (var i = 0; i < symLen; i++) shape[i] = 0.5 * Math.Cos(i * Math.PI / symLen) + 0.5;
            var syms = new List<int>();   // fldigi symbols: 0 = 180 degrees, 2 = 0 degrees
            var enc = new FecEncoder(7, 0x6d, 0x4f); var inlv = depth > 0 ? new FecInterleave(2, depth, true) : null;
            void Bit(int b)
            {
                var v = (uint)enc.Encode(b);
                if (inlv != null) v = inlv.Bits(v);
                syms.Add((int)(v & 1) << 1); syms.Add((int)(v & 2));
            }
            void Char(int c) { foreach (var ch in MfskVaricodeTable.Codes[c]) Bit(ch - '0'); }
            for (var i = 0; i < preamble / 2; i++) { Bit(1); Bit(0); }
            Char(0);
            foreach (var ch in text) Char(ch);
            for (var i = 0; i < tailBits / 2; i++) { Bit(1); Bit(1); }
            var o = new short[syms.Count * symLen]; double pr = 1, pi = 0, acc = 0; var delta = 2 * Math.PI * carrierHz / rate; var n = 0;
            foreach (var sy in syms)
            {
                var step = sy == 0 ? Math.PI : 0.0;
                double cr = pr * Math.Cos(step) - pi * Math.Sin(step), ci = pr * Math.Sin(step) + pi * Math.Cos(step);
                for (var i = 0; i < symLen; i++)
                {
                    var a = shape[i]; var b = 1 - a; var iv = a * pr + b * cr; var qv = a * pi + b * ci;
                    o[n++] = (short)(0.7 * 32767 * (iv * Math.Cos(acc) + qv * Math.Sin(acc)));
                    acc += delta; if (acc > 2 * Math.PI) acc -= 2 * Math.PI;
                }
                pr = cr; pi = ci;
            }
            return o;
        }
    }
}
