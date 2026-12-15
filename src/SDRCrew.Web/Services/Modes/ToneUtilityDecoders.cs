using System;
using System.Collections.Generic;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    // One-tone-per-symbol utility modes: CROWD36, XPA (10 and 20 baud), XPA2.
    // The tone tables, the start/sync rules and the text conventions come from the open-source decoder Rivet
    // (Ian Wraith, GPLv3, now maintained by Priyom.org). The signal processing is our own (see ToneSymbolReceiver).

    internal abstract class ToneUtilityBase : IStreamDecoder
    {
        public event Action<string>? Text;
        public event Action<string>? Info;
        protected readonly ToneSymbolReceiver Rx;
        private long _lastSymbolTick;
        private long _samples;
        protected bool Active;
        private static readonly bool DebugTones = Environment.GetEnvironmentVariable("SDRCREW_TONEDEBUG") == "1";

        protected ToneUtilityBase(double baud, double lowHz, double highHz, double minPurity = 0.12)
        {
            Rx = new ToneSymbolReceiver(baud, lowHz, highHz, minPurity);
            Rx.Symbol += (f, p) => { _lastSymbolTick = _samples; if (DebugTones) Console.Error.Write($"{f:0}/{p:0.00} "); OnSymbol(f, p); };
        }

        protected void Say(string s) => Text?.Invoke(s);
        protected void Status(string s) => Info?.Invoke(s);
        protected abstract void OnSymbol(double freq, double purity);
        protected abstract void OnSilence();

        public void Feed(ReadOnlySpan<short> pcm)
        {
            Rx.Feed(pcm);
            _samples += pcm.Length;
            // no clean tone for 1.5 s: the transmission is over, go back to hunting
            if (Active && _samples - _lastSymbolTick > ModeCatalog.InputRate * 3 / 2) { Active = false; OnSilence(); }
        }

        public void Dispose() { }
    }

    // ------------------------------------------------------------------------------------------------------------------------------
    /// <summary>CROWD36: 34 tones 40 Hz apart from 1410 Hz, 40 baud, a Baudot-like alphabet with letters and figures shift.</summary>
    internal sealed class Crowd36Decoder : ToneUtilityBase
    {
        private static readonly string[] Letters = { "Q", "X", "W", "V", "E", "K", " ", "B", "R", "J", "", "G", "T", "F", "<fs>", "M", "Y", "C", "<cr>", "Z", "U", "L", "", "D", "I", "H", "<ls>", "S", "O", "N", "", "A", "P", "" };
        private static readonly string[] Figures = { "1", "Щ", "2", "=", "3", "(", " ", "?", "4", "Ю", "", "8", "5", "Э", "<fs>", ".", "6", ":", "<cr>", "+", "7", ")", "", " ", "8", "щ", "<ls>", "", "9", ",", "", "-", "0", "" };
        private static readonly int[] Unused = { 10, 22, 30, 33 };
        private const int CalibrateAfter = 40;

        private readonly List<double> _pend = new();
        private bool _calibrated, _figures;
        private double _grid;          // frequency of the tone with relative number 0 (a grid point, in Hz)
        private int _n0;               // tone number of relative number 0
        private int _col;

        // CROWD36 sends clean tones: anything blurred by a symbol change is skipped
        public Crowd36Decoder() : base(40, 1150, 2900, 0.3) { Status(Loc.T("CROWD36: in ascolto…", "CROWD36: listening…")); }

        protected override void OnSilence()
        {
            if (_calibrated) { Say("\n"); Status(Loc.T("CROWD36: in ascolto…", "CROWD36: listening…")); }
            _calibrated = false; _pend.Clear(); _figures = false; _col = 0;
        }

        protected override void OnSymbol(double f, double purity)
        {
            Active = true;
            if (!_calibrated)
            {
                if (purity < 0.55) return;
                _pend.Add(f);
                if (_pend.Count < CalibrateAfter) return;
                Calibrate();
                _calibrated = true; _figures = false; _col = 0;
                Say(string.Format("\n[{0:HH:mm:ss}] CROWD36 ({1:+0;-0} Hz)\n", DateTime.UtcNow, _grid - (1410 + 40 * _n0)));
                Status(Loc.T("CROWD36: agganciato", "CROWD36: locked"));
                foreach (var q in _pend) Emit(q);
                _pend.Clear();
                return;
            }
            Emit(f);
        }

        // The tones sit on a grid 40 Hz apart, but the receiver's tuning shifts the whole grid: find the fractional offset from the
        // tones themselves, then pick the whole-number offset that keeps every tone inside 0..33 and off the four unused ones,
        // as close as possible to a correctly tuned receiver.
        private void Calibrate()
        {
            double sx = 0, sy = 0;
            foreach (var f in _pend) { var a = 2 * Math.PI * f / 40.0; sx += Math.Cos(a); sy += Math.Sin(a); }
            var phase = Math.Atan2(sy, sx) / (2 * Math.PI) * 40.0;          // grid offset in Hz, -20..20
            // the grid point nearest to the nominal first tone
            var k0 = Math.Round((1410 - phase) / 40.0);
            var gridNominal = phase + 40 * k0;
            var rel = new List<int>();
            foreach (var f in _pend) rel.Add((int)Math.Round((f - gridNominal) / 40.0));
            int best = 0, bestHits = int.MaxValue, bestDist = int.MaxValue;
            for (var n0 = -40; n0 <= 70; n0++)
            {
                var hits = 0;
                foreach (var r in rel)
                {
                    var t = r + n0;
                    if (t < 0 || t > 33 || Array.IndexOf(Unused, t) >= 0) hits++;
                }
                var dist = Math.Abs(n0);
                if (hits < bestHits || (hits == bestHits && dist < bestDist)) { best = n0; bestHits = hits; bestDist = dist; }
            }
            _grid = gridNominal; _n0 = best;
        }

        private void Emit(double f)
        {
            var r = (int)Math.Round((f - _grid) / 40.0);
            var tone = r + _n0;
            if (tone < 0 || tone > 33) return;
            var ch = _figures ? Figures[tone] : Letters[tone];
            if (ch == "<ls>") { _figures = false; return; }
            if (ch == "<fs>") { _figures = true; return; }
            if (ch == "<cr>") { _figures = false; Say("\n"); _col = 0; return; }
            if (ch.Length == 0) return;
            Say(ch);
            if (++_col >= 80) { Say("\n"); _col = 0; }
        }
    }

    // ------------------------------------------------------------------------------------------------------------------------------
    /// <summary>The text rules shared by XPA and XPA2: a repeat tone, message start/end tones, groups of digits.</summary>
    internal abstract class XpaBase : ToneUtilityBase
    {
        private readonly StringBuilder _line = new();
        private string? _prev;
        private int _groups;
        protected bool Decoding;

        protected XpaBase(double baud, double lo, double hi) : base(baud, lo, hi, 0.13) { }

        protected abstract string ToneName(double freq, string? prev);

        protected void ResetText() { _line.Clear(); _prev = null; _groups = 0; }

        protected void Display(double freq)
        {
            var t = ToneName(freq, _prev);
            if (t == "R" && _prev == "End Tone") { Flush(); Say("\n"); Decoding = false; Active = false; OnEnd(); return; }
            if (t == "R") { if (_prev == null) return; t = _prev; }
            if (t == "Message Start" && _prev == "Message Start") return;
            if (t == " " && (_prev == " " || _line.Length == 0)) { _prev = t; return; }
            if (t == "UNID") { _prev = t; return; }
            var tlen = 0;
            if (t != "Sync High" && t != "Sync Low" && t != "Start High" && t != "Start Low") { tlen = t.Length; _line.Append(t); }
            _prev = t;
            if (t == "Message Start") { Drop(tlen); Flush(); Say("[Message Start]\n"); _groups = 0; return; }
            if (t == "End Tone") { Drop(tlen); Flush(); Say("[End Tone]\n"); _groups = 0; return; }
            const string blockSync = "6666622662626";
            var s = _line.ToString();
            if (s.Contains(blockSync, StringComparison.Ordinal)) { Drop(blockSync.Length); Flush(); Say("[Block Sync]\n"); _groups = 0; return; }
            if (s.Contains("4444444444", StringComparison.Ordinal)) { Drop(10); Flush(); Say("[4444444444]\n"); _groups = 0; return; }
            if (t == " " && ++_groups >= 10) { _groups = 0; Flush(); }
        }

        private void Drop(int n) { if (n > 0 && n <= _line.Length) _line.Remove(_line.Length - n, n); }
        private void Flush() { if (_line.Length > 0) { Say(_line + "\n"); _line.Clear(); } }
        protected virtual void OnEnd() { }
        protected void FlushPublic() => Flush();
    }

    /// <summary>XPA at 10 or 20 baud: tones 40 Hz apart from 520 to 1280 Hz, digits in groups.</summary>
    internal sealed class XpaDecoder : XpaBase
    {
        private readonly List<double> _hist = new();
        private double _corr;

        public XpaDecoder(int baud) : base(baud, 400, 1500) { Status(Loc.T("XPA: in ascolto…", "XPA: listening…")); }

        protected override void OnSilence() { if (Decoding) { FlushPublic(); Say("\n"); } Decoding = false; _hist.Clear(); }
        protected override void OnEnd() { _hist.Clear(); Status(Loc.T("XPA: in ascolto…", "XPA: listening…")); }

        protected override string ToneName(double f, string? prev)
        {
            f += _corr;
            const double e = 20;
            static bool Near(double f, double n, double e) => f >= n - e && f < n + e;
            if (Near(f, 520, e)) return "Start Low";
            if (Near(f, 600, e)) return "Sync Low";
            if (Near(f, 680, e)) return " ";
            if (Near(f, 720, e)) return "End Tone";
            for (var d = 0; d <= 8; d++) if (Near(f, 760 + 40 * d, e)) return d.ToString();
            if (Near(f, 1120, e)) return prev == "Sync Low" ? "Sync High" : "9";
            if (Near(f, 1160, e)) return "Message Start";
            if (Near(f, 1200, e)) return "R";
            if (Near(f, 1280, e)) return "Start High";
            return "UNID";
        }

        protected override void OnSymbol(double f, double purity)
        {
            Active = true;
            if (!Decoding)
            {
                _hist.Add(f); if (_hist.Count > 4) _hist.RemoveAt(0);
                if (_hist.Count < 4) return;
                // a low start tone twice, then the high one twice, 760 Hz above
                if (Math.Abs(_hist[0] - _hist[1]) > 16 || Math.Abs(_hist[2] - _hist[3]) > 16) return;
                var diff = _hist[2] - _hist[0];
                if (Math.Abs(diff - 760) > 40) return;
                _corr = 520 - _hist[0];
                Decoding = true; ResetText();
                Say(string.Format("\n[{0:HH:mm:ss}] XPA start tones ({1:+0;-0} Hz)\n", DateTime.UtcNow, _corr));
                Status(Loc.T("XPA: agganciato", "XPA: locked"));
                return;
            }
            Display(f);
        }
    }

    /// <summary>XPA2: 7.8125 baud, tones about 15 Hz apart from 978 to 1212 Hz; the signal may arrive inverted.</summary>
    internal sealed class Xpa2Decoder : XpaBase
    {
        private readonly List<double> _hist = new();
        private double _corr, _pivot;
        private bool _inverted;

        public Xpa2Decoder() : base(7.8125, 850, 1350) { Status(Loc.T("XPA2: in ascolto…", "XPA2: listening…")); }

        protected override void OnSilence() { if (Decoding) { FlushPublic(); Say("\n"); } Decoding = false; _hist.Clear(); }
        protected override void OnEnd() { _hist.Clear(); Status(Loc.T("XPA2: in ascolto…", "XPA2: listening…")); }

        protected override string ToneName(double raw, string? prev)
        {
            var f = _inverted ? _pivot - raw : raw + _corr;
            const double e = 9;
            static bool Near(double f, double n, double e) => f >= n - e && f < n + e;
            if (Near(f, 978, e)) return " ";
            if (Near(f, 1010, e)) return "Sync Low";
            if (Near(f, 1026, e)) return "End Tone";
            if (f >= 1041 - e && f < 1057 + e) return prev == "Sync Low" ? "Sync High" : "R";
            double[] digits = { 1073, 1088, 1104, 1119, 1134, 1151, 1167, 1182, 1197, 1212 };
            for (var d = 0; d < digits.Length; d++) if (Near(f, digits[d], e)) return d.ToString();
            return "UNID";
        }

        protected override void OnSymbol(double f, double purity)
        {
            Active = true;
            if (!Decoding)
            {
                _hist.Add(f); if (_hist.Count > 4) _hist.RemoveAt(0);
                if (_hist.Count < 4) return;
                double t1 = _hist[0], t2 = _hist[1], t3 = _hist[2], t4 = _hist[3];
                if (Math.Abs(t1 - t2) > 7 || Math.Abs(t3 - t4) > 7) return;
                // low start tone 978, high 1212: 234 Hz apart. When inverted, the pair arrives the other way round
                var diff = Math.Abs(t3 - t1);
                if (Math.Abs(diff - 234) > 40) return;
                _inverted = t3 < t1;
                _corr = 978 - t1;
                _pivot = t1 + 978;             // inverted: the sideband is flipped, f_true = pivot - f
                Decoding = true; ResetText();
                Say(string.Format("\n[{0:HH:mm:ss}] XPA2 start tones{1} ({2:+0;-0} Hz)\n", DateTime.UtcNow, _inverted ? " " + Loc.T("(invertito)", "(inverted)") : "", _corr));
                Status(Loc.T("XPA2: agganciato", "XPA2: locked"));
                return;
            }
            Display(f);
        }
    }
}
