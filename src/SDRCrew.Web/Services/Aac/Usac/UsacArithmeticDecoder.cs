using System;

namespace SDRCrew.Web.Services.Aac.Usac
{
    /// <summary>
    /// Context based arithmetic spectral decoder of USAC (ISO/IEC 23003-3, 7.4 "arith_data"), also used for TCX later.
    /// Port of the algorithm in Ittiam libxaac (ixheaacd_arith_dec.c, Apache-2.0, see THIRD_PARTY_NOTICES.md).
    /// One instance keeps the context of one channel from window to window.
    /// </summary>
    internal sealed class UsacArithmeticDecoder
    {
        private const int Escape = 16;
        private const int CtxLen = 1100;
        // context of the previous and of the present window; cells 0 and 1 are guard cells, the symbols work on offset 2
        private readonly byte[] _prev = new byte[CtxLen], _pres = new byte[CtxLen], _tmpPrev = new byte[CtxLen], _tmpPres = new byte[CtxLen];
        private int _prevN;

        // arithmetic coder state and a private bit cursor (reading past the end delivers zeros, as the standard decoder does)
        private int _low, _high, _value;
        private byte[] _d = Array.Empty<byte>();
        private int _pos, _end;

        /// <summary>Forgets all context (start of the stream, after lost units).</summary>
        public void Clear() { Array.Clear(_prev); Array.Clear(_pres); _prevN = 0; }

        /// <summary>
        /// Prepares the context for a block of <paramref name="presN"/> lines; the context of the previous block (which may have had another size)
        /// is resampled, or cleared when <paramref name="reset"/> is set (arith_reset_flag / usacIndependencyFlag).
        /// </summary>
        public void MapContext(int presN, bool reset)
        {
            if (reset)
            {
                for (var i = 0; i < 1024 / 2 + 4; i++) { _prev[i] = 0; _pres[i] = 0; }
            }
            else
            {
                for (var i = 2; i < _prevN / 2 + 4; i++) { _tmpPrev[i] = _prev[i]; _tmpPres[i] = _pres[i]; }
                var ratio = (float)_prevN / presN;
                for (var i = 0; i < presN / 2; i++)
                {
                    var k = (int)((float)i * ratio);
                    _prev[2 + i] = _tmpPrev[2 + k]; _pres[2 + i] = _tmpPres[2 + k];
                }
                _prev[presN / 2 + 2] = _tmpPrev[_prevN / 2 + 2];
                _pres[presN / 2 + 3] = _tmpPres[_prevN / 2 + 3];
            }
            _prevN = presN;
        }

        /// <summary>A block without coded lines (max_sfb = 0): its context is all ones.</summary>
        public void EmptyBlock(int presN) { for (var i = 0; i < presN / 2; i++) _pres[i + 2] = 1; }

        private int NextBit() { if (_pos >= _end) return 0; var b = (_d[_pos >> 3] >> (7 - (_pos & 7))) & 1; _pos++; return b; }

        private static uint GetPk(uint c)
        {
            var iMin = -1; var i = iMin; var iMax = 742 - 1;
            var hash = UsacTables.AriHashM;
            while (iMax - iMin > 1)
            {
                i = iMin + ((iMax - iMin) >> 1);
                var j = hash[i];
                if (c < j) iMax = i;
                else if (c > j) iMin = i;
                else return UsacTables.AriHashM1[i];
            }
            return UsacTables.AriLookupM[iMax];
        }

        // one arithmetic symbol from the cumulative frequency table cum[off ..]; bitCount counts the bits taken from the stream
        private int DecodeSymbol(ref int bitCount, ushort[] cum, int off, int cfl)
        {
            int low = _low, high = _high, value = _value;
            var range = high - low + 1;
            var cumulative = (((value - low + 1) << 14) - 1) / range;
            if (_pos >= _end && cumulative <= 0) throw new AacException("arithmetic decoder: out of data");
            var p = -1;
            do
            {
                var q = p + (cfl >> 1);
                if (cum[off + q] > cumulative) { p = q; cfl++; }
                cfl >>= 1;
            } while (cfl > 1);
            var symbol = p + 1;
            if (symbol != 0) high = low + ((range * cum[off + symbol - 1]) >> 14) - 1;
            low += (range * cum[off + symbol]) >> 14;
            for (; ; )
            {
                if (high < 32768) { }
                else if (low >= 32768) { value -= 32768; low -= 32768; high -= 32768; }
                else if (low >= 16384 && high < 49152) { value -= 16384; low -= 16384; high -= 16384; }
                else break;
                low += low; high += high + 1;
                value = _pos < _end ? (value << 1) | NextBit() : value << 1;
                bitCount++;
            }
            _low = low; _high = high; _value = value;
            return symbol;
        }

        /// <summary>
        /// Decodes one block (long window or one of the eight short windows): <paramref name="maxLines"/> coded lines out of <paramref name="blockLines"/>,
        /// quantised values (with sign) into quant[quantOff ..]. <paramref name="bitPos"/> is the first bit of the block's arithmetic data, the result the first bit after it
        /// (arithmetic data followed by the sign bits). <see cref="MapContext"/> must have been called for the frame.
        /// </summary>
        public int DecodeBlock(byte[] data, int bitPos, int endBit, int maxLines, int blockLines, int[] quant, int quantOff)
        {
            var n = maxLines / 2; var presN = blockLines / 2;
            _d = data; _pos = bitPos; _end = endBit;
            for (var i = 0; i < presN; i++) { _prev[2 + i] = _pres[2 + i]; _pres[2 + i] = 1; }
            Array.Clear(quant, quantOff, blockLines);

            // first symbol: 16 bits of the code value
            var bitCount = 16;
            var v = 0; for (var i = 0; i < 16; i++) v = (v << 1) | NextBit();
            _low = 0; _high = 65535; _value = v;

            var c = _prev[2] << 12;
            for (var i = 0; i < n; i++)
            {
                // context of the tuple
                c = c >> 4; c += _prev[2 + i + 1] << 12; c = (c & 0xFFF0) + _pres[2 + i - 1];
                var s1 = c;
                if (i > 3 && _pres[2 + i - 1] + _pres[2 + i - 2] + _pres[2 + i - 3] < 5) s1 = c + 0x10000;

                int m, lev = 0, escNb = 0;
                for (; ; )
                {
                    var pki = (int)GetPk((uint)(s1 + (escNb << 17)));
                    m = DecodeSymbol(ref bitCount, UsacTables.AriCfM, pki * 17, 17);
                    if (m < Escape) break;
                    lev++; escNb = Math.Min(lev, 7);
                }
                if (m == 0)
                {
                    if (escNb > 0) break;           // end of the coded part
                    quant[quantOff + 2 * i] = 0; quant[quantOff + 2 * i + 1] = 0; _pres[2 + i] = 1;
                }
                else
                {
                    var b = m >> 2; var a = m & 3;
                    for (var j = 0; j < lev; j++)
                    {
                        var lsbIdx = a == 0 ? 1 : (b == 0 ? 0 : 2);
                        m = DecodeSymbol(ref bitCount, UsacTables.AriCfR, lsbIdx * 4, 4);
                        a = (a << 1) | (m & 1); b = (b << 1) | ((m >> 1) & 1);
                    }
                    if (a > 8183 || b > 8183) throw new AacException("arithmetic decoder: value out of range");
                    quant[quantOff + 2 * i] = a; quant[quantOff + 2 * i + 1] = b;
                    var t = a + b + 1; _pres[2 + i] = (byte)(t > 0xF ? 0xF : t);
                }
            }

            // the coder has read 14 bits more than it used
            bitCount -= 16 - 2;
            if (bitPos + bitCount > endBit) throw new AacException("arithmetic decoder: out of data");
            var pos = bitPos + (bitCount > 0 ? bitCount : 0);

            // sign bits of the non-zero values
            for (var i = 0; i < blockLines; i++)
            {
                var q = quant[quantOff + i];
                if (q == 0) continue;
                if (pos >= endBit) throw new AacException("arithmetic decoder: out of data");
                var bit = (data[pos >> 3] >> (7 - (pos & 7))) & 1; pos++;
                if (bit == 0) quant[quantOff + i] = -q;
            }
            return pos;
        }
    }
}
