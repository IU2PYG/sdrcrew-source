using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// The receiving chain of MFSK (4 to 128), a port of the fldigi modem (GPL-3, W1HKJ): analytic signal, shift to the base tones, band-pass, sliding DFT of the tone bins, hard decision for the
    /// symbol timing and the frequency tracking, soft decisions with continuous-tone interference suppression, diagonal de-interleaver, soft Viterbi, MFSK varicode. Works on one real sample at a
    /// time at the modem's own sample rate, with the centre frequency of the signal given.
    /// </summary>
    public sealed class MfskReceiver
    {
        private readonly MfskParams _p; private readonly int _symLen, _numTones, _symBits, _baseTone, _pipeLen; private readonly double _fs, _toneSpacing, _bandwidth;
        private readonly bool _reverse;
        private readonly double[] _hilI, _hilQ, _bpTaps; private readonly double[] _hbBufI, _hbBufQ, _bpBufI, _bpBufQ; private int _hbPos, _bpPos;
        private readonly Complex[] _sdftBins, _sdftRot, _sdftDelay; private readonly double _k2; private int _sdftPtr;
        private readonly Complex[][] _pipe; private int _pipeptr;
        private readonly MfskInterleaver _rxInlv; private readonly MfskViterbi _dec1 = new(), _dec2 = new();
        private readonly byte[] _symbolPair = new byte[2];
        private double _phaseacc, _frequency, _met1, _met2, _metric, _afcmetric, _freqerr;
        private int _synccounter, _currsymbol, _prev1symbol, _prev2symbol, _symcounter;
        private Complex _currvector, _prev1vector;
        private bool _staticburst; private uint _datashreg = 1;
        private readonly int[] _cwiCount; private const int CwiMax = 6;
        private readonly double[] _syncAvg = new double[8]; private int _syncN, _syncPos; private bool _syncEmpty = true; private double _syncOut;

        public double Frequency => _frequency;
        /// <summary>Quality of the decoding, 0..100 (the figure fldigi shows as signal quality).</summary>
        public double Quality { get; private set; }
        public double SquelchLevel { get; set; } = 10;
        public event Action<int>? Char;

        public MfskReceiver(MfskParams p, double frequencyHz, bool reverse = false)
        {
            _p = p; _symLen = p.SymLen; _numTones = p.NumTones; _symBits = p.SymBits; _baseTone = p.BaseTone; _fs = p.SampleRate; _toneSpacing = p.ToneSpacing; _bandwidth = p.Bandwidth;
            _reverse = reverse; _frequency = frequencyHz; _pipeLen = 2 * _symLen;
            _hilI = BpFir(37, false, 0.05, 0.45); _hilQ = BpFir(37, true, 0.05, 0.45); _hbBufI = new double[37]; _hbBufQ = new double[37];
            var cf = _toneSpacing * _baseTone + _bandwidth / 2.0;
            _bpTaps = BpFir(127, false, (cf - _bandwidth / 2 - 2 * _toneSpacing) / _fs, (cf + _bandwidth / 2 + 2 * _toneSpacing) / _fs); _bpBufI = new double[127]; _bpBufQ = new double[127];
            const double K1 = 0.99999999999;
            _sdftBins = new Complex[_symLen]; _sdftRot = new Complex[_symLen]; _sdftDelay = new Complex[_symLen]; _k2 = 1.0;
            var phi = 0.0; var tau = 2.0 * Math.PI / _symLen;
            for (var i = 0; i < _symLen; i++) { _sdftRot[i] = new Complex(K1 * Math.Cos(phi), K1 * Math.Sin(phi)); phi += tau; _k2 *= K1; }
            _pipe = new Complex[_pipeLen][]; for (var i = 0; i < _pipeLen; i++) _pipe[i] = new Complex[_numTones];
            _rxInlv = new MfskInterleaver(_symBits, p.Depth, true); _cwiCount = new int[_numTones + 1];
        }

        private static double Sinc(double x) => Math.Abs(x) < 1e-12 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);
        private static double Cosc(double x) => Math.Abs(x) < 1e-12 ? 0.0 : (1.0 - Math.Cos(Math.PI * x)) / (Math.PI * x);

        private static double[] BpFir(int len, bool hilbert, double f1, double f2)
        {
            var fir = new double[len];
            for (var i = 0; i < len; i++)
            {
                var t = i - (len - 1.0) / 2.0; var h = i * (1.0 / (len - 1.0)); var hamming = 0.54 - 0.46 * Math.Cos(2 * Math.PI * h);
                var x = hilbert ? (2 * f2 * Cosc(2 * f2 * t) - 2 * f1 * Cosc(2 * f1 * t)) * hamming : (2 * f2 * Sinc(2 * f2 * t) - 2 * f1 * Sinc(2 * f1 * t)) * hamming;
                fir[i] = hilbert ? -x : x;
            }
            return fir;
        }

        private static double DecayAvg(double average, double input, double weight) => weight <= 1 ? input : input * (1.0 / weight) + average * (1.0 - 1.0 / weight);

        /// <summary>Feeds one real sample.</summary>
        public void Process(double x)
        {
            // analytic signal: the in-phase part is the band-limited input, the quadrature part its Hilbert transform (both delayed)
            _hbBufI[_hbPos] = x; _hbBufQ[_hbPos] = x;
            double zi = 0, zq = 0;
            for (var i = 0; i < 37; i++) { var idx = (_hbPos + 1 + i) % 37; zi += _hbBufI[idx] * _hilI[i]; zq += _hbBufQ[idx] * _hilQ[i]; }
            _hbPos = (_hbPos + 1) % 37;
            // shift the tones to the bins of the sliding transform
            var f = _frequency - (_toneSpacing * _baseTone + _bandwidth / 2);
            var z = new Complex(zi, zq) * new Complex(Math.Cos(_phaseacc), Math.Sin(_phaseacc));
            _phaseacc -= 2 * Math.PI * f / _fs; if (_phaseacc < 0) _phaseacc += 2 * Math.PI;
            // band-pass around the shifted band
            _bpBufI[_bpPos] = z.Real; _bpBufQ[_bpPos] = z.Imaginary;
            double bi = 0, bq = 0;
            for (var i = 0; i < 127; i++) { var idx = (_bpPos + 1 + i) % 127; bi += _bpBufI[idx] * _bpTaps[i]; bq += _bpBufQ[idx] * _bpTaps[i]; }
            _bpPos = (_bpPos + 1) % 127;
            var zz = new Complex(bi, bq);
            // sliding DFT of the numtones bins from basetone
            var de = _sdftDelay[_sdftPtr]; var zin = zz - _k2 * de; _sdftDelay[_sdftPtr] = zz; _sdftPtr = (_sdftPtr + 1) % _symLen;
            var bins = _pipe[_pipeptr];
            for (var k = 0; k < _numTones; k++) { var b = _baseTone + k; _sdftBins[b] = _sdftBins[b] * _sdftRot[b] + zin * _sdftRot[b]; bins[k] = _sdftBins[b]; }

            if (--_synccounter <= 0)
            {
                _synccounter = _symLen;
                _currsymbol = HardDecode(bins); _currvector = bins[_currsymbol];
                SoftDecode(bins);
                Synchronize();
                Afc();
                _prev2symbol = _prev1symbol; _prev1symbol = _currsymbol; _prev1vector = _currvector;
            }
            _pipeptr = (_pipeptr + 1) % _pipeLen;
        }

        private int HardDecode(Complex[] bins)
        {
            double max = 0, avg = 0; var symbol = 0; var burst = 0;
            for (var i = 0; i < _numTones; i++) avg += bins[i].Magnitude; avg /= _numTones; if (avg < 1e-20) avg = 1e-20;
            for (var i = 0; i < _numTones; i++)
            {
                var x = bins[i].Magnitude; if (x > max) { max = x; symbol = i; }
                if (x > 2.0 * avg) burst++;
            }
            _staticburst = burst == _numTones;
            _afcmetric = !_staticburst ? 0.95 * _afcmetric + 0.05 * (2 * max / avg) : 0.0;
            return symbol;
        }

        private void SoftDecode(Complex[] bins)
        {
            var b = new double[_symBits]; var symbols = new byte[_symBits]; double sum = 0;
            for (var i = 0; i < _numTones; i++) if (_cwiCount[i] < CwiMax) sum += bins[i].Magnitude;
            var avg = sum / _numTones; if (sum < 1e-10) sum = 1e-10;
            var cwiSymbol = _reverse ? (_numTones - 1) - _currsymbol : _currsymbol;
            for (var i = 1; i < _numTones; i++)
            {
                var k = _reverse ? (_numTones - 1) - i : i;
                if (k == cwiSymbol) _cwiCount[k]++; else _cwiCount[k]--;
                if (_cwiCount[k] < 0) _cwiCount[k] = 0; if (_cwiCount[k] > CwiMax) _cwiCount[k] = CwiMax + 1;
            }
            for (var i = 0; i < _numTones; i++)
            {
                var j = i ^ (i >> 1);                                  // Gray code of the tone number
                var k = _reverse ? (_numTones - 1) - i : i;
                double binmag;
                if (_cwiCount[k] > CwiMax) binmag = avg;
                else if (cwiSymbol == k) binmag = 2.0 * bins[k].Magnitude;
                else binmag = bins[k].Magnitude;
                for (var kk = 0; kk < _symBits; kk++) b[kk] += (j & (1 << (_symBits - kk - 1))) != 0 ? binmag : -binmag;
            }
            for (var i = 0; i < _symBits; i++) symbols[i] = _staticburst ? (byte)128 : (byte)Math.Clamp(128.0 + b[i] / sum * 256.0, 0, 255);
            _rxInlv.Symbols(symbols);
            for (var i = 0; i < _symBits; i++) DecodeSymbol(symbols[i]);
        }

        private void DecodeSymbol(byte symbol)
        {
            _symbolPair[0] = _symbolPair[1]; _symbolPair[1] = symbol;
            _symcounter = _symcounter != 0 ? 0 : 1;
            int c, met;
            if (_symBits == 5 || _symBits == 3)
            {
                if (_symcounter != 0) { c = _dec1.Decode(_symbolPair[0], _symbolPair[1], out met); _met1 = DecayAvg(_met1, met, 50); if (_met1 < _met2) return; _metric = _met1; }
                else { c = _dec2.Decode(_symbolPair[0], _symbolPair[1], out met); _met2 = DecayAvg(_met2, met, 50); if (_met2 < _met1) return; _metric = _met2; }
            }
            else
            {
                if (_symcounter != 0) return;
                c = _dec2.Decode(_symbolPair[0], _symbolPair[1], out met); _met2 = DecayAvg(_met2, met, 50); _metric = _met2;
            }
            var q = (_metric - 60.0) * 0.5; Quality = Math.Clamp(q, 0.0, 100.0);
            if (Quality < SquelchLevel) return;
            RecvBit(c);
        }

        private void RecvBit(int bit)
        {
            _datashreg = (_datashreg << 1) | (uint)(bit != 0 ? 1 : 0);
            if ((_datashreg & 7) == 1)
            {
                var code = _datashreg >> 1; var c = VariDecode(code);
                _datashreg = 1;
                if (c > 0) Char?.Invoke(c);
            }
        }

        private static readonly Dictionary<uint, int> VariTable = BuildVari();
        private static Dictionary<uint, int> BuildVari()
        {
            var d = new Dictionary<uint, int>();
            for (var c = 0; c < 256; c++) d[Convert.ToUInt32(MfskVaricodeTable.Codes[c], 2)] = c;
            return d;
        }
        private static int VariDecode(uint code) => VariTable.TryGetValue(code, out var c) ? c : -1;

        private void Synchronize()
        {
            if (_currsymbol == _prev1symbol) return;
            if (_prev1symbol == _prev2symbol) return;
            var j = _pipeptr; double max = 0, syn = -1;
            for (var i = 0; i < _pipeLen; i++)
            {
                var val = _pipe[j][_prev1symbol].Magnitude;
                if (val > max) { max = val; syn = i; }
                j = (j + 1) % _pipeLen;
            }
            // moving average over the last 8 estimates
            double avg;
            if (_syncEmpty) { _syncEmpty = false; _syncOut = 0; for (var i = 0; i < 8; i++) { _syncAvg[i] = syn; _syncOut += syn; } _syncPos = 0; avg = syn; }
            else { _syncOut = _syncOut - _syncAvg[_syncPos] + syn; _syncAvg[_syncPos] = syn; if (++_syncPos >= 8) _syncPos = 0; avg = _syncOut / 8; }
            _synccounter += (int)Math.Floor((avg - _symLen) / _numTones + 0.5);
        }

        private void Afc()
        {
            var ts = _toneSpacing / 4;
            if (_staticburst) return;
            if (Quality < SquelchLevel) return;
            if (_afcmetric < 3.0) return;
            if (_currsymbol != _prev1symbol) return;
            var prevvector = _pipeptr == 0 ? _pipe[_pipeLen - 1][_currsymbol] : _pipe[_pipeptr - 1][_currsymbol];
            var z = Complex.Conjugate(prevvector) * _currvector;
            var f = z.Phase * _fs / (2 * Math.PI);
            var f1 = _toneSpacing * (_baseTone + _currsymbol);
            if (Math.Abs(f1 - f) < ts) { _freqerr = DecayAvg(_freqerr, f1 - f, 32); _frequency -= _freqerr; }
        }
    }

    /// <summary>Streaming MFSK decoder for the SDR tab (8 kHz audio): finds the carrier from the spectrum, then runs the receiver and shows the text as it arrives.</summary>
    public sealed class MfskDecoder : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate;
        private readonly MfskParams _p;
        private readonly List<short> _hist = new();            // the last seconds of 8 kHz audio (while looking for the carrier)
        private const int FftN = 4096; private readonly double[] _power = new double[FftN / 2]; private readonly double[] _win = ModeDsp.Hann(FftN); private int _powerCount; private long _lastFft;
        private MfskReceiver? _rx;
        private long _total, _lastCharAt, _lastSearch;
        private double _resPos; private readonly short[] _res = new short[4];   // cubic resampler state for the 11025 Hz modes
        private int _chars; private bool _lastCr; private string _lastInfo = "";

        public event Action<string>? Text;
        public event Action<string>? Info;

        public MfskDecoder(MfskParams p)
        {
            _p = p;
            Info?.Invoke(Loc.T($"{p.Name} · in ascolto del segnale…", $"{p.Name} · listening for the signal…"));
        }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            foreach (var s in pcm)
            {
                _total++;
                if (_rx == null)
                {
                    _hist.Add(s); if (_hist.Count > Fs * 12) _hist.RemoveRange(0, _hist.Count - Fs * 12);
                    if (_hist.Count >= FftN && _total - _lastFft >= FftN / 2)
                    {
                        // slow average of the spectrum: a weak signal needs many seconds to stand out of the noise
                        _lastFft = _total;
                        var re = new double[FftN]; var im = new double[FftN]; var start = _hist.Count - FftN;
                        for (var i = 0; i < FftN; i++) re[i] = _hist[start + i] * _win[i];
                        ModeDsp.Fft(re, im);
                        for (var k = 0; k < FftN / 2; k++) _power[k] = _power[k] * 0.97 + (re[k] * re[k] + im[k] * im[k]);
                        _powerCount++;
                    }
                    if (_total - _lastSearch >= Fs * 2 && _powerCount >= 12)
                    {
                        _lastSearch = _total;
                        var carrier = FldigiDecoder.FindCarrierInPower(_power, FftN, _p.Bandwidth + _p.ToneSpacing, 2.2);
                        if (carrier > 0)
                        {
                            var arr = _hist.ToArray();
                            _rx = new MfskReceiver(_p, carrier);
                            _rx.Char += OnChar; _lastCharAt = _total; _chars = 0;
                            SetInfo(string.Format(CultureInfo.InvariantCulture, "{0} · {1:0} Hz", _p.Name, carrier));
                            foreach (var h in arr) Push(h);     // the audio kept while searching is decoded too
                            _hist.Clear(); Array.Clear(_power); _powerCount = 0;
                        }
                    }
                }
                else
                {
                    Push(s);
                    // no text for a long time: the signal is gone or the carrier moved: look again
                    if (_total - _lastCharAt > Fs * 40) { _rx = null; _hist.Clear(); Array.Clear(_power); _powerCount = 0; _lastSearch = _total; SetInfo(Loc.T($"{_p.Name} · in ascolto del segnale…", $"{_p.Name} · listening for the signal…")); }
                }
            }
        }

        private void SetInfo(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }

        private void OnChar(int c)
        {
            _lastCharAt = _total; _chars++;
            if (c == '\r') { _lastCr = true; Text?.Invoke("\n"); return; }
            if (c == '\n') { if (!_lastCr) Text?.Invoke("\n"); _lastCr = false; return; }
            _lastCr = false;
            if (c >= 32 && c < 127) Text?.Invoke(((char)c).ToString());
            if (_chars % 20 == 0 && _rx != null) SetInfo(string.Format(CultureInfo.InvariantCulture, "{0} · {1:0} Hz · {2:0} %", _p.Name, _rx.Frequency, _rx.Quality));
        }

        // 8000 Hz in, the modem's own rate out (the fldigi receiver works at 11025 Hz for MFSK11 and MFSK22)
        private void Push(short s)
        {
            if (_p.SampleRate == Fs) { _rx!.Process(s); return; }
            _res[0] = _res[1]; _res[1] = _res[2]; _res[2] = _res[3]; _res[3] = s;     // _res[1] precedes _res[2]
            var step = (double)Fs / _p.SampleRate;
            while (_resPos < 1.0)
            {
                var t = _resPos; double p0 = _res[0], p1 = _res[1], p2 = _res[2], p3 = _res[3];
                // the interval p1..p2 is output for 0 <= t < 1 (cubic, Catmull-Rom)
                var v = p1 + 0.5 * t * (p2 - p0 + t * (2 * p0 - 5 * p1 + 4 * p2 - p3 + t * (3 * (p1 - p2) + p3 - p0)));
                _rx!.Process(v); _resPos += step;
            }
            _resPos -= 1.0;
        }

        public void Dispose() { }
    }
}
