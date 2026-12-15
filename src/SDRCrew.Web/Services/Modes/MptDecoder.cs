using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// MPT 1327 trunked radio signalling (1200 bit/s FFSK, 1200 / 1800 Hz) on the audio of an NBFM receiver, control channel and traffic channel.
    /// Written from the published standard (MPT 1327, 1997 issue): 64-bit codewords (48 information bits + 15 BCH bits from the cyclic
    /// code with g(x) = x^15+x^14+x^13+x^11+x^4+x^2+1, bit 63 inverted, + even parity), codeword synchronisation SYNC (control channel) or
    /// SYNT (traffic channel). The receiver runs eight bit-timing phases in both polarities, accepts a codeword only after a
    /// synchronisation sequence (or right after a valid codeword) and then names the address codewords: GTC, ALH..., ACK..., AHY/RQ..., MAINT, MARK,
    /// CLEAR, MOVE, BCAST, with the unit identities as prefix-ident.
    /// </summary>
    public sealed class MptDecoder : IStreamDecoder
    {
        private const int Phases = Ffsk1200Slicer.Phases;
        public event Action<string>? Text;
        public event Action<string>? Info;
        public Action<string>? Trace;
        public void Dispose() { }

        private readonly Ffsk1200Slicer _slicer = new();
        private long _n => _slicer.Samples;

        private sealed class Machine
        {
            public readonly List<byte> Bits = new();
            public bool Chain; public int ChainAt;               // the next codeword is expected at Bits[ChainAt]
            public bool Traffic; public int Pol;
            public long BitsBase;                                 // number of bits dropped from the front
        }
        private readonly Machine[] _m = new Machine[Phases * 2];

        private string _lastInfo = "";
        private int _words, _messages; private long _lastGood;
        private int _sys = -1;
        private string _lastLine = ""; private int _repeat;
        private readonly List<(ulong word, long at)> _recent = new();
        private bool _locked; private readonly int[] _polVote = new int[2];

        public MptDecoder()
        {
            for (var i = 0; i < _m.Length; i++) _m[i] = new Machine { Pol = i % 2 };
            _slicer.OnBit = (p, b, at) => Bit(p, b, at);
            Status(Loc.T("MPT 1327: in ascolto…", "MPT 1327: listening…"));
        }
        private void Status(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            _slicer.Feed(pcm);
            if (_locked && _n - _lastGood > 8 * 8000) { _locked = false; Flush(); Emit(string.Format("[{0:HH:mm:ss}] MPT 1327 {1}\n", DateTime.UtcNow, Loc.T("segnale perso", "signal lost"))); Status(Loc.T("MPT 1327: nessun segnale", "MPT 1327: no signal")); _sys = -1; }
        }

        // ---- code ------------------------------------------------------------------------------------------------------------------------
        private static int Rem(IList<byte> b, int start, int len)
        {
            var r = 0;
            for (var i = 0; i < len; i++) { r = (r << 1) | b[start + i]; if ((r & 0x8000) != 0) r ^= 0xE815; }
            return r & 0x7FFF;
        }
        private static bool Valid(IList<byte> b, int start)
        {
            if (Rem(b, start, 63) != 1) return false;
            var par = 0; for (var i = 0; i < 64; i++) par ^= b[start + i];
            return par == 0;
        }
        private static int Sync16(IList<byte> b, int start)
        {
            var w = 0; for (var i = 0; i < 16; i++) w = (w << 1) | b[start + i];
            if (BitOperations.PopCount((uint)(w ^ 0xC4D7)) <= 1) return 1;
            if (BitOperations.PopCount((uint)(w ^ 0x3B28)) <= 1) return 2;
            return 0;
        }

        // ---- bit stream handling ---------------------------------------------------------------------------------------------------------
        private void Bit(int phase, byte bit, long at)
        {
            for (var pol = 0; pol < 2; pol++)
            {
                var m = _m[phase * 2 + pol]; var b = (byte)(bit ^ pol);
                m.Bits.Add(b);
                var n = m.Bits.Count;
                if (m.Chain)
                {
                    if (n >= m.ChainAt + 64)
                    {
                        if (Valid(m.Bits, m.ChainAt)) { Word(m, m.ChainAt, at); m.ChainAt += 64; }
                        else { m.Chain = false; }
                    }
                }
                if (!m.Chain && n >= 80)
                {
                    var s = Sync16(m.Bits, n - 80);
                    if (s != 0 && Valid(m.Bits, n - 64)) { m.Traffic = s == 2; m.Chain = true; m.ChainAt = n; Word(m, n - 64, at); }
                }
                if (n > 4000)
                {
                    var drop = n - 200; m.Bits.RemoveRange(0, drop); m.ChainAt -= drop; m.BitsBase += drop;
                    if (m.ChainAt < 0) m.Chain = false;
                }
            }
        }

        private void Word(Machine m, int start, long at)
        {
            ulong w = 0; for (var i = 0; i < 64; i++) w = (w << 1) | m.Bits[start + i];
            // The code cannot tell the polarity (the inverted stream is a code word too, and SYNT is the inverse of SYNC): the system
            // codewords can (A = 0, preamble 1010..., check bits = SYNC or SYNT); until one is seen, 1200 Hz = binary one is assumed.
            if (Field(w, 1, 1) == 0 && Field(w, 33, 16) == 0xAAAA && ((w & 0xFFFF) == 0xC4D7 || (w & 0xFFFF) == 0x3B28)) _polVote[m.Pol]++;
            var chosen = _polVote[0] > _polVote[1] ? 0 : 1;
            if (m.Pol != chosen) return;
            // the same codeword seen by the neighbouring timing phases (within a bit or two): once only
            _recent.RemoveAll(r => at - r.at > 40);
            foreach (var r in _recent) if (r.word == w) return;
            _recent.Add((w, at));
            _words++; _lastGood = _n;
            if (!_locked) { _locked = true; Emit(string.Format("\n[{0:HH:mm:ss}] MPT 1327 {1}\n", DateTime.UtcNow, Loc.T("agganciato", "locked"))); }
            var pre = start >= 16 ? Sync16(m.Bits, start - 16) : 0;          // 1 = SYNC, 2 = SYNT right before this codeword
            Trace?.Invoke($"word {w:X16} preceded by {(pre == 1 ? "SYNC" : pre == 2 ? "SYNT" : "-")}");
            Decode(w, pre, (int)(w & 0xFFFF));
        }

        // ---- codeword meaning ---------------------------------------------------------------------------------------------------------------
        private static ulong Field(ulong w, int firstBit, int len) => (w >> (64 - (firstBit - 1) - len)) & ((1UL << len) - 1);   // bit 1 = most significant
        private static string Id(ulong pfix, ulong ident) => string.Format(CultureInfo.InvariantCulture, "{0}-{1}", pfix, ident);
        private static string SpecialIdent(ulong pfix, ulong ident)
        {
            if (pfix == 127 && ident == 8191) return "ALLI";
            if (ident == 8191) return "ALLI";
            if (ident == 8190) return "PSTNGI"; if (ident == 8189) return "PABXI"; if (ident == 8188) return "TSCI"; if (ident == 8187) return "DUMMYI"; if (ident == 8186) return "INCI";
            return "";
        }
        private static string Who(ulong pfix, ulong ident) { var sp = SpecialIdent(pfix, ident); return sp.Length > 0 ? sp : Id(pfix, ident); }

        private void Decode(ulong w, int pre, int post)
        {
            var sb = new StringBuilder();
            sb.AppendFormat("[{0:HH:mm:ss}] {1} ", DateTime.UtcNow, pre == 2 ? "TCH" : pre == 1 ? "CCH" : "   ");
            var address = Field(w, 1, 1) == 1;
            if (!address)
            {
                // data codeword; the control channel system codeword has the preamble 1010... in bits 33-48
                var preamble = Field(w, 33, 16);
                if (preamble == 0xAAAA && post == 0x3B28)
                {
                    var dsys = (int)Field(w, 2, 15);
                    Line(string.Format(CultureInfo.InvariantCulture, "{0}DCSC SYS {1:X4} ({2})", sb, dsys, Loc.T("canale dati: identita' del sistema", "data channel: system identity")), false);
                    _lastGood = _n; return;
                }
                if (preamble == 0xAAAA)
                {
                    var sys = (int)Field(w, 2, 15);
                    if (sys != _sys) { _sys = sys; Line(string.Format(CultureInfo.InvariantCulture, "{0}SYS {1:X4} ({2})", sb, sys, Loc.T("identita' del sistema", "system identity")), true); }
                    _lastGood = _n; Status(StatusLine()); return;
                }
                Line(sb + string.Format(Loc.T("codeword dati: {0:X12}", "data codeword: {0:X12}"), Field(w, 2, 47) << 1 >> 1), false);
                return;
            }
            var pfix = Field(w, 2, 7); var id1 = Field(w, 9, 13);
            if (Field(w, 22, 1) == 0)
            {
                // Go To Channel
                var data = Field(w, 23, 1) == 1; var chan = Field(w, 24, 10); var pf2 = pfix; var id2 = Field(w, 34, 13);
                sb.AppendFormat("GTC  {0}  {1} {2}  {3} {4}", Who(pfix, id1), Loc.T("canale", "channel"), chan, Loc.T("con", "with"), Who(pfix, id2));
                sb.Append(data ? Loc.T("  (dati)", "  (data)") : Loc.T("  (fonia)", "  (speech)"));
                _ = pf2;
                Line(sb.ToString(), false); _messages++; Status(StatusLine()); return;
            }
            var cat = (int)Field(w, 23, 3); var type = (int)Field(w, 26, 2); var func = (int)Field(w, 28, 3);
            if (cat == 0)
            {
                var name = (type, func) switch
                {
                    (0, 0) => "ALH", (0, 1) => "ALHS", (0, 2) => "ALHD", (0, 3) => "ALHE", (0, 4) => "ALHR", (0, 5) => "ALHX", (0, 6) => "ALHF",
                    (1, 0) => "ACK", (1, 1) => "ACKI", (1, 2) => "ACKQ", (1, 3) => "ACKX", (1, 4) => "ACKV", (1, 5) => "ACKE", (1, 6) => "ACKT", (1, 7) => "ACKB",
                    (2, 0) => "AHY/RQS", (2, 2) => "AHYX/RQX", (2, 3) => "RQT", (2, 4) => "RQE", (2, 5) => "AHYP/RQR", (2, 6) => "AHYQ/RQQ", (2, 7) => "AHYC/RQC",
                    (3, 0) => "MARK", (3, 1) => "MAINT", (3, 2) => "CLEAR", (3, 3) => "MOVE", (3, 4) => "BCAST",
                    _ => "CAT0 type " + type + " func " + func
                };
                if (type == 0)
                {
                    var chan4 = Field(w, 31, 4); var wt = Field(w, 35, 3); var m = Field(w, 40, 5); var nn = Field(w, 45, 4);
                    sb.AppendFormat("{0}  {1}  {2} N={3}, M={4}", name, Who(pfix, id1), Loc.T("invito ad accedere (Aloha)", "access invitation (Aloha)"), nn, m);
                    _ = chan4; _ = wt;
                }
                else if (type == 1 || type == 2)
                {
                    var id2 = Field(w, 31, 13);
                    sb.AppendFormat("{0}  {1}  {2}  {3}", name, Who(pfix, id1), type == 1 ? Loc.T("per", "to") : "↔", Who(pfix, id2));
                }
                else if (type == 3 && func == 1)
                {
                    var chan = Field(w, 31, 10); var oper = (int)Field(w, 41, 3);
                    var ops = new[] { Loc.T("PTT premuto", "pressel on"), Loc.T("PTT rilasciato", "pressel off"), Loc.T("messaggio periodico", "periodic"), Loc.T("fine uso canale", "disconnect"), "spare", "-", Loc.T("sgombera radio", "clear down"), Loc.T("disabilita trasmissione", "disable transmission") };
                    sb.AppendFormat("MAINT  {0}  {1} {2}  {3}", Who(pfix, id1), Loc.T("canale", "channel"), chan, ops[oper]);
                }
                else if (type == 3 && func == 0)
                {
                    sb.AppendFormat("MARK  {0} {1}  SYS {2:X4}", Loc.T("canale (4 bit bassi)", "channel (low 4 bits)"), Field(w, 2, 4), Field(w, 7, 15));
                }
                else if (type == 3 && func == 2)
                {
                    sb.AppendFormat("CLEAR  {0} {1}  {2} {3}", Loc.T("canale", "channel"), Field(w, 2, 10), Loc.T("controllo", "control"), Field(w, 12, 10));
                }
                else if (type == 3 && func == 3)
                {
                    sb.AppendFormat("MOVE  {0}  {1} {2}", Who(pfix, id1), Loc.T("al canale di controllo", "to control channel"), Field(w, 31, 10));
                }
                else
                {
                    sb.AppendFormat("{0}  {1}  {2:X12}", name, Who(pfix, id1), Field(w, 31, 18));
                }
            }
            else
            {
                sb.AppendFormat(Loc.T("CAT {0} ({1})  {2}  {3:X12}", "CAT {0} ({1})  {2}  {3:X12}"), cat,
                    cat == 1 ? Loc.T("messaggio a indirizzo singolo / dati brevi", "single address / short data") : cat == 2 ? Loc.T("dati standard", "standard data") : cat == 5 ? Loc.T("dati standard JOB/TASK", "standard data JOB/TASK") : Loc.T("riservato/spare", "reserved/spare"),
                    Who(pfix, id1), Field(w, 26, 23));
            }
            Line(sb.ToString(), false); _messages++; Status(StatusLine());
        }

        private string StatusLine() => string.Format(CultureInfo.InvariantCulture, "MPT 1327{0} · {1} {2} · {3} {4}", _sys >= 0 ? " · SYS " + _sys.ToString("X4") : "", _words, Loc.T("codeword", "codewords"), _messages, Loc.T("messaggi", "messages"));

        // identical lines in a row are shown once with a counter
        private void Line(string s, bool always)
        {
            var key = s.Length > 11 ? s.Substring(11) : s;
            if (!always && key == _lastLine) { _repeat++; return; }
            Flush();
            _lastLine = key; Emit(s + "\n");
        }
        private void Flush()
        {
            if (_repeat > 0) { Emit(string.Format("      ↑ {0}× {1}\n", _repeat, Loc.T("ripetuto", "repeated"))); _repeat = 0; }
        }
        private void Emit(string s) => Text?.Invoke(s);
    }
}
