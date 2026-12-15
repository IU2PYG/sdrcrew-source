using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>Throb 1/2/4 (9 tones, two tones at a time, 45 symbols) and ThrobX 1/2/4 (11 tones, 55 symbols): rates, tone sets and the symbol tables of fldigi's throb.cxx (GPL-3, W1HKJ).</summary>
    internal sealed record ThrobParams(string Id, string Name, int SymLen, bool X, bool Wide, int FldigiModem)
    {
        public int NumTones => X ? 11 : 9;
        public int NumChars => X ? 55 : 45;
        public double[] Freqs => X ? (Wide ? XWid : XNar) : (Wide ? Wid : Nar);
        public const int SampleRate = 8000, DownSample = 32;
        public double Bandwidth => Freqs[NumTones - 1] - Freqs[0];
        public bool FullPulse => SymLen == 2048;
        private static readonly double[] Nar = { -32, -24, -16, -8, 0, 8, 16, 24, 32 }, Wid = { -64, -48, -32, -16, 0, 16, 32, 48, 64 };
        private static readonly double[] XNar = { -39.0625, -31.25, -23.4375, -15.625, -7.8125, 0, 7.8125, 15.625, 23.4375, 31.25, 39.0625 };
        private static readonly double[] XWid = { -78.125, -62.5, -46.875, -31.25, -15.625, 0, 15.625, 31.25, 46.875, 62.5, 78.125 };

        public static readonly ThrobParams[] All =
        {
            new("throb1", "Throb 1", 8192, false, false, 132), new("throb2", "Throb 2", 4096, false, false, 133), new("throb4", "Throb 4", 2048, false, true, 134),
            new("throbx1", "ThrobX 1", 8192, true, false, 135), new("throbx2", "ThrobX 2", 4096, true, false, 136), new("throbx4", "ThrobX 4", 2048, true, true, 137),
        };
        public static ThrobParams? Find(string id) { foreach (var p in All) if (p.Id == id) return p; return null; }

        public static readonly int[][] Pairs =
        {
            new[]{5,5}, new[]{4,5}, new[]{1,2}, new[]{1,3}, new[]{1,4}, new[]{4,6}, new[]{1,5}, new[]{1,6}, new[]{1,7}, new[]{3,7}, new[]{1,8}, new[]{2,3}, new[]{2,4}, new[]{2,8}, new[]{2,5},
            new[]{5,6}, new[]{2,6}, new[]{2,9}, new[]{3,4}, new[]{3,5}, new[]{1,9}, new[]{3,6}, new[]{8,9}, new[]{3,8}, new[]{3,3}, new[]{2,2}, new[]{1,1}, new[]{3,9}, new[]{4,7}, new[]{4,8},
            new[]{4,9}, new[]{5,7}, new[]{5,8}, new[]{5,9}, new[]{6,7}, new[]{6,8}, new[]{6,9}, new[]{7,8}, new[]{7,9}, new[]{8,8}, new[]{7,7}, new[]{6,6}, new[]{4,4}, new[]{9,9}, new[]{2,7},
        };
        public const string Chars = "\0ABCD\0FGHIJKLMNOPQRSTUVWXYZ1234567890,.'/)(E ";
        public static readonly int[][] XPairs =
        {
            new[]{6,11}, new[]{1,6}, new[]{2,6}, new[]{2,5}, new[]{2,7}, new[]{2,8}, new[]{5,6}, new[]{2,9}, new[]{2,10}, new[]{4,8}, new[]{4,6}, new[]{2,11}, new[]{3,4}, new[]{3,5}, new[]{3,6},
            new[]{6,9}, new[]{6,10}, new[]{3,7}, new[]{3,8}, new[]{3,9}, new[]{6,8}, new[]{6,7}, new[]{3,10}, new[]{3,11}, new[]{4,5}, new[]{4,7}, new[]{4,9}, new[]{4,10}, new[]{1,2}, new[]{1,3},
            new[]{1,4}, new[]{1,5}, new[]{1,7}, new[]{1,8}, new[]{1,9}, new[]{1,10}, new[]{2,3}, new[]{2,4}, new[]{4,11}, new[]{5,7}, new[]{5,8}, new[]{5,9}, new[]{5,10}, new[]{5,11}, new[]{7,8},
            new[]{7,9}, new[]{7,10}, new[]{7,11}, new[]{8,9}, new[]{8,10}, new[]{8,11}, new[]{9,10}, new[]{9,11}, new[]{10,11}, new[]{1,11},
        };
        public const string XChars = "\0 ABCDEFGHIJKLMNOPQRSTUVWXYZ1234567890,.'/)(#\"+-;:?!@=\n";

        /// <summary>The symbol's amplitude envelope: Throb 1 and 2 ramp over the first and last fifth, Throb 4 is a full raised cosine.</summary>
        public static double[] Pulse(int len, bool full)
        {
            var p = new double[len];
            for (var i = 0; i < len; i++)
            {
                if (full) p[i] = 0.5 * (1 - Math.Cos(2 * Math.PI * i / len));
                else if (i < len / 5) p[i] = 0.5 * (1 - Math.Cos(Math.PI * i / (len / 5.0)));
                else if (i < len * 4 / 5) p[i] = 1.0;
                else p[i] = 0.5 * (1 + Math.Cos(Math.PI * (i - len * 4 / 5) / (len / 5.0)));
            }
            return p;
        }
    }

    internal static class ThrobTx
    {
        /// <summary>Audio at 8 kHz (float, +-1) of <paramref name="text"/> centred on <paramref name="centerHz"/>, as fldigi sends it (idle throbs first and last).</summary>
        public static float[] Generate(ThrobParams p, string text, double centerHz, int idleSymbols = 12)
        {
            var o = new List<float>(); var pulse = ThrobParams.Pulse(p.SymLen, p.FullPulse); var f = p.Freqs;
            int idle = 0, space = p.X ? 1 : 44;
            void Flip() { if (p.X) { idle ^= 1; space ^= 1; } }
            void Send(int sym)
            {
                var pr = p.X ? ThrobParams.XPairs[sym] : ThrobParams.Pairs[sym];
                var w1 = 2 * Math.PI * (centerHz + f[pr[0] - 1]) / ThrobParams.SampleRate; var w2 = 2 * Math.PI * (centerHz + f[pr[1] - 1]) / ThrobParams.SampleRate;
                for (var i = 0; i < p.SymLen; i++) o.Add((float)(pulse[i] * (Math.Sin(w1 * i) + Math.Sin(w2 * i)) / 2.0));
            }
            for (var i = 0; i < idleSymbols; i++) { Send(idle); Flip(); }
            foreach (var chr in text)
            {
                var c = char.ToUpperInvariant(chr);
                if (!p.X)
                {
                    // the characters ? @ = and the new line are sent as a shift symbol followed by another symbol's tone pair
                    if (c == '?') { Send(5); Send(20); continue; }
                    if (c == '@') { Send(5); Send(13); continue; }
                    if (c == '=') { Send(5); Send(9); continue; }
                    if (c == '\n') { Send(5); Send(0); continue; }
                    if (c == ' ') { Send(44); continue; }
                    var sym = ThrobParams.Chars.IndexOf(c); if (sym <= 0) { Send(44); continue; }
                    Send(sym);
                }
                else
                {
                    if (c == ' ') { Send(space); Flip(); continue; }
                    var sym = ThrobParams.XChars.IndexOf(c); if (sym <= 1) { Send(space); Flip(); continue; }
                    Send(sym);
                }
            }
            for (var i = 0; i < 4; i++) { Send(idle); Flip(); }
            return o.ToArray();
        }
    }

    /// <summary>Throb / ThrobX receiver (fldigi's throb.cxx ported): analytic signal, shift to the centre, smooth and decimate by 32, symbol timing from a matched filter on the amplitude, then the two strongest tones of a bank of matched filters.</summary>
    public sealed class ThrobDecoder : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate;
        private readonly ThrobParams _p; private readonly int _rxsymlen; private readonly Complex[][] _rxtone; private readonly Complex[] _symbol;
        private readonly double[] _syncbuf, _fp, _fpHist; private int _fpPos;
        private readonly AudioSpectrum _spectrum = new(8192, Fs, 0.7);
        private bool _locked; private double _f0, _cand; private int _candRun, _misses; private string _lastInfo = "";
        private readonly double[] _fi = new double[37], _fq = new double[37], _bi = new double[37], _bq = new double[37]; private int _bpos; private double _phase;
        private int _deccnt; private double _b1r, _b1i; private bool _haveOld; private double _oldR, _oldI;
        private double _rxcntr; private int _symptr; private int _waitsync = 1; private bool _shift; private char _lastChar; private int _idle, _space;
        public event Action<string>? Text;
        public event Action<string>? Info;

        internal ThrobDecoder(ThrobParams p)
        {
            _p = p; _rxsymlen = p.SymLen / ThrobParams.DownSample; _space = p.X ? 1 : 44; _idle = 0;
            var pulse = ThrobParams.Pulse(p.SymLen, p.FullPulse); _rxtone = new Complex[p.NumTones][];
            for (var i = 0; i < p.NumTones; i++)
            {
                _rxtone[i] = new Complex[_rxsymlen];
                for (var k = 0; k < p.SymLen; k += ThrobParams.DownSample) { var x = -2.0 * Math.PI * p.Freqs[i] * k / ThrobParams.SampleRate; _rxtone[i][k / ThrobParams.DownSample] = new(pulse[k] * Math.Cos(x), pulse[k] * Math.Sin(x)); }
            }
            _symbol = new Complex[_rxsymlen]; _syncbuf = new double[_rxsymlen]; _fpHist = new double[_rxsymlen];
            _fp = ThrobParams.Pulse(_rxsymlen, p.FullPulse);
            Hilbert(false, _fi); Hilbert(true, _fq);
            _spectrum.BlockDone += OnSpectrum; Info?.Invoke(Loc.T("In ascolto del segnale…", "Listening for the signal…"));
        }

        private static void Hilbert(bool h, double[] fir)
        {
            static double Sinc(double x) => Math.Abs(x) < 1e-10 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);
            static double Cosc(double x) => Math.Abs(x) < 1e-10 ? 0.0 : (1.0 - Math.Cos(Math.PI * x)) / (Math.PI * x);
            const int len = 37; const double f1 = 0.05, f2 = 0.45;
            for (var i = 0; i < len; i++)
            {
                var t = i - (len - 1.0) / 2.0; var w = 0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (len - 1.0));
                fir[i] = !h ? (2 * f2 * Sinc(2 * f2 * t) - 2 * f1 * Sinc(2 * f1 * t)) * w : -((2 * f2 * Cosc(2 * f2 * t) - 2 * f1 * Cosc(2 * f1 * t)) * w);
            }
        }

        private void OnSpectrum()
        {
            var pw = _spectrum.Power; var n = pw.Length; var width = _p.Bandwidth + 2 * Math.Abs(_p.Freqs[1] - _p.Freqs[0]);
            var lo = _spectrum.BinOf(300); var hi = _spectrum.BinOf(3300); var median = ModeDsp.Median(pw, lo, hi) + 1e-9;
            var cum = new double[n + 1]; for (var i = 0; i < n; i++) cum[i + 1] = cum[i] + pw[i];
            double Mean(double f1, double f2) { var a = Math.Clamp(_spectrum.BinOf(f1), 0, n - 1); var b = Math.Clamp(_spectrum.BinOf(f2), a + 1, n); return (cum[b] - cum[a]) / (b - a); }
            double best = 0, bestF = 0;
            for (var f = 320.0; f + width < 3280; f += 2)
            {
                var inside = Mean(f, f + width); var outside = 0.5 * (Mean(f - width, f - 3) + Mean(f + width + 3, f + 2 * width)); var m = inside - 1.5 * outside;
                if (m > best) { best = m; bestF = f; }
            }
            if (best / median < 6) { if (++_misses >= 6 && _locked) { _locked = false; SetInfo(Loc.T("Nessun segnale ", "No signal ") + _p.Name); } return; }
            _misses = 0;
            // the best window only says where the tones are roughly: the centre is the centre of gravity of the power around it (a lone idle tone sits exactly on the centre)
            var centre = bestF + width / 2;
            for (var pass = 0; pass < 2; pass++)
            {
                double sw = 0, sf = 0; var a = Math.Max(0, _spectrum.BinOf(centre - width / 2)); var b = Math.Min(n - 1, _spectrum.BinOf(centre + width / 2));
                for (var k = a; k <= b; k++) { var w = Math.Max(0, pw[k] - median * 2); sw += w; sf += w * k * _spectrum.BinHz; }
                if (sw > 0) centre = sf / sw;
            }
            var reference = _locked ? _f0 : _cand;
            if (Math.Abs(centre - reference) <= 6) { _candRun++; _cand = _cand == 0 ? centre : 0.5 * (_cand + centre); } else { _cand = centre; _candRun = 1; }
            if (_candRun >= (_locked ? 8 : 3) && (!_locked || Math.Abs(_cand - _f0) > 5)) { _f0 = Math.Round(_cand); _locked = true; _candRun = 0; SetInfo(string.Format(CultureInfo.InvariantCulture, "{0} · {1:0} Hz", _p.Name, _f0)); }
        }

        private void SetInfo(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            _spectrum.Feed(pcm);
            if (!_locked) return;
            foreach (var s in pcm) Sample(s);
        }

        private void Sample(double x)
        {
            _bi[_bpos] = x; _bq[_bpos] = x; _bpos = (_bpos + 1) % 37; double zr = 0, zi = 0;
            for (var k = 0; k < 37; k++) { var idx = (_bpos + k) % 37; zr += _bi[idx] * _fi[k]; zi += _bq[idx] * _fq[k]; }
            var c = Math.Cos(_phase); var sn = Math.Sin(_phase); var r = c * zr - sn * zi; var i = c * zi + sn * zr;
            _phase -= 2 * Math.PI * _f0 / ThrobParams.SampleRate; if (_phase < 0) _phase += 2 * Math.PI;
            _b1r += r; _b1i += i;                                      // boxcar over 32 samples, then a two-point average: a cheap low-pass before the decimation
            if (++_deccnt < ThrobParams.DownSample) return;
            _deccnt = 0; double ar = _b1r / ThrobParams.DownSample, ai = _b1i / ThrobParams.DownSample; _b1r = _b1i = 0;
            if (!_haveOld) { _haveOld = true; _oldR = ar; _oldI = ai; return; }
            var mr = 0.5 * (_oldR + ar); var mi = 0.5 * (_oldI + ai); _oldR = ar; _oldI = ai;
            Decimated(mr, mi);
        }

        private void Decimated(double re, double im)
        {
            _rxcntr -= 1.0;
            var z = new Complex(re, im);
            _fpHist[_fpPos] = z.Magnitude; _fpPos = (_fpPos + 1) % _rxsymlen; double f = 0;
            for (var k = 0; k < _rxsymlen; k++) f += _fp[k] * _fpHist[(_fpPos + k) % _rxsymlen];
            _syncbuf[_symptr] = f;
            if (_waitsync != 0 && _rxcntr <= _rxsymlen / 2.0)
            {
                double maxval = 0; var maxpos = 0;
                for (var i = 0; i < _rxsymlen; i++) { var v = _syncbuf[(i + _symptr + 1) % _rxsymlen]; if (v > maxval) { maxval = v; maxpos = i; } }
                _rxcntr += (maxpos - _rxsymlen / 2) / (_p.NumTones - 1.0); _waitsync = 0;
            }
            _symbol[_symptr] = z;
            if (_rxcntr <= 0)
            {
                var word = new double[_p.NumTones];
                for (var t = 0; t < _p.NumTones; t++) { Complex sum = 0; for (var k = 0; k < _rxsymlen; k++) sum += _rxtone[t][k] * _symbol[(_symptr + 1 + k) % _rxsymlen]; word[t] = sum.Magnitude; }
                FindTones(word, out var t1, out var t2);
                DecodeChar(t1, t2);
                _rxcntr = _rxsymlen; _waitsync = 1;
            }
            _symptr = (_symptr + 1) % _rxsymlen;
        }

        private void FindTones(double[] w, out int tone1, out int tone2)
        {
            double max1 = 0; tone1 = 0;
            for (var i = 0; i < w.Length; i++) if (w[i] > max1) { max1 = w[i]; tone1 = i; }
            double max2 = 0; tone2 = 0;
            for (var i = 0; i < w.Length; i++) { if (i == tone1) continue; if (w[i] > max2) { max2 = w[i]; tone2 = i; } }
            if (!_p.X && max1 > max2 * 2) tone2 = tone1;
            if (tone1 > tone2) (tone1, tone2) = (tone2, tone1);
        }

        private void Show(char c) { if (c >= 32 && c < 127 || c == '\n') Text?.Invoke(c.ToString()); }

        private void DecodeChar(int tone1, int tone2)
        {
            if (!_p.X)
            {
                if (_shift)
                {
                    if (tone1 == 0 && tone2 == 8) Show('?');
                    if (tone1 == 1 && tone2 == 7) Show('@');
                    if (tone1 == 2 && tone2 == 6) Show('=');
                    if (tone1 == 4 && tone2 == 4) Show('\n');
                    _shift = false; return;
                }
                if (tone1 == 3 && tone2 == 5) { _shift = true; return; }
                for (var i = 0; i < _p.NumChars; i++)
                    if (ThrobParams.Pairs[i][0] == tone1 + 1 && ThrobParams.Pairs[i][1] == tone2 + 1) { var ch = ThrobParams.Chars[i]; if (ch != 0) Show(ch); break; }
            }
            else
            {
                for (var i = 0; i < _p.NumChars; i++)
                    if (ThrobParams.XPairs[i][0] == tone1 + 1 && ThrobParams.XPairs[i][1] == tone2 + 1)
                    {
                        if (i == _space || i == _idle)
                        {
                            if (_lastChar != 0 && _lastChar != ' ') { Show(' '); _lastChar = ' '; } else _lastChar = (char)0;
                            _idle ^= 1; _space ^= 1;
                        }
                        else { Show(ThrobParams.XChars[i]); _lastChar = ThrobParams.XChars[i]; }
                    }
            }
        }

        public void Dispose() { }
    }
}
