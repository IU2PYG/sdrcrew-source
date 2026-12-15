using System;
using System.Collections.Generic;
using System.Globalization;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// IFKP (Incremental Frequency Keying Plus, Murray Greenman ZL1BPU / fldigi, GPL-3): 33 tones 11.7 Hz apart, a tone step encodes a 5-bit nibble, a character is one or two nibbles (varicode of fldigi's ifkp_varicode).
    /// The receiver is fldigi's: 16 kHz, a 4096-point Blackman FFT every 256 samples, the strongest bin must hold for five blocks before it counts as a symbol.
    /// </summary>
    public sealed class IfkpDecoder : IStreamDecoder
    {
        internal const int Sr = 16000, SymLen = 4096, Shift = SymLen / 16, Spacing = 3, NumBins = 151;
        internal const double Bandwidth = 33.0 * Spacing * Sr / SymLen;
        private const int Fs = ModeCatalog.InputRate;
        private static readonly int[] Nibbles = BuildNibbles();
        private readonly AudioSpectrum _spectrum = new(8192, Fs, 0.7); private readonly Codec.PcmResampler _up = new(Fs, Sr);
        private bool _locked; private double _freq, _cand; private int _candRun, _misses; private string _lastInfo = "";
        private readonly double[] _fir = new double[129], _hist = new double[129]; private int _hpos;
        private readonly double[] _stream = new double[SymLen + Shift]; private int _bkptr; private readonly double[] _blackman = new double[SymLen];
        private readonly double[] _re = new double[SymLen], _im = new double[SymLen];
        private readonly double[][] _binHist = new double[NumBins][]; private readonly double[] _binSum = new double[NumBins]; private int _binPos; private const int MovAvg = 4;
        private int _chars;   // characters decoded since the lock: once the text flows the frequency stays where it is
        private int _peakCounter, _prevPeak, _lastPeak, _prevSymbol, _prevNibble;
        public event Action<string>? Text;
        public event Action<string>? Info;

        public IfkpDecoder()
        {
            for (var i = 0; i < SymLen; i++) { var x = 1.0 * i / SymLen; _blackman[i] = 0.42 - 0.5 * Math.Cos(2 * Math.PI * x) + 0.08 * Math.Cos(4 * Math.PI * x); }
            for (var i = 0; i < NumBins; i++) _binHist[i] = new double[MovAvg];
            _spectrum.BlockDone += OnSpectrum; Info?.Invoke(Loc.T("In ascolto del segnale…", "Listening for the signal…"));
        }

        private static int[] BuildNibbles()
        {
            var n = new int[199];
            for (var i = 0; i < 199; i++) { var nib = (int)Math.Floor(0.5 + (i - 99.0) / Spacing); if (nib < 0) nib += 33; if (nib > 32) nib -= 33; nib--; n[i] = nib; }
            return n;
        }

        // the band-pass of fldigi's init_bandpass (129 taps, Hamming window)
        private void MakeFilter(double centre)
        {
            double lo = (centre - 0.75 * Bandwidth) / Sr, hi = (centre + 0.75 * Bandwidth) / Sr; const int len = 129;
            static double Sinc(double x) => Math.Abs(x) < 1e-10 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);
            for (var i = 0; i < len; i++) { var t = i - (len - 1.0) / 2.0; var w = 0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (len - 1.0)); _fir[i] = (2 * hi * Sinc(2 * hi * t) - 2 * lo * Sinc(2 * lo * t)) * w; }
        }

        private void OnSpectrum()
        {
            var pw = _spectrum.Power; var n = pw.Length; var width = Bandwidth;
            var lo = _spectrum.BinOf(300); var hi = _spectrum.BinOf(3500); var median = ModeDsp.Median(pw, lo, hi) + 1e-9;
            var cum = new double[n + 1]; for (var i = 0; i < n; i++) cum[i + 1] = cum[i] + pw[i];
            double Mean(double f1, double f2) { var a = Math.Clamp(_spectrum.BinOf(f1), 0, n - 1); var b = Math.Clamp(_spectrum.BinOf(f2), a + 1, n); return (cum[b] - cum[a]) / (b - a); }
            double best = 0, bestF = 0;
            for (var f = 320.0; f + width < 3500; f += 2)
            {
                var inside = Mean(f, f + width); var outside = 0.5 * (Mean(f - width * 0.5, f - 3) + Mean(f + width + 3, f + width * 1.5)); var m = inside - 1.5 * outside;
                if (m > best) { best = m; bestF = f; }
            }
            if (best / median < 6) { if (++_misses >= 8 && _locked) { _locked = false; SetInfo(Loc.T("Nessun segnale IFKP", "No IFKP signal")); } return; }
            _misses = 0;
            var reference = _locked ? _freq - width / 2 : _cand;
            if (Math.Abs(bestF - reference) <= 10) { _candRun++; _cand = _cand == 0 ? bestF : 0.5 * (_cand + bestF); } else { _cand = bestF; _candRun = 1; }
            if (_candRun >= (_locked ? 12 : 4) && (!_locked || (_chars < 3 && Math.Abs(_cand + width / 2 - _freq) > 8)))
            {
                _freq = Math.Round(_cand + width / 2); _locked = true; _candRun = 0; MakeFilter(_freq); Array.Clear(_hist); _peakCounter = 0; _lastPeak = _prevPeak = -1; _prevNibble = 0; _chars = 0;
                SetInfo(string.Format(CultureInfo.InvariantCulture, "IFKP · {0:0}-{1:0} Hz", _freq - width / 2, _freq + width / 2));
            }
        }

        private void SetInfo(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            _spectrum.Feed(pcm);
            if (!_locked) return;
            var f = new float[pcm.Length]; for (var i = 0; i < f.Length; i++) f[i] = pcm[i];
            foreach (var x in _up.Process(f)) Sample(x);
        }

        private void Sample(double x)
        {
            _hist[_hpos] = x; _hpos = (_hpos + 1) % 129; double y = 0;
            for (var k = 0; k < 129; k++) y += _hist[(_hpos + k) % 129] * _fir[k];
            _stream[SymLen + _bkptr] = y; _bkptr++;
            if (_bkptr < Shift) return;
            _bkptr = 0;
            Array.Copy(_stream, Shift, _stream, 0, SymLen);
            for (var i = 0; i < SymLen; i++) { _re[i] = _stream[i] * _blackman[i]; _im[i] = 0; }
            ModeDsp.Fft(_re, _im);
            ProcessTones();
        }

        private void ProcessTones()
        {
            var firstBin = (int)(_freq * SymLen / Sr - NumBins / 2); var peak = NumBins / 2; double max = 0;
            var tones = new double[NumBins];
            _binPos = (_binPos + 1) % MovAvg;
            for (var i = 0; i < NumBins; i++)
            {
                var k = i + firstBin; var val = k >= 0 && k < SymLen ? _re[k] * _re[k] + _im[k] * _im[k] : 0;
                _binSum[i] += val - _binHist[i][_binPos]; _binHist[i][_binPos] = val; tones[i] = _binSum[i] / MovAvg;
                if (tones[i] > max) { max = tones[i]; peak = i; }
            }
            // signal-to-noise gate: the strongest three bins against the quietest three
            var min = double.MaxValue; for (var i = 0; i + 2 < NumBins; i++) min = Math.Min(min, tones[i] + tones[i + 1] + tones[i + 2]);
            var sig = (peak > 0 ? tones[peak - 1] : 0) + tones[peak] + (peak < NumBins - 1 ? tones[peak + 1] : 0);
            var good = min <= 0 || sig / min > 6;
            if (peak == _prevPeak) _peakCounter++; else _peakCounter = 0;
            if (_peakCounter >= 4 && peak != _lastPeak && good) { Symbol(peak); _peakCounter = 0; _lastPeak = peak; }
            _prevPeak = peak;
        }

        private void Symbol(int symbol)
        {
            var nibble = symbol - _prevSymbol;
            if (nibble < -99 || nibble > 99) { _prevSymbol = symbol; return; }
            nibble = Nibbles[nibble + 99];
            if (nibble >= 0)
            {
                var curr = nibble; var ch = -1;
                if (_prevNibble < 29 && curr < 29) ch = IfkpVaricode.Decode[_prevNibble];
                else if (_prevNibble < 29 && curr > 28 && curr < 32) ch = IfkpVaricode.Decode[_prevNibble * 32 + curr];
                if (ch > 0 && (ch >= 32 && ch < 127 || ch == 10)) { _chars++; Text?.Invoke(((char)ch).ToString()); }
                _prevNibble = curr;
            }
            _prevSymbol = symbol;
        }

        public void Dispose() { }
    }

    internal static class IfkpTx
    {
        /// <summary>Audio at 16 kHz (float, +-1) for <paramref name="text"/> as fldigi's IFKP sends it: speed 1 = 4096 samples per symbol, 2 = half, 0 = double.</summary>
        public static float[] Generate(string text, double centerHz, int speed = 1, int idleSymbols = 24)
        {
            var o = new List<float>(); var basetone = (int)Math.Ceiling((centerHz - IfkpDecoder.Bandwidth / 2.0) * IfkpDecoder.SymLen / IfkpDecoder.Sr);
            int tone = 0; double phase = 0; var len = (int)(IfkpDecoder.SymLen * (speed == 2 ? 0.5 : speed == 0 ? 2.0 : 1.0));
            void Sym(int sym)
            {
                tone = (tone + sym + 1) % 33; var f = (basetone + tone * IfkpDecoder.Spacing) * (double)IfkpDecoder.Sr / IfkpDecoder.SymLen; var inc = 2 * Math.PI * f / IfkpDecoder.Sr;
                for (var i = 0; i < len; i++) { o.Add((float)Math.Cos(phase)); phase -= inc; if (phase < 0) phase += 2 * Math.PI; }
            }
            for (var i = 0; i < idleSymbols; i++) Sym(0);
            foreach (var chr in text)
            {
                var c = (int)chr; if (c <= 0 || c > 255) { Sym(0); continue; }
                Sym(IfkpVaricode.Codes[c][0]); if (IfkpVaricode.Codes[c][1] > 28) Sym(IfkpVaricode.Codes[c][1]);
            }
            for (var i = 0; i < 12; i++) Sym(0);
            return o.ToArray();
        }
    }
}
