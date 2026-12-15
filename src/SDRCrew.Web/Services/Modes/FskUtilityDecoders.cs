using System;
using System.Collections.Generic;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    // Synchronous-FSK utility modes: CIS 36-50 (Russian navy), F06 / F06a (FSK 200/1000 blocks), and a raw FSK bit viewer.
    // Frame layouts follow the open-source decoder Rivet (Ian Wraith, GPLv3, maintained by Priyom.org); the demodulation is our own.

    internal static class Ita3
    {
        public static readonly int[] Vals = { 13, 37, 56, 100, 69, 21, 50, 112, 70, 74, 26, 42, 28, 19, 97, 82, 35, 11, 98, 49, 22, 76, 73, 25, 84, 81, 67, 88, 38, 14, 41, 44, 52, 104, 7 };
        public static bool Valid(int c) => Array.IndexOf(Vals, c) >= 0;
    }

    /// <summary>Common front: finds the two FSK tones, runs the bit clock, hands bits (true = high tone) to <see cref="OnBit"/>.</summary>
    internal abstract class SyncFskBase : IStreamDecoder
    {
        public event Action<string>? Text;
        public event Action<string>? Info;
        private readonly FskFrontEnd _front;
        private readonly BitClock _clock;
        private readonly string _name;
        private readonly double _baud;
        private string _lastInfo = "";

        protected SyncFskBase(string name, double baud, double[] shifts)
        {
            _name = name; _baud = baud;
            _front = new FskFrontEnd(baud, shifts);
            _clock = new BitClock(baud);
            _clock.Bit += (b, m) => OnBit(b, m);
            _front.LockChanged += l => { _clock.Reset(); OnLock(l); Report(); };
            Report();
        }

        protected void Say(string s) => Text?.Invoke(s);
        protected abstract void OnBit(bool high, double sureness);
        protected virtual void OnLock(bool locked) { }
        protected virtual string Extra => "";

        protected void Report()
        {
            var s = _front.Locked
                ? string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} · {1:0.##} Bd · {2:0} Hz ({3:0}/{4:0}){5}", _name, _baud, _front.FHigh - _front.FLow, _front.FLow, _front.FHigh, Extra)
                : string.Format("{0}: {1}", _name, Loc.T("nessun segnale", "no signal"));
            if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); }
        }

        public void Feed(ReadOnlySpan<short> pcm) => _front.Feed(pcm, _clock.Push);
        public void Dispose() { }
    }

    // ------------------------------------------------------------------------------------------------------------------------------
    /// <summary>
    /// CIS 36-50: 50 baud, 200 Hz shift. A message is: a 44-bit sync word (21 ones), a 70-bit session key (ten 7-bit ITA-3 characters,
    /// three ones each) sent twice, then the text as 7-bit characters, ended by 0x77 0x77 0x77. The text is encrypted: only the
    /// framing is readable, so the characters are shown as hex.
    /// </summary>
    internal sealed class Cis3650Decoder : SyncFskBase
    {
        private sealed class Core
        {
            private readonly bool _inv;
                private readonly bool[] _start = new bool[184];
            private bool _inMessage;
            private int _acc, _accBits, _buf21, _chars, _errors, _col;
            private readonly Action<string> _say;
            public int Messages;

            public Core(bool inv, Action<string> say) { _inv = inv; _say = say; }

            public void Push(bool high)
            {
                var bit = _inv ? high : !high;               // Rivet: a one is the LOWER tone
                if (!_inMessage)
                {
                    Array.Copy(_start, 1, _start, 0, 183); _start[183] = bit;
                    if (!StartValid()) return;
                    _inMessage = true; _acc = 0; _accBits = 0; _buf21 = 0; _chars = 0; _errors = 0; _col = 0;
                    Messages++;
                    long sync = 0; for (var i = 0; i < 44; i++) sync = (sync << 1) | (_start[i] ? 1L : 0L);
                    var key = new StringBuilder();
                    for (var i = 44; i < 114; i += 7) key.Append(Seven(i) is var v && Ita3.Valid(v) ? v.ToString("X2") + " " : "?? ");
                    _say(string.Format("\n[{0:HH:mm:ss}] CIS 36-50 {1}\nSync 0x{2:X}\n{3}: {4}\n", DateTime.UtcNow, Loc.T("inizio messaggio", "message start"), sync, Loc.T("Chiave di sessione", "Session key"), key));
                    return;
                }
                _buf21 = ((_buf21 << 1) | (bit ? 1 : 0)) & 0x1FFFFF;
                _acc = (_acc << 1) | (bit ? 1 : 0); _accBits++;
                var ended = _buf21 == 0x1DFBF7;
                if (_accBits == 7)
                {
                    var c = _acc & 0x7F; _acc = 0; _accBits = 0; _chars++;
                    string t;
                    if (Ita3.Valid(c)) t = c.ToString("X2") + " ";
                    else if (c == 0x77) t = "<EOM> ";
                    else { t = "[" + c.ToString("X2") + "] "; _errors++; }
                    _say(t); _col += t.Length;
                    if (_col >= 78) { _say("\n"); _col = 0; }
                }
                if (ended || _chars > 5000)
                {
                    _say(string.Format("\n{0} ({1} {2}, {3} {4})\n", Loc.T("Fine messaggio", "End of message"), _chars, Loc.T("caratteri", "characters"), _errors, Loc.T("con errori", "with errors")));
                    _inMessage = false; Array.Clear(_start);
                }
            }

            private int Seven(int pos) { var v = 0; for (var i = 0; i < 7; i++) v = (v << 1) | (_start[pos + i] ? 1 : 0); return v; }

            private bool StartValid()
            {
                var ones = 0; for (var i = 0; i < 44; i++) if (_start[i]) ones++;
                if (ones != 21) return false;
                var diff = 0; for (var i = 0; i < 70; i++) if (_start[44 + i] != _start[114 + i]) diff++;
                if (diff > 1) return false;
                var good = 0; for (var i = 44; i < 114; i += 7) if (Ita3.Valid(Seven(i))) good++;
                return good >= 8;
            }
        }

        private readonly Core[] _cores;
        public Cis3650Decoder() : base("CIS 36-50", 50, new[] { 200.0 })
        {
            _cores = new[] { new Core(false, Say), new Core(true, Say) };
        }

        protected override void OnBit(bool high, double sureness) { foreach (var c in _cores) c.Push(high); }
        protected override void OnLock(bool locked) { }
    }

    // ------------------------------------------------------------------------------------------------------------------------------
    /// <summary>
    /// F06 and F06a (FSK 200/1000): 200 baud, 1000 Hz shift, blocks of 288 bits that start with the sync word 0x7D12B0E6. Each block holds
    /// a frame number, 128 bits of data and a CRC-16. F06 sends numeric groups; F06a sends files (name, size, then ASCII or binary).
    /// </summary>
    internal sealed class F06Decoder : SyncFskBase
    {
        private const string Sync = "01111101000100101011000011100110";
        private const string InvSync = "10000010111011010100111100011001";
        private readonly bool[] _win = new bool[288];
        private int _count;
        private bool _inverted;
        private bool _f06a;                                   // currently reading file blocks
        private bool _ascii;
        private int _txType;                                  // 0 normal, 1 pre-transmission test text
        private int[] _msgStart = new int[8];
        private int _blocks, _bad;
        private int _sinceBlock;

        public F06Decoder(bool f06a, bool ascii) : base(f06a ? "F06a" : "F06", 200, new[] { 1000.0 })
        {
            _f06a = f06a; _ascii = ascii;
        }

        protected override string Extra => _blocks > 0 ? $" · {_blocks} {Loc.T("blocchi", "blocks")}" + (_bad > 0 ? $", CRC {Loc.T("errati", "bad")} {_bad}" : "") : "";
        protected override void OnLock(bool locked) { _count = 0; Array.Clear(_win); }

        protected override void OnBit(bool high, double sureness)
        {
            Array.Copy(_win, 1, _win, 0, 287); _win[287] = _inverted ? !high : high; _count++; _sinceBlock++;
            if (_count < 288) return;
            var d = 0; var di = 0;
            for (var i = 0; i < 32; i++)
            {
                var c = _win[i] ? '1' : '0';
                if (c != Sync[i]) d++;
                if (c != InvSync[i]) di++;
            }
            if (di < 2 && d >= 2)
            {
                // the polarity is the wrong way round: flip it for good, including what is already in the window
                _inverted = !_inverted; for (var i = 0; i < 288; i++) _win[i] = !_win[i];
                d = di;
            }
            if (d < 2) { Process(); _count = 0; _sinceBlock = 0; Array.Clear(_win); }
            else if (_sinceBlock > 2880) { _sinceBlock = 0; }
        }

        private static int Crc16(int[] data)
        {
            // CRC-16/X-25: poly 0x1021 reflected, init 0xFFFF, final xor 0xFFFF
            var crc = 0xFFFF;
            foreach (var b in data)
            {
                crc ^= b & 0xFF;
                for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x8408 : crc >> 1;
            }
            return (crc ^ 0xFFFF) & 0xFFFF;
        }

        private void Process()
        {
            var f = new int[36];
            for (var i = 0; i < 288; i++) if (_win[i]) f[i / 8] |= 0x80 >> (i % 8);
            var zeros = 0; for (var i = 5; i < 36; i++) if (f[i] == 0) zeros++;
            if (zeros >= 30) { Say("----------------------------------------\n"); return; }
            var index = (f[4] << 3) | ((f[5] & 224) >> 5);
            var d = new int[16];
            d[0] = (f[6] & 0xf0) | ((f[8] >> 4) & 0x0f); d[1] = (f[10] & 0xf0) | ((f[12] >> 4) & 0x0f);
            d[2] = (f[14] & 0xf0) | ((f[16] >> 4) & 0x0f); d[3] = (f[18] & 0xf0) | ((f[20] >> 4) & 0x0f);
            d[4] = (f[22] & 0xf0) | (f[6] & 0x0f); d[5] = ((f[8] << 4) & 0xf0) | (f[10] & 0x0f);
            d[6] = ((f[12] << 4) & 0xf0) | (f[14] & 0x0f); d[7] = ((f[16] << 4) & 0xf0) | (f[18] & 0x0f);
            d[8] = ((f[20] << 4) & 0xf0) | (f[22] & 0x0f); d[9] = (f[7] & 0xf0) | ((f[9] >> 4) & 0x0f);
            d[10] = (f[11] & 0xf0) | ((f[13] >> 4) & 0x0f); d[11] = (f[15] & 0xf0) | ((f[17] >> 4) & 0x0f);
            d[12] = (f[19] & 0xf0) | ((f[21] >> 4) & 0x0f); d[13] = (f[23] & 0xf0) | (f[7] & 0x0f);
            d[14] = ((f[9] << 4) & 0xf0) | (f[11] & 0x0f); d[15] = ((f[13] << 4) & 0xf0) | (f[15] & 0x0f);
            var crc = ((f[17] << 12) & 0xffff) | ((f[19] << 8) & 0xfff) | ((f[21] << 4) & 0xff) | (f[23] & 0xf);
            var ok = crc == Crc16(d);
            _blocks++; if (!ok) _bad++;
            Report();
            var crcTxt = ok ? "CRC OK" : "CRC " + Loc.T("ERRATO", "ERROR");

            if (index % 16 == 0)
            {
                var count = (d[0] << 3) | (d[1] >> 5); var msgs = d[1] & 0x1f;
                if (msgs > 7) ok = false;
                Say($"[#{index}] [INFO] {count} {Loc.T("blocchi", "blocks")}, {msgs} {Loc.T("messaggi", "message(s)")} | {(ok ? "CRC OK" : "CRC " + Loc.T("ERRATO", "ERROR"))}\n");
                if (ok)
                {
                    var pos = new int[8];
                    for (var i = 0; i < 7; i++) pos[i] = (d[2 + 2 * i] << 3) | (d[3 + 2 * i] >> 5);
                    _msgStart = pos;
                    var sb = new StringBuilder();
                    for (var i = 0; i < 7 && pos[i] != 0; i++) { if (i > 0) sb.Append(", "); sb.Append($"{Loc.T("Messaggio", "Message")} {i + 1} @ #{pos[i]}"); }
                    if (sb.Length > 0) Say("[INFO] " + sb + "\n");
                }
                return;
            }

            var digits = new int[14];
            digits[0] = (d[0] << 2) | (d[1] >> 6); digits[1] = ((d[1] << 4) & 0x3ff) | (d[2] >> 4);
            digits[2] = ((d[2] << 6) & 0x3ff) | (d[3] >> 2); digits[3] = ((d[3] << 8) & 0x3ff) | d[4];
            digits[4] = (d[5] << 2) | (d[6] >> 6); digits[5] = ((d[6] << 4) & 0x3ff) | (d[7] >> 4);
            digits[6] = ((d[7] << 6) & 0x3ff) | (d[8] >> 2); digits[7] = ((d[8] << 8) & 0x3ff) | d[9];
            digits[8] = (d[10] << 2) | (d[11] >> 6); digits[9] = ((d[11] << 4) & 0x3ff) | (d[12] >> 4);
            digits[10] = ((d[12] << 6) & 0x3ff) | (d[13] >> 2); digits[11] = ((d[13] << 8) & 0x3ff) | d[14];
            digits[12] = d[15] >> 4; digits[13] = d[15] & 0x0f;

            if (index == 1 && d[0] == 0x34 && d[1] == 0x36) _txType = 1;
            else if ((index == 1 && d[0] == 0 && d[1] == 0) || (index > 1 && index % 16 != 0 && ok && BadF06Digits(digits)))
            {
                if (!_f06a) Say("[INFO] " + Loc.T("Blocco F06a riconosciuto: passo alla decodifica F06a.", "F06a block detected: switching to F06a decoding.") + "\n");
                _f06a = true; _txType = 0;
            }
            else if (index == 1 && d[0] == 0x1b)
            {
                if (_f06a) Say("[INFO] " + Loc.T("Intestazione F06 standard: passo alla decodifica F06.", "Standard F06 header: switching to F06 decoding.") + "\n");
                _f06a = false; _txType = 0;
            }

            if (_txType == 1)
            {
                var t = new StringBuilder();
                foreach (var b in d) t.Append(b >= 32 && b < 127 ? (char)b : '.');
                Say($"[#{index}] {t} | {crcTxt}\n");
            }
            else if (!_f06a)
            {
                Say(string.Format("[#{0}] {1:000}{2:000}{3:000}{4:000}{5:000}{6:000}{7:000}{8:000}{9:000}{10:000}{11:000}{12:000}{13}{14} | {15}\n",
                    index, digits[0], digits[1], digits[2], digits[3], digits[4], digits[5], digits[6], digits[7], digits[8], digits[9], digits[10], digits[11], digits[12], digits[13], crcTxt));
            }
            else
            {
                if (IsHeader(index))
                {
                    var name = new StringBuilder();
                    for (var i = 4; i < 16; i++) { if (d[i] == 0) continue; if (d[i] < 32 || d[i] >= 127) name.Append($"[0x{d[i]:x2}]"); else name.Append((char)d[i]); }
                    var size = (d[0] << 24) | (d[1] << 16) | (d[2] << 8) | d[3];
                    Say($"[#{index}] [INFO] {Loc.T("File", "File")} {name}, {size} bytes | {crcTxt}\n");
                    return;
                }
                var first = IsHeader(index - 1) ? 4 : 0;
                if (first == 4) Say($"[#{index}] [INFO] CRC {Loc.T("del contenuto", "of the file")}: 0x{d[0]:x2}{d[1]:x2}{d[2]:x2}{d[3]:x2} | {crcTxt}\n");
                var sb = new StringBuilder();
                if (_ascii)
                {
                    var nonPrint = 0;
                    for (var i = first; i < 16; i++)
                    {
                        if (d[i] == 0 && ok) { sb.Append("<EOF>"); break; }
                        if (d[i] == 13 && ok) sb.Append("<CR>");
                        else if (d[i] == 10 && ok) sb.Append("<LF>");
                        else if (d[i] < 32 || d[i] >= 127) { sb.Append($"[0x{d[i]:x2}]"); nonPrint++; }
                        else sb.Append((char)d[i]);
                    }
                    if (nonPrint > 10 && ok) { _ascii = false; Say("[INFO] " + Loc.T("Il file non sembra ASCII: continuo in binario.", "The file does not look like ASCII: continuing in binary.") + "\n"); }
                }
                else for (var i = first; i < 16; i++) sb.Append(d[i].ToString("x2"));
                Say($"[#{index}] {sb} | {crcTxt}\n");
            }
        }

        private bool IsHeader(int index) { foreach (var p in _msgStart) if (p == index && p != 0) return true; return false; }
        private static bool BadF06Digits(int[] di) { for (var i = 0; i < di.Length; i++) if ((i < 12 && di[i] > 999) || (i > 11 && di[i] > 9)) return true; return false; }
    }

    // ------------------------------------------------------------------------------------------------------------------------------
    /// <summary>Raw FSK: shows the bits of an unknown FSK signal (1 = the higher tone) so they can be studied; both polarities by choice.</summary>
    internal sealed class RawFskDecoder : SyncFskBase
    {
        private int _col;
        public RawFskDecoder(double baud) : base($"FSK {baud:0.##} Bd", baud, new[] { 85.0, 170, 200, 340, 425, 450, 500, 850, 1000 }) { }
        protected override void OnBit(bool high, double sureness)
        {
            Say(high ? "1" : "0");
            if (++_col >= 80) { Say("\n"); _col = 0; }
        }
        protected override void OnLock(bool locked) { if (_col > 0) { Say("\n"); _col = 0; } }
    }
}
