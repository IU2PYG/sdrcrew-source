using System;
using System.Collections.Generic;
using System.Numerics;

namespace SDRCrew.Web.Services.Hfdl.Native
{
    /// <summary>
    /// HFDL channel receiver following the signal chain of dumphfdl (S. Pajdowski, GPL-3.0): resampler to 3 samples/symbol, AGC, matched filter, polyphase symbol
    /// synchroniser, Costas loop, LMS equalizer trained on the probe sequences, and a symbol-by-symbol framer that looks for the A, A, M1 sequences in the demodulated
    /// bits. The DSP building blocks (AGC, symsync, equalizer, PSK modems) are rewritten after liquid-dsp (J. Gaeddert, MIT). The data symbols of a burst are demapped,
    /// deinterleaved and Viterbi decoded with the routines the older <see cref="HfdlReceiver"/> uses, and handed on as an <see cref="HfdlBurst"/>.
    /// </summary>
    public sealed class HfdlSyncReceiver
    {
        public event Action<HfdlBurst>? BurstReceived;
        public long Bursts { get; private set; }
        /// <summary>Test hook: when set, a burst whose Viterbi output fails <see cref="HfdlCrc"/> is also reported.</summary>
        public bool ReportAll { get; set; }
        /// <summary>Test hook: invert the second convolutional output.</summary>
        public bool InvertB { get; set; }

        // ---- constants from dumphfdl ----
        private const int Sps = 3, SymbolRate = 1800;
        private const int ALen = 127, M1Len = 127, M2Len = 15, MShiftCnt = 8, TLen = 15, EqLen = 15, DataFrameLen = 30;
        private const int DataFramesSingle = 72, DataFramesDouble = 168;
        private const int DataSymbolsMax = DataFramesDouble * DataFrameLen;
        private const int PreambleLen = 2 * ALen + M1Len + M2Len + 9 * TLen;
        private const int SingleSlotFrameLen = 448 + PreambleLen + DataFramesSingle * (DataFrameLen + TLen);
        private const float CorrThresholdA1 = 0.36f, CorrThresholdA2 = 0.3f, CorrThresholdM1 = 0.3f;
        private const int MaxSearchRetries = 3;
        private const int DeintRows = 40, DeintPopRowShift = 9;

        private static readonly (int bits, int segments, int codeRate, int pushShift)[] FrameParams =
        {
            (1, DataFramesSingle, 4, 17), (1, DataFramesSingle, 2, 17), (2, DataFramesSingle, 2, 17), (3, DataFramesSingle, 2, 17),
            (1, DataFramesDouble, 4, 23), (1, DataFramesDouble, 2, 23), (2, DataFramesDouble, 2, 23), (3, DataFramesDouble, 2, 23),
        };

        private static readonly float[] MatchedFilter =
        {
            -0.0170974647427123f, 0.01148231492068473f, 0.03138375667422348f, 0.009454398851680437f,
            -0.04161644170893816f, -0.06451564801420356f, -0.005495792933327306f, 0.1316404671361545f,
            0.2759693160697777f, 0.3375901874933208f, 0.2759693160697777f, 0.1316404671361545f,
            -0.005495792933327306f, -0.06451564801420356f, -0.04161644170893816f, 0.009454398851680437f,
            0.03138375667422348f, 0.01148231492068473f, -0.0170974647427123f,
        };

        private static readonly float[][] TSeq =
        {
            new float[] { 1, 1, 1, -1, 1, 1, -1, -1, 1, -1, 1, -1, -1, -1, -1 },
            new float[] { -1, -1, -1, 1, -1, -1, 1, 1, -1, 1, -1, 1, 1, 1, 1 },
        };
        private const uint TBits = 0x9AF;

        // A and M1 templates as 127 bit registers: the oldest bit of the sequence in bit 126
        private static readonly UInt128 ATemplate;
        private static readonly UInt128[] M1Templates = new UInt128[MShiftCnt];
        private static readonly UInt128 Mask127 = (UInt128.One << 127) - 1;

        static HfdlSyncReceiver()
        {
            byte[] aOctets = { 0x5B, 0xBC, 0x74, 0x57, 0x03, 0xD9, 0x89, 0x39, 0xF2, 0x08, 0xD5, 0x36, 0x94, 0x2C, 0x32, 0xFE };
            UInt128 a = 0;
            for (var i = 0; i < ALen; i++) a = (a << 1) | (UInt128)((aOctets[i / 8] >> (7 - i % 8)) & 1);
            ATemplate = a;
            for (var s = 0; s < MShiftCnt; s++)
            {
                UInt128 m = 0;
                for (var j = 0; j < M1Len; j++) m = (m << 1) | (UInt128)HfdlTables.M1Base[(HfdlTables.M1Shifts[s] + j) % M1Len];
                M1Templates[s] = m;
            }
        }

        // ---- the signal chain ----
        private readonly double _fsIn;
        private readonly Resampler _resampler;
        private readonly Agc _agc = new(0.01f);
        private readonly Fir _mf = new(MatchedFilter);
        private readonly SymSync _ss = new(Sps, 3, 0.9f, 16);
        private readonly Costas _loop = new();
        private readonly Equalizer _eq = new(EqLen, 0.45f, 0.1f);

        // ---- state ----
        private enum Sampler { EmitBits = 1, EmitSymbols = 2, Skip = 3 }
        private enum Framer { A1 = 1, A2 = 2, M1 = 3, M2Skip = 4, EqTrain = 5, Data1 = 6, Data2 = 7 }
        private Sampler _sState = Sampler.EmitBits;
        private Framer _frState = Framer.A1;
        private int _dataArity, _curArity = 1;
        private int _symbolsWanted = 1, _searchRetries, _eqTrainSeqCnt, _dataSegmentCnt, _tIdx, _m1;
        private uint _bitmask;
        private long _symbolCnt, _symsyncOutIdx;
        private UInt128 _bits;
        private int _bitCount;
        private readonly List<Complex> _training = new(TLen), _data = new(DataSymbolsMax);
        private List<Complex> _current;
        private float _freqErrHz, _signalLevel, _noiseFloor = 1f;
        private double _frameSymbolCnt;
        private uint _noiseClk;
        private int _trainBitsBad, _trainBitsTotal;
        private static readonly long MaxSymbolsWithoutFrame = 13L * SingleSlotFrameLen;
        private readonly Complex[] _symbols = new Complex[8];

        public HfdlSyncReceiver(double sampleRateHz)
        {
            _fsIn = sampleRateHz;
            _resampler = new Resampler(sampleRateHz, SymbolRate * Sps);
            _current = _training;
            FramerReset();
        }

        public void Process(ReadOnlySpan<float> i, ReadOnlySpan<float> q)
        {
            for (var k = 0; k < i.Length; k++)
            {
                _resampler.Push(new Complex(i[k], q[k]));
                while (_resampler.TryPop(out var x)) OnResampled(x);
            }
        }

        private void OnResampled(Complex x)
        {
            var r = _agc.Execute(x);
            var s = _mf.Execute(r);
            if (_frState == Framer.A1 && (++_noiseClk & 0xFFu) == 0xFFu)
                _noiseFloor = 0.65f * _noiseFloor + 0.35f * Math.Min(_noiseFloor, _agc.SignalLevel) + 1e-6f;
            var n = _ss.Execute(s, _symbols);
            for (var si = 0; si < n; si++, _symsyncOutIdx++)
            {
                _loop.Step();
                var rr = _symbols[si] * Complex.FromPolarCoordinates(1, -_loop.Phi);
                if (Math.Abs(_loop.Dphi) > 0.25f && _frState == Framer.A1) { _loop.Reset(); _ss.Reset(); }
                _eq.Push(rr);
                if ((_symsyncOutIdx & 1) == 0) continue;
                var y = _eq.Execute();
                if (_frState == Framer.EqTrain)
                {
                    _eq.Step(TSeq[_bitmask & 1][_tIdx], y);
                    _tIdx++;
                }
                var (bits, perr) = Demod(_curArity, y);
                _loop.Adjust(perr);
                _symbolCnt++;
                if (_symbolCnt >= MaxSymbolsWithoutFrame && _frState == Framer.A1) { _symbolCnt = 0; _loop.Reset(); _ss.Reset(); }

                if (_sState == Sampler.EmitBits)
                {
                    var b = bits ^ _bitmask;
                    for (var k = 0; k < _curArity; k++, b >>= 1) PushBit(b & 1);
                }
                else if (_sState == Sampler.EmitSymbols) _current.Add(y);

                if (_frState > Framer.A1)
                {
                    _signalLevel = (float)((_signalLevel * _frameSymbolCnt + _agc.SignalLevel) / (_frameSymbolCnt + 1.0));
                    _frameSymbolCnt += 1.0;
                }
                if (_symbolsWanted > 1) { _symbolsWanted--; continue; }

                switch (_frState)
                {
                    case Framer.A1:
                        var corrA1 = Corr(ATemplate);
                        if (Math.Abs(corrA1) > CorrThresholdA1)
                        {
                            _bitmask = corrA1 > 0 ? 0u : ~0u;
                            _signalLevel = _agc.SignalLevel;
                            _frameSymbolCnt = 1;
                            _symbolsWanted = ALen;
                            _searchRetries = 0;
                            _frState = Framer.A2;
                        }
                        break;
                    case Framer.A2:
                        var corrA2 = Corr(ATemplate);
                        if (Math.Abs(corrA2) > CorrThresholdA2)
                        {
                            _freqErrHz = (float)(_loop.Dphi * SymbolRate / (2.0 * Math.PI));
                            _symbolsWanted = M1Len;
                            _searchRetries = 0;
                            _frState = Framer.M1;
                        }
                        else if (++_searchRetries >= MaxSearchRetries) FramerReset();
                        break;
                    case Framer.M1:
                        var best = -1; float bestCorr = 0;
                        for (var t = 0; t < MShiftCnt; t++)
                        {
                            var c = Math.Abs(Corr(M1Templates[t]));
                            if (c > bestCorr) { bestCorr = c; best = t; }
                        }
                        if (bestCorr > CorrThresholdM1)
                        {
                            _dataSegmentCnt = FrameParams[best].segments;
                            _dataArity = FrameParams[best].bits;
                            _m1 = best;
                            _symbolsWanted = M2Len;
                            _searchRetries = 0;
                            _frState = Framer.M2Skip;
                            _sState = Sampler.Skip;
                        }
                        else FramerReset();
                        break;
                    case Framer.M2Skip:
                        _training.Clear();
                        _symbolsWanted = TLen;
                        _eqTrainSeqCnt = 9;
                        _frState = Framer.EqTrain;
                        _sState = Sampler.EmitSymbols;
                        break;
                    case Framer.EqTrain:
                        TrainBitErrors();
                        _training.Clear();
                        if (_eqTrainSeqCnt > 1) { _eqTrainSeqCnt--; _symbolsWanted = TLen; _tIdx = 0; }
                        else if (_dataSegmentCnt > 0)
                        {
                            _symbolsWanted = DataFrameLen / 2;
                            _frState = Framer.Data1;
                            _curArity = _dataArity;
                            _current = _data;
                        }
                        else
                        {
                            DecodeUserData();
                            FramerReset();
                            _symbolCnt = 0;
                        }
                        break;
                    case Framer.Data1:
                        _symbolsWanted = DataFrameLen / 2;
                        _frState = Framer.Data2;
                        break;
                    case Framer.Data2:
                        _dataSegmentCnt--;
                        _curArity = 1;
                        _current = _training;
                        _frState = Framer.EqTrain;
                        _eqTrainSeqCnt = 1;
                        _symbolsWanted = TLen;
                        _tIdx = 0;
                        break;
                }
            }
        }

        private void PushBit(uint b) { _bits = ((_bits << 1) | b) & Mask127; if (_bitCount < ALen) _bitCount++; }

        private float Corr(UInt128 template)
        {
            var d = (_bits ^ template) & Mask127;
            var diff = BitOperations.PopCount((ulong)d) + BitOperations.PopCount((ulong)(d >> 64));
            var agree = ALen - diff;
            return 2.0f * agree / ALen - 1.0f;
        }

        private void FramerReset()
        {
            _frState = Framer.A1;
            _symbolsWanted = 1;
            _searchRetries = 0;
            _curArity = 1;
            _trainBitsTotal = _trainBitsBad = 0;
            _tIdx = 0;
            _current = _training;
            _eq.Reset();
            _data.Clear();
            _training.Clear();
            _ss.Reset();
            _sState = Sampler.EmitBits;
            _bitmask = 0;
        }

        private void TrainBitErrors()
        {
            uint t = 0;
            foreach (var s in _training)
            {
                uint bit = s.Real > 0 ? 0u : 1u;
                bit ^= _bitmask & 1;
                t = (t << 1) | bit;
            }
            _trainBitsTotal += TLen; _trainBitsBad += BitOperations.PopCount((t ^ TBits) & 0x7FFF);
        }

        // ---- PSK modems after liquid-dsp: hard symbol and the phase error Im(r * conj(x_hat)) ----
        private static (uint bits, float perr) Demod(int arity, Complex x)
        {
            switch (arity)
            {
                case 1:
                {
                    var sym = x.Real > 0 ? 0u : 1u;
                    var xh = sym != 0 ? -1.0 : 1.0;
                    return (sym, (float)(x * Complex.Conjugate(new Complex(xh, 0))).Imaginary);
                }
                case 2:
                {
                    var sym = (x.Real > 0 ? 0u : 1u) + (x.Imaginary > 0 ? 0u : 2u);
                    const double h = 0.70710678118654752;
                    var xh = new Complex((sym & 1) != 0 ? -h : h, (sym & 2) != 0 ? -h : h);
                    return (sym, (float)(x * Complex.Conjugate(xh)).Imaginary);
                }
                default:
                {
                    var idx = Psk8Index(x);
                    var sym = (uint)(idx ^ (idx >> 1));
                    var xh = Complex.FromPolarCoordinates(1, idx * Math.PI / 4);
                    return (sym, (float)(x * Complex.Conjugate(xh)).Imaginary);
                }
            }
        }

        private static int Psk8Index(Complex x)
        {
            var th = Math.Atan2(x.Imaginary, x.Real);
            var n = (int)Math.Round(th / (Math.PI / 4));
            return ((n % 8) + 8) % 8;
        }

        /// <summary>Soft chips of one symbol, positive meaning a 0 bit, in the order the bits were sent (most significant first).</summary>
        private static void SoftChips(int arity, Complex x, float[] o, int at)
        {
            static float Q(double llr) { var v = Math.Clamp((int)(llr * 16 + 127), 0, 255); return -(v - 127) / 16f; }
            if (arity == 1) { o[at] = Q(-2.0 * x.Real * 4.0); return; }
            if (arity == 2)
            {
                // liquid-dsp PSK4 (what dumphfdl uses): constellation points at 0, 90, 180 and 270 degrees, symbol bits = Gray code of the point index,
                // so the first bit is the sign of (re + im) and the second the sign of (re - im), each projected on a diagonal
                const double r = 0.70710678118654752;
                o[at] = Q(-2.0 * (x.Real + x.Imaginary) * r * 5.8); o[at + 1] = Q(-2.0 * (x.Real - x.Imaginary) * r * 5.8); return;
            }
            var idx = Psk8Index(x);
            var d0 = new double[3]; var d1 = new double[3];
            for (var k = 0; k < 3; k++) { d0[k] = 8.0; d1[k] = 8.0; }
            void Upd(int ci)
            {
                var c = Complex.FromPolarCoordinates(1, ci * Math.PI / 4);
                var e = x - c; var dd = e.Real * e.Real + e.Imaginary * e.Imaginary;
                var sym = ci ^ (ci >> 1);
                for (var k = 0; k < 3; k++)
                {
                    var bit = (sym >> (2 - k)) & 1;
                    if (bit != 0) { if (dd < d1[k]) d1[k] = dd; } else if (dd < d0[k]) d0[k] = dd;
                }
            }
            Upd(idx); Upd((idx + 1) & 7); Upd((idx + 7) & 7);
            const double gamma = 1.2 * 8;
            for (var k = 0; k < 3; k++) o[at + k] = Q((d0[k] - d1[k]) * gamma);
        }

        // ---- user data: descramble, demap, deinterleave, Viterbi ----
        private void DecodeUserData()
        {
            var prm = FrameParams[_m1];
            var nSym = prm.segments * DataFrameLen;
            if (_data.Count != nSym) return;
            var arity = _dataArity;
            var chips = new float[nSym * arity];
            var flip = (_bitmask & 1) != 0 ? -1.0 : 1.0;
            for (var i = 0; i < nSym; i++)
            {
                var sym = _data[i] * ((HfdlTables.Scrambler[i % 120] == 1 ? -1.0 : 1.0) * flip);
                SoftChips(arity, sym, chips, i * arity);
            }
            // deinterleave (dumphfdl: table of 40 rows, pushed along a diagonal, popped with a row step of 9)
            var cols = nSym * arity / DeintRows;
            var table = new float[DeintRows * cols];
            int row = 0, col = 0;
            for (var j = 0; j < chips.Length; j++)
            {
                table[row * cols + col] = chips[j];
                row++;
                if (row == DeintRows) { row = 0; col++; }
                col -= prm.pushShift;
                if (col < 0) col += cols;
            }
            row = col = 0;
            var deint = new float[chips.Length];
            for (var j = 0; j < deint.Length; j++)
            {
                deint[j] = table[row * cols + col];
                row = (row + DeintPopRowShift) % DeintRows;
                if (row == 0) col++;
            }
            float[] soft;
            if (prm.codeRate == 4)
            {
                soft = new float[deint.Length / 2];
                for (var k = 0; k < soft.Length; k++) soft[k] = 0.5f * (deint[2 * k] + deint[2 * k + 1]);
            }
            else soft = deint;
            var bitsOut = HfdlViterbi.Decode(soft, InvertB, out var pm);
            var oct = new byte[bitsOut.Length / 8];
            for (var k = 0; k < oct.Length; k++) { var v = 0; for (var b = 0; b < 8; b++) v |= bitsOut[8 * k + b] << b; oct[k] = (byte)v; }
            Bursts++;
            var rate = (int)Math.Round(SymbolRate * (double)prm.bits / prm.codeRate * DataFrameLen / (DataFrameLen + TLen));
            double sumAbs = 0; foreach (var v in soft) sumAbs += Math.Abs(v);
            BurstReceived?.Invoke(new HfdlBurst
            {
                StartSample = _symsyncOutIdx, BitRate = rate, LongInterleaver = prm.segments == DataFramesDouble,
                FrequencyOffsetHz = _freqErrHz, PreambleScore = 1.0 - _trainBitsBad / (double)Math.Max(1, _trainBitsTotal),
                SnrDb = 20 * Math.Log10(Math.Max(1e-9, _signalLevel) / Math.Max(1e-9, _noiseFloor)),
                PathMetric = pm, PathRatio = sumAbs > 0 ? pm / sumAbs : 0, Octets = oct, Symbols = nSym,
            });
        }

        // =====================================================================================================
        //  DSP blocks (liquid-dsp equivalents)
        // =====================================================================================================

        private static float Besseli0(double z)
        {
            double sum = 1, term = 1; var z2 = z * z / 4;
            for (var k = 1; k < 64; k++) { term *= z2 / ((double)k * k); sum += term; if (term < 1e-12 * sum) break; }
            return (float)sum;
        }

        private static float KaiserWindow(int i, int len, float beta)
        {
            var t = i - (len - 1) / 2.0; var r = 2 * t / (len - 1);
            return Besseli0(beta * Math.Sqrt(Math.Max(0, 1 - r * r))) / Besseli0(beta);
        }

        private static float KaiserBeta(float @as)
        {
            @as = Math.Abs(@as);
            float beta;
            if (@as > 50) beta = 0.1102f * (@as - 8.7f);
            else if (@as > 21) beta = (float)(0.5842 * Math.Pow(@as - 21, 0.4) + 0.07886 * (@as - 21));
            else beta = 0;
            if (@as > 110) beta *= 1.02f;
            return beta;
        }

        private static float Sinc(double x) => Math.Abs(x) < 1e-9 ? 1f : (float)(Math.Sin(Math.PI * x) / (Math.PI * x));

        /// <summary>liquid_firdes_kaiser</summary>
        private static float[] FirKaiser(int n, float fc, float @as)
        {
            var beta = KaiserBeta(@as); var h = new float[n];
            for (var i = 0; i < n; i++) h[i] = Sinc(2.0 * fc * (i - (n - 1) / 2.0)) * KaiserWindow(i, n, beta);
            return h;
        }

        /// <summary>Fractional rate converter with a windowed sinc interpolator.</summary>
        private sealed class Resampler
        {
            private const int HalfTaps = 10;
            private readonly double _step;          // input samples per output sample
            private readonly double _cut;           // normalised cutoff of the interpolator (cycles per input sample)
            private readonly List<Complex> _in = new();
            private double _t;                      // position of the next output, in input samples (index into _in)
            private long _drop;
            public Resampler(double fsIn, double fsOut)
            {
                _step = fsIn / fsOut; _cut = 0.5 * Math.Min(1.0, fsOut / fsIn) * 0.97;
                _t = HalfTaps;
                for (var i = 0; i < 2 * HalfTaps + 1; i++) _in.Add(Complex.Zero);
            }
            public void Push(Complex x) => _in.Add(x);
            public bool TryPop(out Complex y)
            {
                var n0 = (int)Math.Floor(_t);
                if (n0 + HalfTaps + 1 >= _in.Count) { y = default; return false; }
                var frac = _t - n0; Complex acc = 0;
                for (var k = -HalfTaps + 1; k <= HalfTaps; k++)
                {
                    var d = k - frac;                       // distance from the output instant to sample n0+k
                    var w = 0.5 * (1 + Math.Cos(Math.PI * d / HalfTaps));
                    acc += _in[n0 + k] * (2 * _cut * Sinc(2 * _cut * d) * w);
                }
                y = acc; _t += _step;
                var drop = (int)Math.Floor(_t) - HalfTaps - 1;
                if (drop > 256) { _in.RemoveRange(0, drop); _t -= drop; }
                return true;
            }
        }

        private sealed class Agc
        {
            private float _g = 1f, _y2 = 1f; private readonly float _alpha;
            public Agc(float bw) { _alpha = bw; }
            public float SignalLevel => 1f / _g;
            public Complex Execute(Complex x)
            {
                var y = x * _g;
                var y2 = (float)(y.Real * y.Real + y.Imaginary * y.Imaginary);
                _y2 = (1f - _alpha) * _y2 + _alpha * y2;
                if (_y2 > 1e-6f) _g *= (float)Math.Exp(-0.5 * _alpha * Math.Log(_y2));
                if (_g > 1e6f) _g = 1e6f;
                return y;
            }
        }

        private sealed class Fir
        {
            private readonly float[] _h; private readonly Complex[] _w; private int _pos;
            public Fir(float[] h) { _h = h; _w = new Complex[h.Length]; }
            public Complex Execute(Complex x)
            {
                _w[_pos] = x; Complex acc = 0; var idx = _pos;
                for (var k = 0; k < _h.Length; k++) { acc += _w[idx] * _h[k]; if (--idx < 0) idx = _h.Length - 1; }
                _pos = (_pos + 1) % _h.Length;
                return acc;
            }
        }

        /// <summary>Costas loop as in dumphfdl: phase and frequency, errors clipped to +-1.</summary>
        private sealed class Costas
        {
            private const float Alpha = 0.1f;
            private const float Beta = 0.047f * Alpha * Alpha;
            public float Phi, Dphi;
            public void Step() { Phi += Dphi; if (Phi > Math.PI) Phi -= (float)(2 * Math.PI); else if (Phi < -Math.PI) Phi += (float)(2 * Math.PI); }
            public void Adjust(float err) { err = Math.Clamp(err, -1f, 1f); Phi += Alpha * err; Dphi += Beta * err; }
            public void Reset() { Phi = Dphi = 0; }
        }

        /// <summary>symsync_crcf with a Kaiser prototype (liquid-dsp): polyphase filterbank, derivative filterbank and a second order loop filter.</summary>
        private sealed class SymSync
        {
            private readonly int _k, _npfb, _hSub;
            private readonly float[][] _mf, _dmf;           // [filter][n] aligned with the window, newest sample last
            private readonly Complex[] _w; private int _wPos;
            private double _rate, _del, _tau, _bf, _q, _qHat; private int _b, _decim;
            private readonly int _kOut = 2;
            private readonly double[] _B = new double[3], _A = new double[3];
            private double _v1, _v2, _rateAdjust;

            public SymSync(int k, int m, float beta, int npfb)
            {
                _k = k; _npfb = npfb;
                var hLen = 2 * npfb * k * m + 1;
                var fc = 0.75f;
                var hf = FirKaiser(hLen, fc / (k * npfb), 40f);
                var h = new float[hLen];
                for (var i = 0; i < hLen; i++) h[i] = hf[i] * 2f * fc;
                _hSub = hLen / npfb;
                var dh = new float[hLen]; float hdhMax = 0;
                for (var i = 0; i < hLen; i++)
                {
                    dh[i] = i == 0 ? h[i + 1] - h[hLen - 1] : i == hLen - 1 ? h[0] - h[i - 1] : h[i + 1] - h[i - 1];
                    if (Math.Abs(h[i] * dh[i]) > hdhMax || i == 0) hdhMax = Math.Abs(h[i] * dh[i]);
                }
                for (var i = 0; i < hLen; i++) dh[i] *= 0.06f / hdhMax;
                _mf = new float[npfb][]; _dmf = new float[npfb][];
                for (var i = 0; i < npfb; i++)
                {
                    _mf[i] = new float[_hSub]; _dmf[i] = new float[_hSub];
                    for (var n = 0; n < _hSub; n++) { _mf[i][_hSub - n - 1] = h[i + n * npfb]; _dmf[i][_hSub - n - 1] = dh[i + n * npfb]; }
                }
                _w = new Complex[_hSub];
                SetLoopBandwidth(0.001f);
                Reset();
            }

            private void SetLoopBandwidth(float bt)
            {
                var alpha = 1.0 - bt; var beta = 0.22 * bt; var a = 0.5; var b = 0.495;
                var a0 = 1.0 - a * alpha;
                _B[0] = beta / a0; _B[1] = 0; _B[2] = 0;
                _A[0] = 1; _A[1] = -b * alpha / a0; _A[2] = 0;
                _rateAdjust = 0.5 * bt;
            }

            public void Reset()
            {
                Array.Clear(_w); _wPos = 0;
                _rate = (double)_k / _kOut; _del = _rate; _b = 0; _bf = 0; _tau = 0; _q = 0; _qHat = 0; _decim = 0;
                _v1 = _v2 = 0;
            }

            private Complex Dot(float[] h)
            {
                Complex acc = 0; var idx = _wPos;                        // _wPos is the oldest sample
                for (var j = 0; j < _hSub; j++) { acc += _w[idx] * h[j]; if (++idx == _hSub) idx = 0; }
                return acc;
            }

            public int Execute(Complex x, Complex[] y)
            {
                _w[_wPos] = x; _wPos = (_wPos + 1) % _hSub;                   // the oldest sample is overwritten, _wPos now points at the new oldest
                var n = 0;
                while (_b < _npfb)
                {
                    var mf = Dot(_mf[_b]);
                    y[n] = mf / _k;
                    if (_decim == _kOut)
                    {
                        _decim = 0;
                        var dmf = Dot(_dmf[_b]);
                        _q = (Complex.Conjugate(mf) * dmf).Real;
                        if (_q > 1) _q = 1; else if (_q < -1) _q = -1;
                        // second order section, direct form II
                        var v0 = _q - _A[1] * _v1 - _A[2] * _v2;
                        _qHat = _B[0] * v0 + _B[1] * _v1 + _B[2] * _v2;
                        _v2 = _v1; _v1 = v0;
                        _rate += _rateAdjust * _qHat;
                        _del = _rate + _qHat;
                    }
                    _decim++;
                    _tau += _del;
                    _bf = _tau * _npfb;
                    _b = (int)Math.Round(_bf, MidpointRounding.AwayFromZero);
                    n++;
                }
                _tau -= 1.0; _bf -= _npfb; _b -= _npfb;
                return n;
            }
        }

        /// <summary>eqlms_cccf: complex LMS equalizer with a normalised update.</summary>
        private sealed class Equalizer
        {
            private readonly int _n; private readonly float _mu;
            private readonly Complex[] _h0, _w; private readonly Complex[] _buf; private int _bufPos;
            private readonly float[] _x2; private int _x2Pos; private double _x2Sum; private long _count; private bool _full;
            public Equalizer(int n, float fc, float mu)
            {
                _n = n; _mu = mu;
                var h = FirKaiser(n, fc, 40f);
                _h0 = new Complex[n]; _w = new Complex[n]; _buf = new Complex[n]; _x2 = new float[n];
                for (var i = 0; i < n; i++) _h0[i] = Complex.Conjugate(new Complex(h[n - i - 1] * 2 * fc, 0));
                Reset();
            }
            public void Reset()
            {
                Array.Copy(_h0, _w, _n); Array.Clear(_buf); Array.Clear(_x2); _bufPos = 0; _x2Pos = 0; _x2Sum = 0; _count = 0; _full = false;
            }
            public void Push(Complex x)
            {
                _buf[_bufPos] = x; _bufPos = (_bufPos + 1) % _n;            // _bufPos: oldest
                var x2n = (float)(x.Real * x.Real + x.Imaginary * x.Imaginary);
                var oldest = _x2[_x2Pos];                                    // pushed _n samples ago
                _x2[_x2Pos] = x2n; _x2Pos = (_x2Pos + 1) % _n;
                _x2Sum = _x2Sum + x2n - oldest;
                _count++;
            }
            public Complex Execute()
            {
                Complex y = 0; var idx = _bufPos;
                for (var i = 0; i < _n; i++) { y += Complex.Conjugate(_w[i]) * _buf[idx]; if (++idx == _n) idx = 0; }
                return y;
            }
            public void Step(float d, Complex dHat)
            {
                if (!_full) { if (_count < _n) return; _full = true; }
                var alpha = d - dHat;
                if (_x2Sum > 0)
                {
                    var idx = _bufPos; var ca = Complex.Conjugate(alpha) * (_mu / _x2Sum);
                    for (var i = 0; i < _n; i++) { _w[i] += ca * _buf[idx]; if (++idx == _n) idx = 0; }
                }
            }
        }
    }
}
