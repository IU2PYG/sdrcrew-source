using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>The diagonal interleaver of fldigi's MFSK / THOR (mfsk/interleave.cxx, GPL-3): <c>size</c> x <c>size</c> blocks, <c>depth</c> of them in a row.</summary>
    internal sealed class FecInterleave
    {
        public const byte Puncture = 128;
        private readonly int _size, _depth; private readonly bool _forward; private readonly byte[] _table;
        public FecInterleave(int size, int depth, bool forward) { _size = size; _depth = depth; _forward = forward; _table = new byte[size * size * depth]; Flush(); }
        public void Flush() => Array.Fill(_table, _forward ? (byte)0 : Puncture);
        private int Tab(int i, int j, int k) => _size * _size * i + _size * j + k;

        public void Symbols(byte[] psyms)
        {
            for (var k = 0; k < _depth; k++)
            {
                for (var i = 0; i < _size; i++) for (var j = 0; j < _size - 1; j++) _table[Tab(k, i, j)] = _table[Tab(k, i, j + 1)];
                for (var i = 0; i < _size; i++) _table[Tab(k, i, _size - 1)] = psyms[i];
                for (var i = 0; i < _size; i++) psyms[i] = _forward ? _table[Tab(k, i, _size - i - 1)] : _table[Tab(k, i, i)];
            }
        }

        public uint Bits(uint bits)
        {
            var syms = new byte[_size]; for (var i = 0; i < _size; i++) syms[i] = (byte)((bits >> (_size - i - 1)) & 1);
            Symbols(syms); uint o = 0; for (var i = 0; i < _size; i++) o = (o << 1) | syms[i]; return o;
        }
    }

    /// <summary>The text layer behind a stream of 4-bit symbols (tone differences): DominoEX varicode, or THOR (interleaver + K=7 Viterbi + MFSK varicode).</summary>
    internal abstract class IfkText
    {
        public event Action<char>? Char;
        /// <summary>Fraction of recent characters that looked like text: used to choose between the two sideband readings.</summary>
        public double Score;
        protected bool ScoreFromDecoder;   // THOR: the Viterbi decoder's own confidence says which reading is right, not the look of the text
        protected void Confidence(bool good) { }
        protected void Emit(int ch, bool primary)
        {
            if (primary && ch == 0) return;   // the idle character neither proves nor disproves a reading
            var ok = primary && (ch >= 32 && ch < 127 || ch == 10 || ch == 13) || !primary;
            if (!ScoreFromDecoder) Score = 0.93 * Score + (ok ? 0.07 : 0);
            if (primary && ok && Score > 0.5 && ch != 13) Char?.Invoke((char)ch);
        }
        /// <summary>One symbol: its tone difference c (already reduced to 0..17, &gt;= 16 is out of range), or puncture.</summary>
        public abstract void Nibble(int c, bool punctured);
    }

    internal sealed class IfkTextDomino : IfkText
    {
        private static readonly Dictionary<int, int> Table = Build();
        private readonly List<int> _buf = new();
        private static Dictionary<int, int> Build()
        {
            var d = new Dictionary<int, int>();
            for (var c = 0; c < DominoVaricode.Codes.Length; c++)
            {
                var code = DominoVaricode.Codes[c]; var nibbles = new List<int> { code[0] };
                for (var i = 1; i < 3; i++) { if ((code[i] & 8) != 0) nibbles.Add(code[i]); else break; }
                var key = 0; for (var i = 0; i < nibbles.Count; i++) key |= nibbles[nibbles.Count - 1 - i] << (4 * i);
                if (!d.ContainsKey(key)) d[key] = c;
            }
            return d;
        }
        public override void Nibble(int c, bool punctured)
        {
            if (c >= 16 || punctured) { _buf.Clear(); return; }
            if ((c & 8) == 0)
            {
                if (_buf.Count is >= 1 and <= 3)
                {
                    var key = 0; for (var i = 0; i < _buf.Count; i++) key |= _buf[_buf.Count - 1 - i] << (4 * i);
                    if (Table.TryGetValue(key, out var ch)) Emit(ch, ch < 256); else Emit(-1, true);
                }
                _buf.Clear();
            }
            _buf.Add(c); if (_buf.Count > 4) _buf.Clear();
        }
    }

    internal sealed class IfkTextThor : IfkText
    {
        private static readonly Dictionary<int, int> Vari = Build();
        private readonly FecInterleave _inlv; private readonly FecViterbi _vit;
        private readonly byte[] _pair = new byte[2]; private int _sym; private uint _datashreg = 1;
        public IfkTextThor(int depth, bool k15 = false)
        {
            _inlv = new FecInterleave(4, depth, false);
            _vit = k15 ? new FecViterbi(15, 18909, 26159) : new FecViterbi(7, 0x6d, 0x4f);
            _vit.SetTraceback(k15 ? 15 * 12 : 45); _vit.SetChunkSize(1); ScoreFromDecoder = true;
        }
        private double _conf;
        private static Dictionary<int, int> Build()
        {
            var d = new Dictionary<int, int>();
            for (var i = 0; i < MfskVaricodeTable.Codes.Length; i++) { var v = 0; foreach (var c in MfskVaricodeTable.Codes[i]) v = (v << 1) | (c - '0'); d.TryAdd(v, i); }
            return d;
        }
        public override void Nibble(int c, bool punctured)
        {
            var s = new byte[4];
            if (punctured || c >= 16) { Array.Fill(s, FecInterleave.Puncture); }
            else { s[3] = (byte)((c & 1) == 1 ? 255 : 0); c /= 2; s[2] = (byte)((c & 1) == 1 ? 255 : 0); c /= 2; s[1] = (byte)((c & 1) == 1 ? 255 : 0); c /= 2; s[0] = (byte)((c & 1) == 1 ? 255 : 0); }
            _inlv.Symbols(s);
            for (var i = 0; i < 4; i++) Pair(s[i]);
        }
        private void Pair(byte symbol)
        {
            _pair[0] = _pair[1]; _pair[1] = symbol; _sym = _sym != 0 ? 0 : 1;
            if (_sym != 0) return;
            var c = _vit.Decode(_pair[0], _pair[1], out var met);
            if (c < 0) return;
            // fldigi's FEC confidence: the margin of the best path over the second best tells if the decoder is following a real signal
            if (met < 255 / 2) _conf -= 2 + _conf / 2; else _conf += 2;
            _conf = Math.Clamp(_conf, 0, 100); Score = _conf / 100.0;
            _datashreg = (_datashreg << 1) | (uint)(c & 1);
            if ((_datashreg & 7) == 1)
            {
                var v = (int)(_datashreg >> 1); Emit(Vari.TryGetValue(v, out var ch) ? ch : -1, true);
                _datashreg = 1;
            }
        }
    }

    /// <summary>
    /// DominoEX 4-88 and THOR 4-22 (18 tones, incremental frequency keying) with fldigi's own receiver (<see cref="IfkReceiver"/>). The block of tones is found from the spectrum; both directions of the
    /// frequency difference are decoded at once and the one that produces readable text is shown.
    /// </summary>
    public sealed class IfkDecoder : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate;
        private readonly IfkParams _p; private readonly IfkReceiver _rx; private readonly AudioSpectrum _spectrum = new(8192, Fs, 0.7);
        private readonly IfkText[] _text; private readonly Codec.PcmResampler? _rs;
        private bool _locked; private double _cand; private int _candRun, _misses; private string _lastInfo = "";
        private int _best;
        public event Action<string>? Text;
        public event Action<string>? Info;

        internal IfkDecoder(IfkParams p)
        {
            _p = p; _rx = new IfkReceiver(p);
            _text = p.Thor ? new IfkText[] { new IfkTextThor(p.InterleaveDepth, p.K15), new IfkTextThor(p.InterleaveDepth, p.K15) } : new IfkText[] { new IfkTextDomino(), new IfkTextDomino() };
            for (var i = 0; i < 2; i++) { var k = i; _text[i].Char += ch => { if (_best == k) Text?.Invoke(ch.ToString()); }; }
            if (p.SampleRate != Fs) _rs = new Codec.PcmResampler(Fs, p.SampleRate);
            _rx.Symbol += OnSymbol; _spectrum.BlockDone += OnSpectrum;
            Info?.Invoke(Loc.T("In ascolto del segnale…", "Listening for the signal…"));
        }

        private void OnSymbol(int curr, int prev1, bool staticBurst)
        {
            for (var chain = 0; chain < 2; chain++)
            {
                var fdiff = (double)(curr - prev1); if (chain == 1) fdiff = -fdiff;
                fdiff /= _p.Doubled; fdiff /= 5;
                var outOfRange = Math.Abs(fdiff) > 17;
                var c = (int)Math.Floor(fdiff + .5) - 2; if (c < 0) c += IfkParams.NumTones;
                _text[chain].Nibble(c, staticBurst || outOfRange);
            }
            _best = _text[1].Score > _text[0].Score + 0.05 ? 1 : 0;
        }

        private void OnSpectrum()
        {
            var pw = _spectrum.Power; var n = pw.Length; var width = _p.Bandwidth;
            var lo = _spectrum.BinOf(300); var hi = _spectrum.BinOf(3300); var median = ModeDsp.Median(pw, lo, hi) + 1e-9;
            var cum = new double[n + 1]; for (var i = 0; i < n; i++) cum[i + 1] = cum[i] + pw[i];
            double Mean(double f1, double f2) { var a = Math.Clamp(_spectrum.BinOf(f1), 0, n - 1); var b = Math.Clamp(_spectrum.BinOf(f2), a + 1, n); return (cum[b] - cum[a]) / (b - a); }
            double best = 0, bestF = 0;
            for (var f = 320.0; f + width < 3280; f += 2)
            {
                var inside = Mean(f, f + width); var outside = 0.5 * (Mean(f - width * 0.5, f - 3) + Mean(f + width + 3, f + width * 1.5));
                var m = inside - 1.5 * outside; if (m > best) { best = m; bestF = f; }
            }
            if (best / median < (width > 600 ? 2.5 : 6)) { if (++_misses >= 6 && _locked && _text[_best].Score < 0.3) { _locked = false; SetInfo(Loc.T("Nessun segnale ", "No signal ") + _p.Name); } return; }
            _misses = 0;
            if (_locked && _text[_best].Score > 0.5) return;   // the text is coming out fine: do not let the changing tone mix move the frequency
            var reference = _locked ? _rx.Frequency - width / 2 : _cand;
            if (Math.Abs(bestF - reference) <= 1.5 * _p.Spacing) { _candRun++; _cand = _cand == 0 ? bestF : 0.5 * (_cand + bestF); } else { _cand = bestF; _candRun = 1; }
            if (_candRun >= (_locked ? 8 : 4) && (!_locked || Math.Abs(_cand - (_rx.Frequency - width / 2)) > 0.7 * _p.Spacing))
            {
                _rx.Frequency = Math.Round(_cand) + width / 2; _locked = true; _candRun = 0;
                SetInfo(string.Format(CultureInfo.InvariantCulture, "{0} · {1:0}-{2:0} Hz", _p.Name, _cand, _cand + width));
            }
        }

        private void SetInfo(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            _spectrum.Feed(pcm);
            if (!_locked) return;
            if (_rs == null) { foreach (var s in pcm) _rx.Feed(s); return; }
            var f = new float[pcm.Length]; for (var i = 0; i < f.Length; i++) f[i] = pcm[i];
            foreach (var x in _rs.Process(f)) _rx.Feed(x);
        }

        public void Dispose() { }
    }
}
