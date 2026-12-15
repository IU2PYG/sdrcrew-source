using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>DominoEX / THOR transmitter as fldigi builds it (dominoex.cxx, thor.cxx, GPL-3): used by the tests to check the receiver against fldigi, not to transmit.</summary>
    internal static class IfkTx
    {
        /// <summary>Audio at the modem's sampling rate (float, +-1) for <paramref name="text"/>, band centred on <paramref name="centerHz"/>.</summary>
        public static float[] Generate(IfkParams p, string text, double centerHz, int idleChars = 6, List<int>? symbolLog = null)
        {
            var o = new List<float>(); var tone = 0; double txphase = 0;
            void Sym(int sym)
            {
                symbolLog?.Add(sym);
                tone = (tone + 2 + sym) % IfkParams.NumTones;
                var f = (tone + 0.5) * p.Spacing + centerHz - p.Bandwidth / 2.0; var inc = 2 * Math.PI * f / p.SampleRate;
                for (var i = 0; i < p.SymLen; i++) { o.Add((float)Math.Cos(txphase)); txphase -= inc; if (txphase < 0) txphase += 2 * Math.PI; }
            }
            if (!p.Thor)
            {
                void Char(int c, bool secondary)
                {
                    var code = DominoVaricode.Codes[c + (secondary ? 256 : 0)]; Sym(code[0]);
                    for (var i = 1; i < 3; i++) { if ((code[i] & 8) != 0) Sym(code[i]); else break; }
                }
                for (var i = 0; i < idleChars; i++) Char(0, true);
                Char('\r', false); Char(2, false); Char('\r', false);
                foreach (var ch in text) Char(ch, false);
                Char('\r', false); Char(4, false); Char('\r', false);
                for (var i = 0; i < 4; i++) Char(0, true);
            }
            else
            {
                var enc = p.K15 ? new FecEncoder(15, 18909, 26159) : new FecEncoder(7, 0x6d, 0x4f); var inlv = new FecInterleave(4, p.InterleaveDepth, true); uint bitshreg = 0; var bitstate = 0;
                void Char(int c)
                {
                    foreach (var bit in MfskVaricodeTable.Codes[c])
                    {
                        var data = enc.Encode(bit - '0');
                        for (var i = 0; i < 2; i++)
                        {
                            bitshreg = (bitshreg << 1) | (uint)((data >> i) & 1); bitstate++;
                            if (bitstate == 4) { bitshreg = inlv.Bits(bitshreg); Sym((int)bitshreg); bitstate = 0; bitshreg = 0; }
                        }
                    }
                }
                for (var j = 0; j < 16; j++) Sym(0);
                for (var i = 0; i < Math.Max(1, idleChars); i++) Char(0);   // idle characters: a receiver needs a few seconds to find the band
                Char('\r'); Char(2); Char('\r');
                foreach (var ch in text) Char(ch);
                Char('\r'); Char(4); Char('\r');
                for (var i = 0; i < 12 + p.InterleaveDepth * 2; i++) Char(0);   // flush: the interleaver and the Viterbi decoder need the tail
                bitstate = 0;
            }
            return o.ToArray();
        }
    }
}
