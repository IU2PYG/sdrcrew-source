using System;
using System.Collections.Generic;
using System.Text;

namespace SDRCrew.Web.Services.Pager
{
    /// <summary>
    /// POCSAG (ITU-R Recommendation M.584) receiver, written from the recommendation: bit slicer with a zero-crossing clock, the 32-bit synchronisation codeword, batches of
    /// 8 frames x 2 codewords, BCH(31,21) with an overall even parity bit (up to two bit errors corrected), address and message codewords, numeric (BCD) and alphanumeric
    /// (7-bit) message text. Feed it the audio of an FM demodulator (any sample rate); one instance listens to one bit rate (512, 1200 or 2400 baud), either polarity.
    /// </summary>
    public sealed class PocsagDecoder
    {
        public const uint SyncWord = 0x7CD215D8;
        public const uint IdleWord = 0x7A89C197;
        private const uint Generator = 0x769;                // x^10 + x^9 + x^8 + x^6 + x^5 + x^3 + 1

        public event Action<PagerMessage>? Message;

        private readonly int _baud;
        private readonly double _sps;
        private readonly double _lpAlpha;
        private double _lp, _dc, _phase; private bool _prevPos; private bool _have;
        private uint _shift;                                  // last 32 raw bits (the newest in bit 0)
        private bool _invert;                                 // the polarity found with the synchronisation word
        private bool _inBatch; private int _cwIndex; private int _bitsInWord; private uint _word; private int _missedSync;
        // the message being assembled
        private bool _haveMsg; private long _addr; private int _func; private readonly List<uint> _data = new();
        public long CodewordsCorrected { get; private set; }
        public long Batches { get; private set; }
        public long MessagesOut { get; private set; }
        public double FrequencyMHz { get; set; }

        public PocsagDecoder(int baud, double sampleRateHz)
        {
            _baud = baud; _sps = sampleRateHz / baud;
            _lpAlpha = 1 - Math.Exp(-2 * Math.PI * (baud * 0.7) / sampleRateHz);
        }

        public string ProtocolName => "POCSAG" + _baud;

        public void Process(ReadOnlySpan<float> audio)
        {
            foreach (var s in audio)
            {
                _lp += _lpAlpha * (s - _lp);
                if (!_have) { _dc = _lp; _have = true; }
                _dc += 0.0004 * (_lp - _dc) * (_baud / 1200.0 + 0.5);
                var x = _lp - _dc;
                var pos = x > 0;
                if (pos != _prevPos) _phase -= 0.12 * (_phase - 0.5);        // a transition belongs at the bit boundary (phase 0.5, as the sampling point is phase 0)
                _prevPos = pos;
                _phase += 1.0 / _sps;
                if (_phase >= 1.0) { _phase -= 1.0; Bit(pos); }
            }
        }

        private void Bit(bool pos)
        {
            var b = pos ? 1u : 0u;
            _shift = (_shift << 1) | b;
            if (!_inBatch)
            {
                // either polarity: a transmitted 1 is the lower frequency, so a positive discriminator output is a 0 on the usual FM demodulators
                var direct = BitOps.Pop(_shift ^ SyncWord) <= 2;
                var inv = BitOps.Pop(~_shift ^ SyncWord) <= 2;
                if (direct || inv)
                {
                    _invert = !direct && inv ? true : (direct && inv ? _invert : false);
                    _inBatch = true; _cwIndex = 0; _bitsInWord = 0; _word = 0; _missedSync = 0;
                    Batches++;
                }
                return;
            }
            var bit = _invert ? b ^ 1u : b;
            _word = (_word << 1) | bit;
            if (++_bitsInWord < 32) return;
            _bitsInWord = 0;
            Codeword(_word);
            _word = 0;
        }

        private void Codeword(uint raw)
        {
            if (_cwIndex == 16)
            {
                // the synchronisation codeword of the next batch (a missing one, three times in a row, ends the transmission)
                if (BitOps.Pop(raw ^ SyncWord) <= 4) { _missedSync = 0; _cwIndex = 0; Batches++; return; }
                if (++_missedSync >= 1) { Finish(); EndBatches(); return; }
            }
            var cw = Correct(raw, out var ok);
            if (!ok) { Finish(); _cwIndex++; return; }      // an unreadable codeword ends the message in progress
            var frame = _cwIndex / 2; _cwIndex++;
            if (cw == IdleWord) { Finish(); return; }
            if ((cw & 0x80000000) == 0)
            {
                Finish();
                _haveMsg = true; _addr = ((cw >> 13) & 0x3FFFF) << 3 | (uint)frame; _func = (int)((cw >> 11) & 3); _data.Clear();
            }
            else if (_haveMsg) _data.Add((cw >> 11) & 0xFFFFF);
        }

        private void EndBatches() { _inBatch = false; _shift = 0; }

        /// <summary>Sends what is left of the message in progress (call it when the channel goes quiet).</summary>
        public void Flush() { Finish(); }

        private void Finish()
        {
            if (!_haveMsg) return;
            _haveMsg = false;
            var numeric = _func == 0;
            string text;
            if (_data.Count == 0) text = "";
            else if (numeric) text = Numeric();
            else text = Alpha();
            MessagesOut++;
            Message?.Invoke(new PagerMessage { FrequencyMHz = FrequencyMHz, Protocol = ProtocolName, Address = _addr, Function = _func, Text = text, IsNumeric = numeric && text.Length > 0 });
            _data.Clear();
        }

        private string Numeric()
        {
            const string digits = "0123456789*U -][";
            var sb = new StringBuilder();
            foreach (var d in _data)
                for (var n = 0; n < 5; n++)
                {
                    var nib = (int)((d >> (16 - 4 * n)) & 0xF);
                    var v = ((nib & 1) << 3) | ((nib & 2) << 1) | ((nib & 4) >> 1) | ((nib & 8) >> 3);   // the least significant bit goes first
                    sb.Append(digits[v]);
                }
            return sb.ToString().TrimEnd();
        }

        private string Alpha()
        {
            var sb = new StringBuilder(); var acc = 0; var nb = 0;
            foreach (var d in _data)
                for (var i = 19; i >= 0; i--)
                {
                    acc |= (int)((d >> i) & 1) << nb;                   // the first transmitted bit is the least significant of the character
                    if (++nb == 7)
                    {
                        if (acc == 0x04) { return Tidy(sb); }            // EOT
                        if (acc != 0) sb.Append(acc is 10 or 13 ? ' ' : acc >= 32 && acc < 127 ? (char)acc : '.');
                        acc = 0; nb = 0;
                    }
                }
            return Tidy(sb);
        }

        private static string Tidy(StringBuilder sb) => sb.ToString().Trim();

        // ---------- BCH(31,21) + parity ----------

        public static uint Syndrome31(uint word31)
        {
            var r = word31;
            for (var i = 30; i >= 10; i--) if ((r & (1u << i)) != 0) r ^= Generator << (i - 10);
            return r & 0x3FF;
        }

        /// <summary>Builds the 32-bit codeword for 21 data bits (the check bits and the even parity bit are added).</summary>
        public static uint Encode(uint data21)
        {
            var w = data21 << 10;
            var r = Syndrome31(w);
            w |= r;
            var cw = w << 1;
            if ((BitOps.Pop(w) & 1) != 0) cw |= 1;
            return cw;
        }

        /// <summary>Checks a received codeword and corrects up to two bit errors. <paramref name="ok"/> is false when it cannot be repaired.</summary>
        private uint Correct(uint cw, out bool ok)
        {
            var r = CorrectWord(cw, out ok, out var fixedBits); if (fixedBits > 0) CodewordsCorrected++;
            return r;
        }

        /// <summary>The same check and repair for any BCH(31,21)+parity codeword (POCSAG and FLEX share it); the bit sent first is the most significant one.</summary>
        public static uint CorrectWord(uint cw, out bool ok, out int corrected)
        {
            corrected = 0;
            if (Valid(cw)) { ok = true; return cw; }
            for (var i = 0; i < 32; i++) { var c = cw ^ (1u << i); if (Valid(c)) { corrected = 1; ok = true; return c; } }
            for (var i = 0; i < 32; i++)
                for (var j = i + 1; j < 32; j++)
                {
                    var c = cw ^ (1u << i) ^ (1u << j);
                    if (Valid(c)) { corrected = 2; ok = true; return c; }
                }
            ok = false; return cw;
        }

        public static bool IsValid(uint cw) => Valid(cw);
        private static bool Valid(uint cw) => Syndrome31(cw >> 1) == 0 && (BitOps.Pop(cw) & 1) == 0;
    }

    internal static class BitOps
    {
        public static int Pop(uint v) => System.Numerics.BitOperations.PopCount(v);
    }
}
