using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using SDRCrew.Web.Services.Ftx;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>One Olivia or Contestia variant: number of tones and bandwidth in Hz (Contestia has 6-bit characters and another scrambling code, otherwise the same modem).</summary>
    public sealed record OliviaParams(string Id, string Name, int Tones, int Bandwidth, bool Contestia, int FldigiModem)
    {
        public int BitsPerSymbol => (int)Math.Round(Math.Log2(Tones));
        public int SymbolLen => 1 << (BitsPerSymbol + 7 - (int)Math.Log2(Bandwidth / 125));
        public double Baud => 8000.0 / (SymbolLen / 2);

        public static readonly OliviaParams[] All = Build();

        private static OliviaParams[] Build()
        {
            var l = new List<OliviaParams>();
            (int a, int b, int id)[] olivia = { (4, 125, 92), (4, 250, 93), (4, 500, 94), (4, 1000, 95), (4, 2000, 96), (8, 125, 97), (8, 250, 98), (8, 500, 99), (8, 1000, 100), (8, 2000, 101),
                                                (16, 500, 102), (16, 1000, 103), (16, 2000, 104), (32, 1000, 105), (32, 2000, 106), (64, 500, 107), (64, 1000, 108), (64, 2000, 109) };
            foreach (var (a, b, id) in olivia) l.Add(new OliviaParams($"olivia{a}-{b}", $"Olivia {a}/{b}", a, b, false, id));
            (int a, int b, int id)[] contestia = { (4, 125, 3), (4, 250, 4), (4, 500, 5), (4, 1000, 6), (4, 2000, 7), (8, 125, 8), (8, 250, 9), (8, 500, 10), (8, 1000, 11), (8, 2000, 12),
                                                   (16, 250, 13), (16, 500, 14), (16, 1000, 15), (16, 2000, 16), (32, 1000, 17), (32, 2000, 18), (64, 500, 19), (64, 1000, 20), (64, 2000, 21) };
            foreach (var (a, b, id) in contestia) l.Add(new OliviaParams($"contestia{a}-{b}", $"Contestia {a}/{b}", a, b, true, id));
            return l.ToArray();
        }

        public static OliviaParams? Find(string id) { foreach (var p in All) if (p.Id == id) return p; return null; }
    }

    internal static class OliviaMath
    {
        public const ulong ScramblingOlivia = 0xE257E6D0291574ECUL, ScramblingContestia = 0xEDB88320UL;

        public static void Fht(double[] d, int len)
        {
            for (var step = 1; step < len; step *= 2)
                for (var ptr = 0; ptr < len; ptr += 2 * step)
                    for (var p = ptr; p - ptr < step; p++) { var b1 = d[p]; var b2 = d[p + step]; d[p] = b2 + b1; d[p + step] = b2 - b1; }
        }

        public static void Ifht(double[] d, int len)
        {
            for (var step = len / 2; step > 0; step /= 2)
                for (var ptr = 0; ptr < len; ptr += 2 * step)
                    for (var p = ptr; p - ptr < step; p++) { var b1 = d[p]; var b2 = d[p + step]; d[p] = b1 - b2; d[p + step] = b1 + b2; }
        }

        public static int BinaryCode(int gray) { gray ^= gray >> 4; gray ^= gray >> 2; gray ^= gray >> 1; return gray; }
        public static int GrayCode(int b) => b ^ (b >> 1);
    }

    /// <summary>The FEC encoder of Olivia/Contestia: each block of <c>BitsPerSymbol</c> characters becomes <c>SymbolsPerBlock</c> tone numbers (Walsh-Hadamard code, scrambled, spread over the bits of the symbols). Port of the library of Pawel Jalocha SP9VRC as used by fldigi (GPL-3).</summary>
    public sealed class OliviaEncoder
    {
        private readonly int _bitsPerSymbol, _bitsPerChar, _symbolsPerBlock; private readonly bool _contestia; private readonly ulong _scrambling; private readonly double[] _fht;
        public int SymbolsPerBlock => _symbolsPerBlock;
        public int BitsPerSymbol => _bitsPerSymbol;

        public OliviaEncoder(int bitsPerSymbol, bool contestia)
        {
            _bitsPerSymbol = bitsPerSymbol; _contestia = contestia;
            _bitsPerChar = contestia ? 6 : 7; _scrambling = contestia ? OliviaMath.ScramblingContestia : OliviaMath.ScramblingOlivia;
            _symbolsPerBlock = 1 << (_bitsPerChar - 1); _fht = new double[_symbolsPerBlock];
        }

        private void EncodeCharacter(int ch)
        {
            var mask = (_symbolsPerBlock << 1) - 1;
            if (_contestia)
            {
                if (ch >= 'a' && ch <= 'z') ch += 'A' - 'a';
                if (ch == ' ') ch = 59; else if (ch == '\r') ch = 60; else if (ch == '\n') ch = 0; else if (ch >= 33 && ch <= 90) ch -= 32; else if (ch == 8) ch = 61; else if (ch == 0) ch = 0; else ch = '?' - 32;
            }
            else ch &= mask;
            Array.Clear(_fht);
            if (ch < _symbolsPerBlock) _fht[ch] = 1; else _fht[ch - _symbolsPerBlock] = -1;
            OliviaMath.Ifht(_fht, _symbolsPerBlock);
        }

        private void Scramble(int codeOffset)
        {
            var wrap = _symbolsPerBlock - 1; var bit = codeOffset & wrap;
            for (var t = 0; t < _symbolsPerBlock; t++) { if ((_scrambling & (1UL << bit)) != 0) _fht[t] = -_fht[t]; bit = (bit + 1) & wrap; }
        }

        public byte[] EncodeBlock(byte[] input)
        {
            var output = new byte[_symbolsPerBlock]; var shift = _contestia ? 5 : 13;
            for (var f = 0; f < _bitsPerSymbol; f++)
            {
                EncodeCharacter(input[f]); Scramble(f * shift);
                var rotate = 0;
                for (var t = 0; t < _symbolsPerBlock; t++)
                {
                    if (_fht[t] < 0) { var bit = f + rotate; if (bit >= _bitsPerSymbol) bit -= _bitsPerSymbol; output[t] |= (byte)(1 << bit); }
                    rotate++; if (rotate >= _bitsPerSymbol) rotate -= _bitsPerSymbol;
                }
            }
            return output;
        }
    }

    /// <summary>Olivia/Contestia transmitter (for the tests of the receiver and for checking it against fldigi): text -> 8 kHz audio centred on <paramref name="centreHz"/>.</summary>
    public static class OliviaTransmitter
    {
        public static float[] Generate(OliviaParams p, string text, double centreHz, int seed = 1)
        {
            var bits = p.BitsPerSymbol; var enc = new OliviaEncoder(bits, p.Contestia); var symbolLen = p.SymbolLen; var sep = symbolLen / 2;
            var fcOffset = (int)(p.Bandwidth * (1.0 - 0.5 / p.Tones) / 2.0);
            var firstCarrier = (int)((symbolLen / 16) * ((centreHz - fcOffset) / 500.0)) + 1;
            var cos = new double[symbolLen]; for (var i = 0; i < symbolLen; i++) cos[i] = Math.Cos(2 * Math.PI * i / symbolLen);
            var tap = new double[symbolLen]; var tapPtr = 0; var wrap = symbolLen - 1; var phase = 0; var rng = new Random(seed);
            var chars = new List<byte> { 0 };                                      // the transmitter needs at least one character
            foreach (var ch in text) chars.Add((byte)(ch == '\n' ? '\r' : ch));
            while (chars.Count % bits != 0) chars.Add(0);
            var all = new List<float>();
            void Symbol(int symbol)
            {
                symbol = OliviaMath.GrayCode(symbol); var freq = firstCarrier + 2 * symbol;
                var shift = sep / 2 - symbolLen / 2; phase += freq * shift; phase &= wrap;
                var ph = phase; var tp = tapPtr;
                for (var t = 0; t < symbolLen; t++) { tap[tp] += cos[ph] * (1.0 - cos[t]); ph = (ph + freq) & wrap; tp = (tp + 1) & wrap; }
                shift = sep / 2 + symbolLen / 2; phase += freq * shift; phase &= wrap;
                var diff = symbolLen / 4; if ((rng.Next() & 1) != 0) diff = -diff; phase += diff; phase &= wrap;
                var batch = new double[sep]; double max = 0;
                for (var i = 0; i < sep; i++) { batch[i] = tap[tapPtr]; tap[tapPtr] = 0; tapPtr = (tapPtr + 1) & wrap; max = Math.Max(max, Math.Abs(batch[i])); }
                for (var i = 0; i < sep; i++) all.Add((float)(max > 0 ? batch[i] / max : 0));
            }
            for (var b = 0; b < chars.Count; b += bits)
            {
                var block = new byte[bits]; for (var i = 0; i < bits; i++) block[i] = chars[b + i];
                var syms = enc.EncodeBlock(block); foreach (var s in syms) Symbol(s);
            }
            // a last (empty) block so that the whole text has left the interleaver: two blocks of idle characters
            for (var k = 0; k < 2; k++) { var syms = enc.EncodeBlock(new byte[bits]); foreach (var s in syms) Symbol(s); }
            return all.ToArray();
        }
    }

    /// <summary>Soft decoder of one FEC block (BitsPerSymbol x SymbolsPerBlock soft bits in a ring): Walsh-Hadamard transform per character, peak = character.</summary>
    internal sealed class OliviaSoftDecoder
    {
        private readonly int _bitsPerSymbol, _symbolsPerBlock, _inputLen; private readonly bool _contestia; private readonly ulong _scrambling;
        private readonly double[] _input, _fht; private int _inputPtr;
        public readonly byte[] OutputBlock; public double Signal, NoiseEnergy;

        public OliviaSoftDecoder(int bitsPerSymbol, bool contestia)
        {
            _bitsPerSymbol = bitsPerSymbol; _contestia = contestia; _scrambling = contestia ? OliviaMath.ScramblingContestia : OliviaMath.ScramblingOlivia;
            _symbolsPerBlock = 1 << ((contestia ? 6 : 7) - 1); _inputLen = _symbolsPerBlock * bitsPerSymbol;
            _input = new double[_inputLen]; _fht = new double[_symbolsPerBlock]; OutputBlock = new byte[bitsPerSymbol];
        }

        public int SymbolsPerBlock => _symbolsPerBlock;
        public void Reset() { Array.Clear(_input); _inputPtr = 0; }

        public void Input(double[] symbol)
        {
            for (var f = 0; f < _bitsPerSymbol; f++) { _input[_inputPtr] = symbol[f]; _inputPtr++; }
            if (_inputPtr >= _inputLen) _inputPtr -= _inputLen;
        }

        private void DecodeCharacter(int freqBit)
        {
            var ptr = _inputPtr; var rotate = freqBit; var codeWrap = _symbolsPerBlock - 1; var shift = _contestia ? 5 : 13;
            var codeBit = (freqBit * shift) & codeWrap;
            for (var t = 0; t < _symbolsPerBlock; t++)
            {
                var bit = _input[ptr + rotate];
                if ((_scrambling & (1UL << codeBit)) != 0) bit = -bit;
                _fht[t] = bit; codeBit = (codeBit + 1) & codeWrap; rotate++; if (rotate >= _bitsPerSymbol) rotate -= _bitsPerSymbol;
                ptr += _bitsPerSymbol; if (ptr >= _inputLen) ptr -= _inputLen;
            }
            OliviaMath.Fht(_fht, _symbolsPerBlock);
            double peak = 0, sqr = 0; var peakPos = 0;
            for (var t = 0; t < _symbolsPerBlock; t++) { var s = _fht[t]; sqr += s * s; if (Math.Abs(s) > Math.Abs(peak)) { peak = s; peakPos = t; } }
            var ch = peakPos; if (peak < 0) ch += _symbolsPerBlock;
            sqr -= peak * peak;
            if (_contestia && ch > 0) { if (ch == 59) ch = ' '; else if (ch == 60) ch = '\r'; else if (ch == 61) ch = 8; else ch += 32; }
            OutputBlock[freqBit] = (byte)ch;
            NoiseEnergy += (float)sqr / (_symbolsPerBlock - 1); Signal += Math.Abs(peak);
        }

        public void Process()
        {
            Signal = 0; NoiseEnergy = 0;
            for (var f = 0; f < _bitsPerSymbol; f++) DecodeCharacter(f);
            Signal /= _bitsPerSymbol; NoiseEnergy /= _bitsPerSymbol;
        }

        public ulong PackedOutput() { ulong packed = 0; for (var f = _bitsPerSymbol; f > 0;) { packed <<= 8; f--; packed |= OutputBlock[f]; } return packed; }
    }

    /// <summary>
    /// Receiver of Olivia and Contestia (port of the MFSK receiver by Pawel Jalocha SP9VRC, in the form used by fldigi, GPL-3): the input is whitened and its spectral peaks limited, then an FFT demodulator
    /// takes soft tone decisions twice per symbol; one soft decoder runs for every trial frequency offset and every time phase inside the FEC block; the best offset/phase (highest integrated signal) is output
    /// once its signal to noise ratio passes the threshold. The text arrives as 8-bit characters (127 is the escape for characters above 127).
    /// </summary>
    public sealed class OliviaReceiver
    {
        private const int Slices = 2, CarrierSepar = 2;
        private readonly OliviaParams _p; private readonly int _bits, _symbolLen, _symbolSepar, _symbolSepar2, _firstCarrier, _decodeMargin, _decodeWidth, _freqOffsets, _blockPhases, _symbolsPerBlock, _syncIntegLen, _carriers;
        private readonly double _syncFilterWeight; private readonly bool _reverse;
        // input processor
        private readonly int _winLen, _wrapMask, _sliceSepar, _spectraLen; private readonly double[] _inpTap, _outTap, _winShape, _ipOutput, _ipEnergy; private int _inpTapPtr, _outTapPtr;
        private readonly Complex[] _ipFft, _ipSpec0, _ipSpec1; private readonly MixedFft _ipFftEngine;
        // demodulator
        private readonly double[] _dmTap, _dmShape; private int _dmTapPtr; private readonly Complex[] _dmFft, _dmSpec0, _dmSpec1; private readonly MixedFft _dmFftEngine; private readonly double[][] _dmEnergy = new double[Slices][];
        // decoders
        private readonly OliviaSoftDecoder[] _decoders; private readonly ulong[][][] _pipeData; private readonly int[] _pipePtr;
        private readonly double[][][] _syncNoise, _syncSignal;      // [phase][offset] = (out1, out2, output)
        private int _blockPhase, _bestBlockPhase, _bestFreqOffset; private double _bestSignal, _syncSnr;
        private readonly List<double> _inputBuffer = new(); private readonly Queue<byte> _output = new();

        public double SyncThreshold { get; set; } = 5.0;
        public double SignalToNoise => _syncSnr;
        public double FrequencyOffsetHz => (_bestFreqOffset - _freqOffsets / 2) * (8000.0 / _symbolLen);

        public OliviaReceiver(OliviaParams p, double centreHz, int syncMargin = 8, int syncIntegLen = 4, bool reverse = false)
        {
            _p = p; _bits = p.BitsPerSymbol; _symbolLen = p.SymbolLen; _symbolSepar = _symbolLen / 2; _symbolSepar2 = _symbolSepar / 2; _reverse = reverse; _syncIntegLen = Math.Max(2, syncIntegLen); _carriers = 1 << _bits;
            var fcOffset = (int)(p.Bandwidth * (1.0 - 0.5 / p.Tones) / 2.0);
            var mult = reverse ? (centreHz + fcOffset) / 500.0 : (centreHz - fcOffset) / 500.0;
            _firstCarrier = (int)((_symbolLen / 16) * mult) + 1;
            _decodeMargin = Math.Min(Math.Max(2, syncMargin), _firstCarrier); _decodeWidth = (_carriers * CarrierSepar - 1) + 2 * _decodeMargin;
            // input processor
            _winLen = 16 * _symbolLen; _wrapMask = _winLen - 1; _sliceSepar = _winLen / 2; _spectraLen = _winLen / 2;
            _inpTap = new double[_winLen]; _outTap = new double[_winLen]; _winShape = new double[_winLen]; _ipOutput = new double[_winLen]; _ipEnergy = new double[_spectraLen];
            for (var i = 0; i < _winLen; i++) _winShape[i] = 2.0 / _winLen * Math.Sqrt(1.0 - Math.Cos(2 * Math.PI * i / _winLen));
            _ipFft = new Complex[_winLen]; _ipSpec0 = new Complex[_spectraLen]; _ipSpec1 = new Complex[_spectraLen]; _ipFftEngine = new MixedFft(_winLen);
            // demodulator
            _dmTap = new double[_symbolLen]; _dmShape = new double[_symbolLen];
            for (var t = 0; t < _symbolLen; t++) _dmShape[t] = (1.0 - Math.Cos(2 * Math.PI * t / _symbolLen)) / _symbolLen;
            _dmFft = new Complex[_symbolLen]; _dmSpec0 = new Complex[_symbolLen / 2]; _dmSpec1 = new Complex[_symbolLen / 2]; _dmFftEngine = new MixedFft(_symbolLen);
            for (var s = 0; s < Slices; s++) _dmEnergy[s] = new double[_decodeWidth];
            // decoders
            var rd = new OliviaSoftDecoder(_bits, p.Contestia); _symbolsPerBlock = rd.SymbolsPerBlock;
            _freqOffsets = 2 * _decodeMargin + 1; _blockPhases = Slices * _symbolsPerBlock;
            _decoders = new OliviaSoftDecoder[Slices * _freqOffsets]; for (var i = 0; i < _decoders.Length; i++) _decoders[i] = new OliviaSoftDecoder(_bits, p.Contestia);
            _pipeData = new ulong[_blockPhases][][]; _pipePtr = new int[_blockPhases];
            for (var i = 0; i < _blockPhases; i++) { _pipeData[i] = new ulong[_syncIntegLen][]; for (var j = 0; j < _syncIntegLen; j++) _pipeData[i][j] = new ulong[_freqOffsets]; }
            _syncNoise = new double[_blockPhases][][]; _syncSignal = new double[_blockPhases][][];
            for (var i = 0; i < _blockPhases; i++) { _syncNoise[i] = new double[_freqOffsets][]; _syncSignal[i] = new double[_freqOffsets][]; for (var j = 0; j < _freqOffsets; j++) { _syncNoise[i][j] = new double[3]; _syncSignal[i][j] = new double[3]; } }
            _syncFilterWeight = 1.0 / _syncIntegLen;
        }

        public bool TryGetChar(out byte c) { if (_output.Count > 0) { c = _output.Dequeue(); return true; } c = 0; return false; }

        /// <summary>Feeds 8 kHz audio.</summary>
        public void Process(ReadOnlySpan<double> input)
        {
            foreach (var x in input) _inputBuffer.Add(x);
            ProcessInputBuffer();
        }

        public void Flush()
        {
            ProcessInputBuffer();
            while (_inputBuffer.Count < _winLen) _inputBuffer.Add(0);
            ProcessInputBuffer();
            var flushLen = _symbolSepar * _symbolsPerBlock * _syncIntegLen * 2;
            for (var i = 0; i < flushLen; i += _winLen) { for (var k = 0; k < _winLen; k++) _inputBuffer.Add(0); ProcessInputBuffer(); }
        }

        private void ProcessInputBuffer()
        {
            while (_inputBuffer.Count >= _winLen)
            {
                var blk = new double[_winLen]; _inputBuffer.CopyTo(0, blk, 0, _winLen); _inputBuffer.RemoveRange(0, _winLen);
                InputProcess(blk);
                for (var idx = 0; idx < _winLen; idx += _symbolSepar) ProcessSymbol(_ipOutput, idx);
            }
        }

        // ---------------------------------------------------------------- input processor: spectral whitening and limiting
        private void LimitSpectraPeaks(Complex[] spectra, int len, double threshold)
        {
            var filter = new double[len]; double fout = 0; var fptr = 0;
            void Run(double v) { fout -= filter[fptr]; fout += v; filter[fptr] = v; fptr++; if (fptr >= len) fptr -= len; }
            var maxFreq = 3 * (_spectraLen / 4); int freq, idx;
            for (freq = 0; freq < len; freq++) Run(_ipEnergy[freq]);
            for (idx = len / 2; freq < maxFreq; freq++, idx++)
            {
                Run(_ipEnergy[freq]); var signal = _ipEnergy[idx]; var limit = fout / len * threshold;
                if (signal > limit) { spectra[idx] *= Math.Sqrt(limit / signal); _ipEnergy[idx] = limit; }
            }
        }

        private void AverageEnergy(int len)
        {
            var filter = new double[len]; double fout = 0; var fptr = 0;
            void Run(double v) { fout -= filter[fptr]; fout += v; filter[fptr] = v; fptr++; if (fptr >= len) fptr -= len; }
            var maxFreq = 3 * (_spectraLen / 4); var scale = 1.0 / len; var len2 = len / 2; int idx, freq;
            for (freq = 0; freq < len; freq++) Run(_ipEnergy[freq]);
            for (idx = 0; idx < len2; idx++) _ipEnergy[idx] = fout * scale;
            for (; freq < maxFreq; freq++, idx++) { Run(_ipEnergy[freq]); _ipEnergy[idx] = fout * scale; }
            for (; idx < _spectraLen; idx++) _ipEnergy[idx] = fout * scale;
        }

        private void ProcessSpectra(Complex[] spectra)
        {
            for (var f = 0; f < _spectraLen; f++) _ipEnergy[f] = spectra[f].Real * spectra[f].Real + spectra[f].Imaginary * spectra[f].Imaginary;
            LimitSpectraPeaks(spectra, _winLen / 64, 4.0); LimitSpectraPeaks(spectra, _winLen / 64, 4.0); LimitSpectraPeaks(spectra, _winLen / 64, 4.0);
            AverageEnergy(_winLen / 96); AverageEnergy(_winLen / 64);
            for (var f = 0; f < _spectraLen; f++) { var corr = _ipEnergy[f]; if (corr <= 0) continue; corr = 1.0 / Math.Sqrt(corr); spectra[f] *= corr; }
        }

        private void LimitOutputPeaks(double threshold)
        {
            double rms = 0; for (var i = 0; i < _winLen; i++) rms += _ipOutput[i] * _ipOutput[i];
            rms = Math.Sqrt(rms / _winLen); var limit = rms * threshold;
            for (var i = 0; i < _winLen; i++) { var s = _ipOutput[i]; if (s > limit) _ipOutput[i] = limit; else if (s < -limit) _ipOutput[i] = -limit; }
        }

        private static void SeparTwoReals(Complex[] buff, Complex[] out0, Complex[] out1, int size)
        {
            var half = size / 2;
            out0[0] = new Complex(buff[0].Real, out0[0].Imaginary); out1[0] = new Complex(buff[0].Imaginary, out1[0].Imaginary);
            for (var i = 1; i < half; i++)
            {
                out0[i] = new Complex(buff[i].Real + buff[size - i].Real, buff[i].Imaginary - buff[size - i].Imaginary);
                out1[i] = new Complex(buff[i].Imaginary + buff[size - i].Imaginary, -buff[i].Real + buff[size - i].Real);
            }
            out0[0] = new Complex(out0[0].Real, buff[half].Real); out1[0] = new Complex(out1[0].Real, buff[half].Imaginary);
        }

        private static void JoinTwoReals(Complex[] in0, Complex[] in1, Complex[] buff, int size)
        {
            var half = size / 2;
            buff[0] = new Complex(2 * in0[0].Real, 2 * in1[0].Real);
            for (var i = 1; i < half; i++)
            {
                buff[i] = new Complex(in0[i].Real + in1[i].Imaginary, -in0[i].Imaginary + in1[i].Real);
                buff[size - i] = new Complex(in0[i].Real - in1[i].Imaginary, in0[i].Imaginary + in1[i].Real);
            }
            buff[half] = new Complex(2 * in0[0].Imaginary, 2 * in1[0].Imaginary);
        }

        private void InputProcess(double[] input)
        {
            var re = new double[_winLen]; var im = new double[_winLen];
            for (var i = 0; i < _sliceSepar; i++) { _inpTap[_inpTapPtr] = input[i]; _inpTapPtr = (_inpTapPtr + 1) & _wrapMask; }
            for (var t = 0; t < _winLen; t++) { re[t] = _inpTap[_inpTapPtr] * _winShape[t]; _inpTapPtr = (_inpTapPtr + 1) & _wrapMask; }
            for (var i = 0; i < _sliceSepar; i++) { _inpTap[_inpTapPtr] = input[_sliceSepar + i]; _inpTapPtr = (_inpTapPtr + 1) & _wrapMask; }
            for (var t = 0; t < _winLen; t++) { im[t] = _inpTap[_inpTapPtr] * _winShape[t]; _inpTapPtr = (_inpTapPtr + 1) & _wrapMask; }
            var buf = new Complex[_winLen]; for (var t = 0; t < _winLen; t++) buf[t] = new Complex(re[t], im[t]);
            _ipFftEngine.Forward(buf, _ipFft);
            SeparTwoReals(_ipFft, _ipSpec0, _ipSpec1, _winLen);
            ProcessSpectra(_ipSpec0); ProcessSpectra(_ipSpec1);
            JoinTwoReals(_ipSpec0, _ipSpec1, buf, _winLen);
            _ipFftEngine.Forward(buf, _ipFft);
            for (var t = 0; t < _winLen; t++) { _outTap[_outTapPtr] += _ipFft[t].Real * _winShape[t]; _outTapPtr = (_outTapPtr + 1) & _wrapMask; }
            for (var i = 0; i < _sliceSepar; i++) { _ipOutput[i] = _outTap[_outTapPtr]; _outTap[_outTapPtr] = 0; _outTapPtr = (_outTapPtr + 1) & _wrapMask; }
            for (var t = 0; t < _winLen; t++) { _outTap[_outTapPtr] += _ipFft[t].Imaginary * _winShape[t]; _outTapPtr = (_outTapPtr + 1) & _wrapMask; }
            for (var i = 0; i < _sliceSepar; i++) { _ipOutput[_sliceSepar + i] = _outTap[_outTapPtr]; _outTap[_outTapPtr] = 0; _outTapPtr = (_outTapPtr + 1) & _wrapMask; }
            LimitOutputPeaks(2.5); LimitOutputPeaks(2.5);
        }

        // ---------------------------------------------------------------- demodulator
        private void DemodProcess(double[] input, int offset)
        {
            var wrap = _symbolLen - 1; int inpIdx, t;
            var re = new double[_symbolLen]; var im = new double[_symbolLen];
            for (inpIdx = 0; inpIdx < _symbolSepar2; inpIdx++) { _dmTap[_dmTapPtr] = input[offset + inpIdx]; _dmTapPtr = (_dmTapPtr + 1) & wrap; }
            for (t = 0; t < _symbolLen; t++) { re[t] = _dmTap[_dmTapPtr] * _dmShape[t]; _dmTapPtr = (_dmTapPtr + 1) & wrap; }
            for (; inpIdx < _symbolSepar; inpIdx++) { _dmTap[_dmTapPtr] = input[offset + inpIdx]; _dmTapPtr = (_dmTapPtr + 1) & wrap; }
            for (t = 0; t < _symbolLen; t++) { im[t] = _dmTap[_dmTapPtr] * _dmShape[t]; _dmTapPtr = (_dmTapPtr + 1) & wrap; }
            var buf = new Complex[_symbolLen]; for (t = 0; t < _symbolLen; t++) buf[t] = new Complex(re[t], im[t]);
            _dmFftEngine.Forward(buf, _dmFft);
            SeparTwoReals(_dmFft, _dmSpec0, _dmSpec1, _symbolLen);
            if (_reverse)
            {
                var freq = _firstCarrier;
                for (var idx = 0; idx < _decodeWidth; idx++, freq--) { _dmEnergy[0][idx] = En(_dmSpec0[freq]); _dmEnergy[1][idx] = En(_dmSpec1[freq]); }
            }
            else
            {
                var freq = _firstCarrier - _decodeMargin;
                for (var idx = 0; idx < _decodeWidth; idx++, freq++) { _dmEnergy[0][idx] = En(_dmSpec0[freq]); _dmEnergy[1][idx] = En(_dmSpec1[freq]); }
            }
        }

        private static double En(Complex z) => z.Real * z.Real + z.Imaginary * z.Imaginary;

        private void SoftDecode(double[] symbol, int slice, int freqOffset)
        {
            for (var b = 0; b < _bits; b++) symbol[b] = 0;
            var e = _dmEnergy[slice]; var baseIdx = _decodeMargin + freqOffset; double total = 0; var freq = 0;
            for (var idx = 0; idx < _carriers; idx++)
            {
                var symb = OliviaMath.BinaryCode(idx);                                  // UseGrayCode = 1
                var energy = e[baseIdx + freq]; energy *= energy; total += energy;
                var mask = 1;
                for (var b = 0; b < _bits; b++) { if ((symb & mask) != 0) symbol[b] -= energy; else symbol[b] += energy; mask <<= 1; }
                freq += CarrierSepar;
            }
            if (total > 0) for (var b = 0; b < _bits; b++) symbol[b] /= total;
        }

        private static void Lp3(double[] f, double inp, double weight)
        {
            // f[0] = Out1, f[1] = Out2, f[2] = Output
            const double feedback = 0.1; weight *= 2.0;
            var diffI1 = inp - f[0]; var diff12 = f[0] - f[1]; var diff23 = f[1] - f[2];
            diffI1 *= weight; f[0] += diffI1; diff12 *= weight; f[1] += diff12; diff23 *= weight; f[2] += diff23; diff23 *= feedback; f[1] += diff23;
        }

        private readonly double[] _symbol = new double[8];

        private void ProcessSymbol(double[] input, int offset)
        {
            DemodProcess(input, offset);
            var dptr = 0;
            for (var slice = 0; slice < Slices; slice++)
            {
                var noiseRow = _syncNoise[_blockPhase]; var signalRow = _syncSignal[_blockPhase];
                var pipeRow = _pipeData[_blockPhase][_pipePtr[_blockPhase]];
                var bestSliceOffset = 0; double bestSliceSignal = 0;
                for (var off = 0; off < _freqOffsets; off++)
                {
                    SoftDecode(_symbol, slice, off - _freqOffsets / 2);
                    var d = _decoders[dptr]; d.Input(_symbol); d.Process(); pipeRow[off] = d.PackedOutput();
                    Lp3(noiseRow[off], d.NoiseEnergy, _syncFilterWeight);
                    Lp3(signalRow[off], d.Signal, _syncFilterWeight);
                    var signal = signalRow[off][2];
                    if (signal > bestSliceSignal) { bestSliceSignal = signal; bestSliceOffset = off; }
                    dptr++;
                }
                _pipePtr[_blockPhase] = (_pipePtr[_blockPhase] + 1) % _syncIntegLen;
                if (_blockPhase == _bestBlockPhase) { _bestSignal = bestSliceSignal; _bestFreqOffset = bestSliceOffset; }
                else if (bestSliceSignal > _bestSignal) { _bestSignal = bestSliceSignal; _bestBlockPhase = _blockPhase; _bestFreqOffset = bestSliceOffset; }
                var dist = _blockPhase - _bestBlockPhase; if (dist < 0) dist += _blockPhases;
                if (dist == _blockPhases / 2)
                {
                    var bestNoise = Math.Sqrt(_syncNoise[(_blockPhase + 1) % _blockPhases][0][2]);     // fldigi's library reads the integrator just after the row it worked on (the first offset of the next phase)
                    _syncSnr = bestNoise == 0 ? 0 : _bestSignal / bestNoise;
                    if (_syncSnr >= SyncThreshold)
                    {
                        var block = _pipeData[_bestBlockPhase][_pipePtr[_bestBlockPhase]][_bestFreqOffset];
                        for (var b = 0; b < _bits; b++) { _output.Enqueue((byte)(block & 0xFF)); block >>= 8; }
                    }
                    if (_syncSnr > 100) _syncSnr = 0;
                }
                _blockPhase++;
            }
            if (_blockPhase >= _blockPhases) _blockPhase -= _blockPhases;
        }
    }
}

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>Streaming Olivia/Contestia decoder for the SDR tab (8 kHz audio): finds the band from a slow average of the spectrum, then runs the receiver (which searches the exact frequency and timing by itself) and shows the text as it arrives.</summary>
    public sealed class OliviaDecoder : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate, FftN = 4096;
        private readonly OliviaParams _p;
        private readonly List<short> _hist = new();
        private readonly double[] _power = new double[FftN / 2]; private readonly double[] _win = ModeDsp.Hann(FftN); private int _powerCount; private long _lastFft, _lastSearch, _total, _lastCharAt;
        private OliviaReceiver? _rx; private bool _escape; private int _chars; private bool _lastCr; private string _lastInfo = "";

        public event Action<string>? Text;
        public event Action<string>? Info;

        public OliviaDecoder(OliviaParams p)
        {
            _p = p;
            Info?.Invoke(Loc.T($"{p.Name} · in ascolto del segnale…", $"{p.Name} · listening for the signal…"));
        }

        public void Feed(ReadOnlySpan<short> pcm)
        {
            var i0 = 0;
            for (var i = 0; i < pcm.Length; i++)
            {
                var s = pcm[i];
                _total++;
                if (_rx == null)
                {
                    _hist.Add(s); if (_hist.Count > Fs * 20) _hist.RemoveRange(0, _hist.Count - Fs * 20);
                    if (_hist.Count >= FftN && _total - _lastFft >= FftN / 2)
                    {
                        _lastFft = _total;
                        var re = new double[FftN]; var im = new double[FftN]; var start = _hist.Count - FftN;
                        for (var k = 0; k < FftN; k++) re[k] = _hist[start + k] * _win[k];
                        ModeDsp.Fft(re, im);
                        for (var k = 0; k < FftN / 2; k++) _power[k] = _power[k] * 0.98 + (re[k] * re[k] + im[k] * im[k]);
                        _powerCount++;
                    }
                    if (_total - _lastSearch >= Fs * 2 && _powerCount >= 20)
                    {
                        _lastSearch = _total;
                        var carrier = FldigiDecoder.FindCarrierInPower(_power, FftN, _p.Bandwidth, 1.5);
                        if (carrier > 0)
                        {
                            _rx = new OliviaReceiver(_p, carrier); _lastCharAt = _total; _chars = 0; _escape = false;
                            SetInfo(string.Format(CultureInfo.InvariantCulture, "{0} · {1:0} Hz", _p.Name, carrier));
                            var arr = _hist.ToArray(); _hist.Clear(); Array.Clear(_power); _powerCount = 0;
                            Push(arr);                         // what was kept while looking for the band is decoded too
                            i0 = i + 1;                        // the rest of this call goes straight to the receiver
                        }
                    }
                }
                else break;
            }
            if (_rx != null && i0 < pcm.Length)
            {
                var rest = pcm[i0..];
                var d = new double[rest.Length]; for (var k = 0; k < d.Length; k++) d[k] = rest[k];
                _rx.Process(d);
                while (_rx.TryGetChar(out var c)) OnChar(c);
                _total += Math.Max(0, rest.Length - 1);
                // no text for a long time: the signal is gone or it moved: look again
                if (_total - _lastCharAt > Fs * 90) { _rx = null; _hist.Clear(); Array.Clear(_power); _powerCount = 0; _lastSearch = _total; SetInfo(Loc.T($"{_p.Name} · in ascolto del segnale…", $"{_p.Name} · listening for the signal…")); }
            }
        }

        private readonly short[] _one = new short[1];

        private void Push(short[] samples)
        {
            var d = new double[samples.Length]; for (var i = 0; i < d.Length; i++) d[i] = samples[i];
            _rx!.Process(d);
            while (_rx.TryGetChar(out var c)) OnChar(c);
        }

        private void SetInfo(string s) { if (s != _lastInfo) { _lastInfo = s; Info?.Invoke(s); } }

        private void OnChar(byte b)
        {
            int c = b;
            if (_escape) { _escape = false; c += 128; }
            else if (c == 127) { _escape = true; return; }
            if (c <= 7) return;
            _lastCharAt = _total; _chars++;
            if (c == 13) { _lastCr = true; Text?.Invoke("\n"); return; }
            if (c == 10) { if (!_lastCr) Text?.Invoke("\n"); _lastCr = false; return; }
            _lastCr = false;
            if (c == 8) return;
            if (c >= 32 && c < 127) Text?.Invoke(((char)c).ToString());
            else if (c >= 160) Text?.Invoke(((char)c).ToString());
            if (_chars % 20 == 0 && _rx != null) SetInfo(string.Format(CultureInfo.InvariantCulture, "{0} · {1:0} Hz · S/N {2:0.0}", _p.Name, _rx.FrequencyOffsetHz, _rx.SignalToNoise));
        }

        public void Dispose() { }
    }
}
