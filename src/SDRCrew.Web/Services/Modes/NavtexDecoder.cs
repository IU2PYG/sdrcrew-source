using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// NAVTEX, SITOR-B and AMTOR-FEC (the same thing on the air: CCIR 476, 100 baud FSK with 170 Hz shift, every character sent
    /// twice, five characters apart). The two tones are found automatically, a clock is recovered from the bit transitions, the
    /// seven-bit characters (always four marks and three spaces) are aligned by looking for that rule, and a character that arrives
    /// damaged is taken from its repeat.
    /// </summary>
    public sealed class NavtexDecoder : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate;
        private const double Baud = 100;
        private const double BitSamples = Fs / Baud;      // 80

        internal const int Ltrs = 0x5a, Figs = 0x36;

        // CCIR 476 (ITU-R M.625): code -> character, letters and figures shift; bit 0 of the code is the first bit sent
        internal static readonly char[] ToLtrs = BuildLtrs();
        internal static readonly char[] ToFigs = BuildFigs();

        private static char[] BuildLtrs()
        {
            var t = new char[128];
            void S(int code, char c) => t[code] = c;
            S(0x17, 'J'); S(0x1b, 'F'); S(0x1d, 'C'); S(0x1e, 'K'); S(0x27, 'W'); S(0x2b, 'Y'); S(0x2d, 'P'); S(0x2e, 'Q');
            S(0x35, 'G'); S(0x39, 'M'); S(0x3a, 'X'); S(0x3c, 'V'); S(0x47, 'A'); S(0x4b, 'S'); S(0x4d, 'I'); S(0x4e, 'U');
            S(0x53, 'D'); S(0x55, 'R'); S(0x56, 'E'); S(0x59, 'N'); S(0x5c, ' '); S(0x63, 'Z'); S(0x65, 'L'); S(0x69, 'H');
            S(0x6c, '\n'); S(0x71, 'O'); S(0x72, 'B'); S(0x74, 'T'); S(0x78, '\r');
            return t;
        }

        private static char[] BuildFigs()
        {
            var t = new char[128];
            void S(int code, char c) => t[code] = c;
            S(0x17, '\''); S(0x1b, '!'); S(0x1d, ':'); S(0x1e, '('); S(0x27, '2'); S(0x2b, '6'); S(0x2d, '0'); S(0x2e, '1');
            S(0x35, '&'); S(0x39, '.'); S(0x3a, '/'); S(0x3c, ';'); S(0x47, '-'); S(0x4d, '8'); S(0x4e, '7');
            S(0x53, '$'); S(0x55, '4'); S(0x56, '3'); S(0x59, ','); S(0x5c, ' '); S(0x63, '"'); S(0x65, ')'); S(0x69, '#');
            S(0x6c, '\n'); S(0x71, '9'); S(0x72, '?'); S(0x74, '5'); S(0x78, '\r');
            return t;
        }

        private static bool Valid(int code) => System.Numerics.BitOperations.PopCount((uint)code) == 4;

        private readonly FskFrontEnd _fsk = new(Baud, new double[] { 170, 85, 200 });
        private string _lastInfo = "";

        // bit clock
        private double _clock;                    // position inside the current bit, in samples
        private bool _lastSign;
        private double _lastSoft;

        // bit stream + character alignment (one tracker per polarity)
        private readonly Aligner[] _al = { new Aligner(false), new Aligner(true) };
        private bool _figures;

        public event Action<string>? Text;
        public event Action<string>? Info;

        public NavtexDecoder()
        {
            _fsk.LockChanged += l => SetInfo(l ? string.Format(CultureInfo.InvariantCulture, "SITOR-B / NAVTEX · {0:0} Hz ({1:0}/{2:0})", _fsk.FHigh - _fsk.FLow, _fsk.FLow, _fsk.FHigh) : Loc.T("Nessun segnale", "No signal"));
            Info?.Invoke(Loc.T("In ascolto del segnale…", "Listening for the signal…"));
            foreach (var a in _al) a.Code += OnCode;
        }

        private void SetInfo(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            _fsk.Feed(pcm, Soft);
        }

        private void Soft(double d)
        {
            // clock recovery: a zero crossing should fall on a bit boundary (clock = 0); nudge the clock toward it
            var sign = d > 0;
            if (sign != _lastSign)
            {
                var frac = _lastSoft / (_lastSoft - d + 1e-12);        // where between the two samples it crossed
                var t = _clock - (1 - frac);
                var err = t < BitSamples / 2 ? t : t - BitSamples;
                _clock -= 0.12 * err;
            }
            _lastSign = sign; _lastSoft = d;
            var before = _clock;
            _clock += 1;
            if (_clock >= BitSamples) _clock -= BitSamples;
            // sample in the middle of the bit (the clock is locked to the zero crossings, i.e. to the bit edges)
            if (before < BitSamples / 2 && _clock >= BitSamples / 2 || before > _clock && _clock >= BitSamples / 2)
                foreach (var a in _al) a.Push(a.Invert ? !sign : sign);
        }

        private void OnCode(Aligner a, int code, bool good)
        {
            // only one polarity can frame (the other one has three marks per character); take the better aligned one
            if (_al[0].Quality != _al[1].Quality && a != (_al[0].Quality > _al[1].Quality ? _al[0] : _al[1])) return;
            _queue.Add((code, good));
            Process();
        }

        // FEC: the character sent in an even slot is repeated five slots later. Which parity carries the first copy is found
        // from the stream itself: the right one shows equal pairs.
        private readonly List<(int Code, bool Good)> _queue = new();
        private int _parity;
        private int _slot;
        private double _scoreEven, _scoreOdd;

        private void Process()
        {
            var n = _queue.Count;
            if (n < 6) return;
            var i = n - 6;                                  // first copy at i, repeat at i + 5
            var a = _queue[i]; var b = _queue[i + 5];
            var same = a.Good && b.Good && a.Code == b.Code;
            if ((_slot & 1) == 0) _scoreEven = 0.95 * _scoreEven + (same ? 0.05 : 0); else _scoreOdd = 0.95 * _scoreOdd + (same ? 0.05 : 0);
            _parity = _scoreOdd > _scoreEven ? 1 : 0;
            if ((_slot & 1) == _parity)
            {
                var code = a.Good ? a.Code : (b.Good ? b.Code : -1);
                if (code >= 0) Emit(code);
            }
            _slot++;
            if (_queue.Count > 64) _queue.RemoveRange(0, 32);
        }

        private void Emit(int code)
        {
            if (code == Ltrs) { _figures = false; return; }
            if (code == Figs) { _figures = true; return; }
            if (code == 0x0f || code == 0x33 || code == 0x66 || code == 0x6a) return;      // alpha, beta (idle / phasing), RQ, char32
            var c = (_figures ? ToFigs : ToLtrs)[code];
            if (c == '\0' || c == '\r') return;
            Text?.Invoke(c.ToString());
        }

        public void Dispose() { }

        /// <summary>Collects bits, finds the seven-bit alignment where every character has four marks, and reports characters.</summary>
        private sealed class Aligner
        {
            private readonly bool[] _ring = new bool[7 * 40];
            private int _pos;
            private long _count;
            private int _offset = -1;
            private long _nextAt;
            public readonly bool Invert;
            private int _goodRun;

            public int Quality => _offset < 0 ? -1 : _goodRun;

            public event Action<Aligner, int, bool>? Code;

            public Aligner(bool invert) { Invert = invert; }

            public void Push(bool bit)
            {
                _ring[_pos] = bit; _pos = (_pos + 1) % _ring.Length; _count++;
                if (_offset < 0)
                {
                    if (_count % 7 == 0 && _count >= _ring.Length) TryLock();
                    return;
                }
                if (_count == _nextAt)
                {
                    var code = Read(0);
                    var good = Valid(code);
                    _goodRun = good ? Math.Min(_goodRun + 1, 20) : Math.Max(_goodRun - 3, 0);
                    if (_goodRun == 0) { _offset = -1; return; }       // lost the alignment
                    Code?.Invoke(this, code, good);
                    _nextAt += 7;
                }
            }

            private int Read(int back)
            {
                // the last 7 bits pushed, the first one sent in bit 0 of the code
                var code = 0;
                for (var i = 0; i < 7; i++)
                {
                    var idx = (_pos - 7 + i + _ring.Length - back) % _ring.Length;
                    if (_ring[idx]) code |= 1 << i;
                }
                return code;
            }

            private void TryLock()
            {
                // for every possible offset, how many of the last 40 characters look valid?
                var bestOff = -1; var bestGood = 0;
                for (var off = 0; off < 7; off++)
                {
                    var good = 0;
                    for (var k = 0; k < 38; k++)
                    {
                        var code = 0;
                        for (var i = 0; i < 7; i++)
                        {
                            var idx = (_pos + off + k * 7 + i) % _ring.Length;
                            if (_ring[idx]) code |= 1 << i;
                        }
                        if (Valid(code)) good++;
                    }
                    if (good > bestGood) { bestGood = good; bestOff = off; }
                }
                if (Environment.GetEnvironmentVariable("NAV_DEBUG") == "1" && _count % 700 == 0) Console.Error.WriteLine($"[nav] inv={Invert} count={_count} bestOff={bestOff} good={bestGood}");
                if (bestGood >= 36)
                {
                    _offset = bestOff;
                    // characters end every 7 bits starting `off` bits after the oldest bit in the ring
                    _nextAt = _count + (bestOff == 0 ? 7 : bestOff);
                    _goodRun = 8;
                }
            }
        }
    }
}
