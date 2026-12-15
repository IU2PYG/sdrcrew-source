using System;
using System.Linq;
using System.Collections.Generic;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// Looks for readable text inside a decoded bit stream (the payload of a STANAG 4285 link, or any other raw bit stream) by trying every
    /// common character framing in parallel and locking on the first one that produces a long run of well-formed, plausible characters:
    /// <list type="bullet">
    /// <item>asynchronous teleprinter framing (start bit, data, optional parity, stop bit): ITA2 5N1, ASCII 7N1/7E1/7O1 and 8N1/8E1/8O1,
    /// each least- or most-significant bit first and with normal or inverted polarity (two stop bits need no candidate of their own: the
    /// extra stop bit is read as idle);</item>
    /// <item>synchronous 8-bit ASCII bytes (no start/stop bits), in every bit alignment, either bit order.</item>
    /// </list>
    /// Random or encrypted data does not pass: an asynchronous candidate needs 31 of the last 32 frames well framed (and, for ASCII, almost all
    /// of them printable); a synchronous one needs 31 of 32 printable bytes. While locked, <see cref="Active"/> is true and the caller shows
    /// the text instead of a hex dump.
    /// </summary>
    public sealed class FramedText
    {
        private const string Ltrs = "\u0000E\nA SIU\rDRJNFCKTZLWHYPQOBG\u0000MXV\u0000";
        private const string Figs = "\u00003\n- \u000787\r\u00054',!:(5\")2#6019?&\u0000./;\u0000";

        private enum Alpha { Ita2, Ascii }

        private sealed class Cand
        {
            public string Name = "";
            public bool Sync;            // synchronous bytes, no start/stop
            public int Align;            // synchronous: bit alignment 0-7
            public int Data;             // data bits per character
            public int Parity;           // 0 none, 1 even, 2 odd
            public bool Msb;             // most significant bit first
            public bool Inverted;
            public Alpha Alphabet;

            public readonly List<byte> W = new();
            public readonly Queue<bool> Recent = new();       // framing ok per frame
            public readonly Queue<bool> Plaus = new();        // plausible character per frame
            public int Good, Plausible;
            public readonly Queue<bool> Wordy = new();         // character is a letter, digit, space or line break (a repeating cycle of punctuation is not text)
            public int WordyCount;
            public bool Figs;
            public int Skip;                                   // synchronous: bits still to drop for the alignment
            public readonly StringBuilder Pending = new();
            public double Sum; public int N; public char Prev;      // ITA2 candidates: running language-likeness score

            public int FrameLen => 1 + Data + (Parity != 0 ? 1 : 0) + 1;

            public void Reset() { W.Clear(); Recent.Clear(); Plaus.Clear(); Wordy.Clear(); WordyCount = 0; Good = 0; Plausible = 0; Figs = false; Skip = Align; Pending.Clear(); Sum = 0; N = 0; Prev = (char)0; }
        }

        private readonly List<Cand> _cands = new();
        private Cand? _lock;

        public bool Active => _lock != null;
        public bool WasActive { get; private set; }
        /// <summary>Name of the framing the detector is locked on ("ITA2 5N1", "ASCII 8N1"...), or null.</summary>
        public string? Name => _lock?.Name;

        public FramedText()
        {
            // priority order = order of this list when two candidates qualify on the same bit
            foreach (var inv in new[] { false, true })
                foreach (var msb in new[] { false, true })
                {
                    Add(new Cand { Data = 5, Parity = 0, Alphabet = Alpha.Ita2 }, msb, inv);
                    foreach (var data in new[] { 7, 8 })
                        foreach (var par in new[] { 0, 1, 2 })
                            Add(new Cand { Data = data, Parity = par, Alphabet = Alpha.Ascii }, msb, inv);
                }
            foreach (var msb in new[] { false, true })
                for (var al = 0; al < 8; al++)
                    Add(new Cand { Sync = true, Align = al, Data = 8, Alphabet = Alpha.Ascii }, msb, false);
        }

        private void Add(Cand c, bool msb, bool inv)
        {
            c.Msb = msb; c.Inverted = inv;
            if (c.Sync) c.Name = "ASCII 8 " + Loc.T("sincrono", "sync") + (msb ? " MSB" : " LSB") + " (" + Loc.T("allineamento", "alignment") + " " + c.Align + ")";
            else
            {
                var n = c.Alphabet == Alpha.Ita2 ? "ITA2 5N1" : "ASCII " + c.Data + (c.Parity == 0 ? "N" : c.Parity == 1 ? "E" : "O") + "1";
                c.Name = n + (msb ? " MSB" : "") + (inv ? " " + Loc.T("invertito", "inverted") : "");
            }
            c.Skip = c.Align;
            _cands.Add(c);
        }

        /// <summary>Feeds one bit. Text (and the framing name when a lock is made) goes to <paramref name="emit"/>.</summary>
        public void Add(byte bit, Action<string> emit)
        {
            WasActive = Active;
            if (_lock != null)
            {
                Process(_lock, bit, emit);
                if (_lock != null && !Healthy(_lock)) Drop();
                return;
            }
            foreach (var c in _cands)
            {
                Process(c, bit, emit);
                if (_lock != null) return;   // c just took the lock
            }
        }

        private void Drop()
        {
            _lock = null;
            foreach (var c in _cands) c.Reset();
        }

        private bool Healthy(Cand c) => c.Sync
            ? c.Plausible >= 24
            : c.Good >= 22 && (c.Alphabet == Alpha.Ita2 || c.Plausible >= 24);

        private bool Qualifies(Cand c) => c.Recent.Count >= 32 && c.Good >= (c.Alphabet == Alpha.Ita2 && !c.Inverted && !c.Msb ? 26 : 31) && (c.Alphabet == Alpha.Ita2 ? LooksLikeText(c) : c.Plausible >= 30 && c.WordyCount >= 24);

        // Every 5-bit value is a valid ITA2 character, so framing alone cannot tell the right bit order or polarity. The right one gives
        // text made mostly of the frequent letters of the Latin languages and spaces; a wrong one gives something close to random characters.
        // Every 5-bit value is a valid ITA2 character, so framing alone cannot tell the right bit order or polarity - and reversing the bits
        // of ITA2 keeps the letter statistics fairly similar (E<->T, A<->O, I<->N, S<->H) and swaps CR with LF. The reading whose
        // characters best fit written text (letter frequencies of the Latin languages, CR before LF) must beat the other readings clearly.
        private bool LooksLikeText(Cand c)
        {
            if (c.N < 300) return false;
            var s = c.Sum / c.N;
            // the usual reading (polarity as sent, least significant bit first) is what every teleprinter and every decoder uses: it gets the benefit of the doubt, an unusual one must clearly beat it
            var plain = !c.Inverted && !c.Msb;
            if (s < (plain ? -4.5 : -4.2)) return false;
            foreach (var o in _cands)
            {
                if (o == c || o.Alphabet != Alpha.Ita2 || o.N < 100 || o.Good < 28) continue;      // a reading whose framing fails is not a rival
                var os = o.Sum / o.N; var oPlain = !o.Inverted && !o.Msb;
                var rival = plain ? os - 0.4 : oPlain ? os + 0.4 : os + 0.05;
                if (rival > s) return false;
            }
            return true;
        }

        private static readonly Dictionary<char, double> Freq = BuildFreq();
        private static Dictionary<char, double> BuildFreq()
        {
            var d = new Dictionary<char, double>();
            void Set(string letters, double p) { foreach (var ch in letters) d[ch] = Math.Log(p / 100.0); }
            Set(" ", 16); Set("E", 10.5); Set("A", 8); Set("I", 7.5); Set("O", 6.5); Set("N", 6.5); Set("T", 5.5); Set("S", 5.5); Set("R", 5.5);
            Set("L", 4.5); Set("D", 3.5); Set("C", 3.2); Set("U", 3); Set("M", 2.5); Set("P", 2.2); Set("H", 2.2); Set("F", 1.4); Set("G", 1.3);
            Set("V", 1.3); Set("B", 1); Set("Z", 0.8); Set("Q", 0.7); Set("Y", 0.8); Set("W", 0.5); Set("K", 0.3); Set("J", 0.3); Set("X", 0.3);
            Set("0123456789", 0.7); Set(((char)10).ToString(), 1.5); Set(((char)13).ToString(), 1.5);
            return d;
        }

        private static void Learn(Cand c, string chars)
        {
            foreach (var ch in chars)
            {
                c.Sum += Freq.TryGetValue(ch, out var lp) ? lp : Math.Log(0.002);
                if (ch == (char)10 && c.Prev == (char)13) c.Sum += 4;          // CR LF in the right order
                else if (ch == (char)13 && c.Prev == (char)10) c.Sum -= 4;     // LF CR: the wrong way round
                c.Prev = ch; c.N++;
            }
        }

        private static bool IsWordy(string? ch) => ch != null && ch.Length == 1 && (char.IsLetterOrDigit(ch[0]) || ch[0] == ' ' || ch[0] == (char)10 || ch[0] == (char)13);

        private void Track(Cand c, bool ok, bool plausible, bool wordy = false)
        {
            c.Wordy.Enqueue(wordy); if (wordy) c.WordyCount++;
            if (c.Wordy.Count > 32 && c.Wordy.Dequeue()) c.WordyCount--;
            c.Recent.Enqueue(ok); if (ok) c.Good++;
            c.Plaus.Enqueue(plausible); if (plausible) c.Plausible++;
            if (c.Recent.Count > 32) { if (c.Recent.Dequeue()) c.Good--; if (c.Plaus.Dequeue()) c.Plausible--; }
        }

        private void Process(Cand c, byte rawBit, Action<string> emit)
        {
            var bit = c.Inverted ? (byte)(1 - rawBit) : rawBit;
            if (c.Sync) { ProcessSync(c, bit, emit); return; }
            c.W.Add(bit);
            var len = c.FrameLen;
            while (c.W.Count >= len)
            {
                if (c.W[0] == 1) { c.W.RemoveAt(0); continue; }        // idle mark between characters: not a framing error
                var ok = c.W[len - 1] == 1;
                var v = 0; var ones = 0;
                for (var k = 0; k < c.Data; k++)
                {
                    var b = c.W[1 + k]; ones += b;
                    if (c.Msb) v = (v << 1) | b; else v |= b << k;
                }
                if (c.Parity != 0)
                {
                    var p = c.W[1 + c.Data];
                    if (((ones + p) & 1) != (c.Parity == 1 ? 0 : 1)) ok = false;
                }
                var ch = ok ? Decode(c, v) : null;
                var plausible = ok && (c.Alphabet == Alpha.Ita2 || ch != null);
                Track(c, ok, plausible, IsWordy(ch));
                if (!ok) { if (_lock != c) c.Pending.Clear(); c.W.RemoveAt(0); continue; }
                c.W.RemoveRange(0, len);
                Output(c, ch, emit);
                if (_lock == c) continue;
                if (Qualifies(c)) { Take(c, emit); }
            }
        }

        private void ProcessSync(Cand c, byte bit, Action<string> emit)
        {
            if (c.Skip > 0) { c.Skip--; return; }
            c.W.Add(bit);
            if (c.W.Count < 8) return;
            var v = 0;
            for (var k = 0; k < 8; k++) { if (c.Msb) v = (v << 1) | c.W[k]; else v |= c.W[k] << k; }
            c.W.Clear();
            var ch = Decode(c, v);
            Track(c, true, ch != null, IsWordy(ch));
            Output(c, ch, emit);
            if (_lock != c && Qualifies(c) && c.Plausible >= 31) Take(c, emit);
        }

        private void Output(Cand c, string? ch, Action<string> emit)
        {
            if (ch == null) { if (_lock != c && c.Alphabet == Alpha.Ascii) c.Pending.Clear(); return; }
            if (ch.Length == 0) return;
            if (c.Alphabet == Alpha.Ita2) Learn(c, ch);
            ch = ch.Replace(((char)13).ToString(), "");             // CR only counts for the statistics; the line break is the LF
            if (ch.Length == 0) return;
            if (_lock == c) emit(ch);
            else { c.Pending.Append(ch); if (c.Pending.Length > 4000) c.Pending.Remove(0, c.Pending.Length - 4000); }
        }

        private void Take(Cand c, Action<string> emit)
        {
            _lock = c;
            emit(string.Format("[{0:HH:mm:ss}] {1}: {2}\n", DateTime.UtcNow, Loc.T("Testo", "Text"), c.Name));
            if (c.Pending.Length > 0) { emit(c.Pending.ToString()); c.Pending.Clear(); }
            foreach (var o in _cands) if (o != c) o.Reset();
        }

        /// <summary>Character for a decoded value: "" for a control that prints nothing, null if it is not plausible text.</summary>
        private static string? Decode(Cand c, int v)
        {
            if (c.Alphabet == Alpha.Ita2)
            {
                if (v == 27) { c.Figs = true; return ""; }
                if (v == 31) { c.Figs = false; return ""; }
                var ch = (c.Figs ? Figs : Ltrs)[v];
                if (ch == (char)10) return ((char)10).ToString();
                if (ch == (char)13) return ((char)13).ToString();
                if (ch == (char)0 || ch == (char)7 || ch == (char)5) return "";
                return ch.ToString();
            }
            if (c.Data == 7) v &= 0x7F;
            if (v == 10) return ((char)10).ToString();
            if (v == 13 || v == 9) return v == 9 ? " " : "";
            if (v >= 32 && v < 127) return ((char)v).ToString();
            return null;
        }
    }
}
