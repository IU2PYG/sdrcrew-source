using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;

namespace SDRCrew.Web.Services.Modes
{
    // MT63: 64 carriers with differential BPSK, every character is a 64-point Walsh code spread over all carriers and interleaved over 32 or 64 symbols.
    // Port of the modem of Pawel Jalocha SP9VRC (1999-2004, GPL-3) as carried in fldigi (mt63base.cxx, dsp.cxx, with W1HKJ's variable centre frequency).
    // The algorithm and the constants are the original ones; only the C++ plumbing (buffers, pointers) is rewritten.

    internal struct Cx { public double Re, Im; public Cx(double re, double im) { Re = re; Im = im; } }

    internal sealed record Mt63Params(string Id, string Name, int Modem, int Bandwidth, bool LongInterleave)
    {
        public const int Rate = 8000;
        public static readonly Mt63Params[] All =
        {
            new("mt63-500s", "MT63 500S", 53, 500, false), new("mt63-500l", "MT63 500L", 54, 500, true),
            new("mt63-1000s", "MT63 1000S", 55, 1000, false), new("mt63-1000l", "MT63 1000L", 56, 1000, true),
            new("mt63-2000s", "MT63 2000S", 57, 2000, false), new("mt63-2000l", "MT63 2000L", 58, 2000, true),
        };
        public static Mt63Params? Find(string id) => All.FirstOrDefault(m => m.Id == id);
    }

    /// <summary>Radix-2 FFT of the original (decimation in time, input scrambled by the caller, twiddles e^{+j...} used conjugated).</summary>
    internal sealed class Mt63Fft
    {
        public int Size; public int[] BitRev = Array.Empty<int>(); public Cx[] Twiddle = Array.Empty<Cx>();

        public void Preset(int size)
        {
            Size = size; BitRev = new int[size]; Twiddle = new Cx[size];
            for (var idx = 0; idx < size; idx++) { var ph = 2 * Math.PI * idx / size; Twiddle[idx] = new Cx(Math.Cos(ph), Math.Sin(ph)); }
            for (var idx = 0; idx < size; idx++)
            {
                var ridx = 0;
                for (int mask = size / 2, rmask = 1; mask != 0; mask >>= 1, rmask <<= 1) if ((idx & mask) != 0) ridx |= rmask;
                BitRev[idx] = ridx;
            }
        }

        public void CoreProc(Cx[] x, int off = 0)
        {
            var half = Size / 2;
            for (var bf = 0; bf < Size; bf += 2)
            {
                var a = x[off + bf]; var b = x[off + bf + 1];
                x[off + bf + 1] = new Cx(a.Re - b.Re, a.Im - b.Im);
                x[off + bf] = new Cx(a.Re + b.Re, a.Im + b.Im);
            }
            for (int groups = half / 2, ghs = 2; groups != 0; groups >>= 1, ghs <<= 1)
                for (int group = 0, bf = 0; group < groups; group++, bf += ghs)
                    for (var tw = 0; tw < half; tw += groups, bf++)
                    {
                        ref var x0 = ref x[off + bf]; ref var x1 = ref x[off + bf + ghs]; var w = Twiddle[tw];
                        var wr = x1.Re * w.Re + x1.Im * w.Im; var wi = -x1.Re * w.Im + x1.Im * w.Re;
                        x1.Re = x0.Re - wr; x1.Im = x0.Im - wi; x0.Re += wr; x0.Im += wi;
                    }
        }
    }

    internal static class Mt63Dsp
    {
        public static double Blackman3(double ph) => 0.35875 + 0.48829 * Math.Cos(ph) + 0.14128 * Math.Cos(2 * ph) + 0.01168 * Math.Cos(3 * ph);

        public static void WinFirI(double low, double upp, double[] shape, int len)
        {
            for (var i = 0; i < len; i++)
            {
                var time = i + 1.0 - (double)len / 2; var ph = 2 * Math.PI * time / len;
                var s = time == 0 ? upp - low : (Math.Sin(upp * time) - Math.Sin(low * time)) / time;
                shape[i] = s * Blackman3(ph) / Math.PI;
            }
        }

        public static void WinFirQ(double low, double upp, double[] shape, int len)
        {
            for (var i = 0; i < len; i++)
            {
                var time = i + 1.0 - (double)len / 2; var ph = 2 * Math.PI * time / len;
                var s = time == 0 ? 0.0 : (-Math.Cos(upp * time) + Math.Cos(low * time)) / time;
                shape[i] = -s * Blackman3(ph) / Math.PI;
            }
        }

        public static void WalshTrans(double[] d, int len)
        {
            for (var step = 1; step < len; step *= 2)
                for (var ptr = 0; ptr < len; ptr += 2 * step)
                    for (var p2 = ptr; p2 - ptr < step; p2++) { var b1 = d[p2]; var b2 = d[p2 + step]; d[p2] = b1 + b2; d[p2 + step] = b2 - b1; }
        }

        public static void WalshInvTrans(double[] d, int len)
        {
            for (var step = len / 2; step != 0; step /= 2)
                for (var ptr = 0; ptr < len; ptr += 2 * step)
                    for (var p2 = ptr; p2 - ptr < step; p2++) { var b1 = d[p2]; var b2 = d[p2 + step]; d[p2] = b1 - b2; d[p2 + step] = b1 + b2; }
        }

        /// <summary>Two-element IIR low pass of the original: Mid and Out.</summary>
        public static void LowPass2(double inp, ref double mid, ref double outp, double w1, double w2, double w5)
        {
            var sum = mid + outp; var diff = mid - outp;
            mid += w2 * inp - w1 * sum; outp += w5 * diff;
        }

        public static void LowPass2(Cx inp, ref Cx mid, ref Cx outp, double w1, double w2, double w5)
        {
            var sum = mid.Re + outp.Re; var diff = mid.Re - outp.Re; mid.Re += w2 * inp.Re - w1 * sum; outp.Re += w5 * diff;
            sum = mid.Im + outp.Im; diff = mid.Im - outp.Im; mid.Im += w2 * inp.Im - w1 * sum; outp.Im += w5 * diff;
        }

        public static double Power(Cx x) => x.Re * x.Re + x.Im * x.Im;
        public static double Ampl(Cx x) => Math.Sqrt(x.Re * x.Re + x.Im * x.Im);
        public static double Phase(Cx x) => Math.Atan2(x.Im, x.Re);

        /// <summary>"Selective" average fit of the original, scalar version.</summary>
        public static void SelFitAver(double[] data, int len, double selThres, int loops, out double aver, out double rms)
        {
            double sum = 0, errSum = 0;
            for (var i = 0; i < len; i++) { sum += data[i]; errSum += data[i] * data[i]; }
            var lev = sum / len; errSum /= len; errSum -= lev * lev;
            for (var loop = 0; loop < loops; loop++)
            {
                var thres = selThres * selThres * errSum; errSum = 0; sum = 0; var incl = 0;
                for (var i = 0; i < len; i++) { var diff = (data[i] - lev) * (data[i] - lev); if (diff <= thres) { sum += data[i]; errSum += diff; incl++; } }
                if (incl == 0) break; sum /= incl; var dLev = sum - lev; errSum /= incl; errSum -= dLev * dLev; lev += dLev; errSum = Math.Abs(errSum);
            }
            aver = lev; rms = Math.Sqrt(errSum);
        }

        /// <summary>The same for complex data.</summary>
        public static void SelFitAver(Cx[] data, int len, double selThres, int loops, out Cx aver, out double rms)
        {
            double sr = 0, si = 0, errSum = 0;
            for (var i = 0; i < len; i++) { sr += data[i].Re; si += data[i].Im; errSum += Power(data[i]); }
            var lev = new Cx(sr / len, si / len); errSum /= len; errSum -= Power(lev);
            for (var loop = 0; loop < loops; loop++)
            {
                var thres = 0.5 * selThres * selThres * errSum; errSum = 0; sr = si = 0; var incl = 0;
                for (var i = 0; i < len; i++)
                {
                    var dr = data[i].Re - lev.Re; var di = data[i].Im - lev.Im; var diff = dr * dr + di * di;
                    if (diff <= thres) { sr += data[i].Re; si += data[i].Im; errSum += diff; incl++; }
                }
                if (incl == 0) break; sr /= incl; si /= incl; var dl = new Cx(sr - lev.Re, si - lev.Im);
                errSum /= incl; errSum -= Power(dl); errSum = Math.Abs(errSum); lev.Re += dl.Re; lev.Im += dl.Im;
            }
            aver = lev; rms = Math.Sqrt(errSum);
        }
    }

    /// <summary>Character encoder and block interleaver (transmit side).</summary>
    internal sealed class Mt63Encoder
    {
        private int _carriers, _intlvLen, _intlvSize, _intlvPtr; private byte[] _pipe = Array.Empty<byte>(); private int[] _patt = Array.Empty<int>();
        private double[] _walsh = Array.Empty<double>(); private int _codeMask;
        public byte[] Output = Array.Empty<byte>();

        public void Preset(int carriers, int intlv, int[] pattern, bool preFill, Random rnd)
        {
            _carriers = carriers; _intlvLen = intlv; _intlvSize = intlv * carriers;
            _pipe = new byte[_intlvSize]; if (preFill) for (var i = 0; i < _intlvSize; i++) _pipe[i] = (byte)(rnd.Next() & 1);
            _patt = new int[carriers]; _intlvPtr = 0; _walsh = new double[carriers]; Output = new byte[carriers]; _codeMask = 2 * carriers - 1;
            for (int p = 0, i = 0; i < carriers; i++) { _patt[i] = p * carriers; p += pattern[i]; if (p >= intlv) p -= intlv; }
        }

        public void Process(int code)
        {
            code &= _codeMask; Array.Clear(_walsh);
            if (code < _carriers) _walsh[code] = 1.0; else _walsh[code - _carriers] = -1.0;
            Mt63Dsp.WalshInvTrans(_walsh, _carriers);
            for (var i = 0; i < _carriers; i++) _pipe[_intlvPtr + i] = (byte)(_walsh[i] < 0.0 ? 1 : 0);
            for (var i = 0; i < _carriers; i++) { var k = _intlvPtr + _patt[i]; if (k >= _intlvSize) k -= _intlvSize; Output[i] = _pipe[k + i]; }
            _intlvPtr += _carriers; if (_intlvPtr >= _intlvSize) _intlvPtr -= _intlvSize;
        }
    }

    /// <summary>Deinterleaver and Walsh decoder (receive side): scans 2*margin+1 carrier offsets in parallel and keeps the one with the best signal-to-noise.</summary>
    internal sealed class Mt63Decoder
    {
        private int _carriers, _scanLen, _scanSize, _intlvSize, _intlvPtr, _decodeLen, _decodeSize, _decodePtr;
        private double _w1, _w2, _w5; private double[] _pipe = Array.Empty<double>(), _walsh = Array.Empty<double>(), _snrMid = Array.Empty<double>(), _snrOut = Array.Empty<double>();
        private int[] _patt = Array.Empty<int>(); private byte[] _decodePipe = Array.Empty<byte>();
        public byte Output; public double SignalToNoise; public int CarrOfs;

        public void Preset(int carriers, int intlv, int[] pattern, int margin, int integ)
        {
            _carriers = carriers; _scanLen = 2 * margin + 1; _scanSize = carriers + 2 * margin;
            _w1 = 1.0 / integ; _w2 = 2.0 / integ; _w5 = 5.0 / integ;
            _decodeLen = integ / 2; _decodeSize = _decodeLen * _scanLen; _decodePipe = new byte[_decodeSize]; _decodePtr = 0;
            _patt = new int[carriers];
            for (int p = 0, i = 0; i < carriers; i++) { _patt[i] = p * _scanSize; p += pattern[i]; if (p >= intlv) p -= intlv; }
            _intlvSize = (intlv + 1) * _scanSize; _pipe = new double[_intlvSize]; _intlvPtr = 0;
            _walsh = new double[carriers]; _snrMid = new double[_scanLen]; _snrOut = new double[_scanLen];
            SignalToNoise = 0; CarrOfs = 0;
        }

        public void Process(double[] data)
        {
            Array.Copy(data, 0, _pipe, _intlvPtr, _scanSize);
            for (var s = 0; s < _scanLen; s++)
            {
                for (var i = 0; i < _carriers; i++)
                {
                    var k = _intlvPtr - _scanSize - _patt[i]; if (k < 0) k += _intlvSize;
                    if ((s & 1) != 0 && (i & 1) != 0) { k += _scanSize; if (k >= _intlvSize) k -= _intlvSize; }
                    _walsh[i] = _pipe[k + s + i];
                }
                Mt63Dsp.WalshTrans(_walsh, _carriers);
                double min = _walsh[0], max = _walsh[0]; int minPos = 0, maxPos = 0;
                for (var i = 1; i < _carriers; i++) { if (_walsh[i] < min) { min = _walsh[i]; minPos = i; } if (_walsh[i] > max) { max = _walsh[i]; maxPos = i; } }
                int code; double sig;
                if (Math.Abs(max) > Math.Abs(min)) { code = maxPos + _carriers; sig = Math.Abs(max); _walsh[maxPos] = 0.0; }
                else { code = minPos; sig = Math.Abs(min); _walsh[minPos] = 0.0; }
                double pw = 0; for (var i = 0; i < _carriers; i++) pw += _walsh[i] * _walsh[i];
                var noise = Math.Sqrt(pw / _carriers); var snr = noise > 0.0 ? sig / noise : 0.0;
                Mt63Dsp.LowPass2(snr, ref _snrMid[s], ref _snrOut[s], _w1, _w2, _w5);
                _decodePipe[_decodePtr + s] = (byte)code;
            }
            _intlvPtr += _scanSize; if (_intlvPtr >= _intlvSize) _intlvPtr = 0;
            _decodePtr += _scanLen; if (_decodePtr >= _decodeSize) _decodePtr = 0;
            var best = _snrOut[0]; var bestPos = 0;
            for (var i = 1; i < _scanLen; i++) if (_snrOut[i] > best) { best = _snrOut[i]; bestPos = i; }
            Output = _decodePipe[_decodePtr + bestPos]; SignalToNoise = best; CarrOfs = bestPos - (_scanLen - 1) / 2;
        }
    }

    /// <summary>Transmitter: one SendChar call produces the audio of one symbol (0.1 s in the 1000 Hz mode) at 8000 Hz.</summary>
    internal sealed class Mt63Tx
    {
        private const int DataCarriers = 64, WindowLen = Mt63Tables.SymbolLen, SymbolSepar = Mt63Tables.SymbolSepar, DataCarrSepar = Mt63Tables.DataCarrSepar;
        private readonly Mt63Fft _fft = new(); private readonly Mt63Encoder _enc = new(); private readonly Random _rnd = new(63);
        private int _firstDataCarr, _aliasLen, _decimate; private double _txAmpl; private int[] _txVect = new int[DataCarriers], _phaseCorr = new int[DataCarriers];
        private Cx[] _windowBuff = new Cx[2 * WindowLen]; private Cx[] _ovBuff = new Cx[WindowLen]; private Cx[] _ovOut = new Cx[SymbolSepar];
        private double[] _combTap = Array.Empty<double>(), _shapeI = Array.Empty<double>(), _shapeQ = Array.Empty<double>(); private int _combPtr;
        public int DataInterleave; public double[] Output = Array.Empty<double>();

        public void Preset(double freq, int bandwidth, bool longInterleave)
        {
            var hbw = 1.5 * bandwidth / 2; var low = Math.Max(100, freq - hbw); var high = Math.Min(4000, freq + hbw);
            low *= Math.PI / 4000; high *= Math.PI / 4000;
            var mask = WindowLen - 1; _fft.Preset(WindowLen);
            switch (bandwidth)
            {
                case 500: _firstDataCarr = (int)Math.Floor((freq - bandwidth / 2.0) * 256 / 500 + .5); _aliasLen = 128; _decimate = 8; break;
                case 1000: _firstDataCarr = (int)Math.Floor((freq - bandwidth / 2.0) * 128 / 500 + .5); _aliasLen = 64; _decimate = 4; break;
                case 2000: _firstDataCarr = (int)Math.Floor((freq - bandwidth / 2.0) * 64 / 500 + .5); _aliasLen = 64; _decimate = 2; break;
                default: throw new ArgumentException("bandwidth");
            }
            _txAmpl = 4.0 / DataCarriers;
            DataInterleave = longInterleave ? 64 : 32;
            _enc.Preset(DataCarriers, DataInterleave, longInterleave ? Mt63Tables.LongIntlv : Mt63Tables.ShortIntlv, true, _rnd);
            Array.Clear(_ovBuff);
            _shapeI = new double[_aliasLen]; _shapeQ = new double[_aliasLen]; _combTap = new double[_aliasLen]; _combPtr = 0;
            Mt63Dsp.WinFirI(low, high, _shapeI, _aliasLen); Mt63Dsp.WinFirQ(low, high, _shapeQ, _aliasLen);
            for (int step = 0, incr = 1, p = 0, i = 0; i < DataCarriers; i++) { _txVect[i] = p; step += incr; p = (p + step) & mask; }
            var inc = (SymbolSepar * DataCarrSepar) & mask;
            for (int p = (SymbolSepar * _firstDataCarr) & mask, i = 0; i < DataCarriers; i++) { _phaseCorr[i] = p; p = (p + inc) & mask; }
        }

        public void SendChar(int ch)
        {
            _enc.Process(ch); var mask = WindowLen - 1; var flip = WindowLen / 2;
            for (var i = 0; i < DataCarriers; i++) _txVect[i] = (_txVect[i] + _phaseCorr[i] + (_enc.Output[i] != 0 ? 0 : flip)) & mask;
            ProcessTxVect();
        }

        public void SendJam()
        {
            var mask = WindowLen - 1; var left = WindowLen / 4; var right = 3 * (WindowLen / 4);
            for (var i = 0; i < DataCarriers; i++) _txVect[i] = (_txVect[i] + _phaseCorr[i] + ((_rnd.Next() & 0x100) != 0 ? left : right)) & mask;
            ProcessTxVect();
        }

        private void ProcessTxVect()
        {
            var mask = WindowLen - 1; Array.Clear(_windowBuff);
            for (int i = 0, c = _firstDataCarr; i < DataCarriers; i++, c += DataCarrSepar)
            {
                var r = _fft.BitRev[c & mask] + WindowLen * (i & 1); var tw = _fft.Twiddle[_txVect[i]];
                _windowBuff[r] = new Cx(_txAmpl * tw.Re, -_txAmpl * tw.Im);
            }
            _fft.CoreProc(_windowBuff, 0); _fft.CoreProc(_windowBuff, WindowLen);
            for (var i = 0; i < 2 * WindowLen; i++) _windowBuff[i].Im = -_windowBuff[i].Im;
            // overlapping window: two halves of SymbolSepar/2 samples
            var dist = SymbolSepar / 2; var o = 0;
            for (var half = 0; half < 2; half++)
            {
                var inp = half * WindowLen;
                for (var i = 0; i < dist; i++) { var w = Mt63Tables.SymbolShape[i]; _ovOut[o + i] = new Cx(_ovBuff[i].Re + _windowBuff[inp + i].Re * w, _ovBuff[i].Im + _windowBuff[inp + i].Im * w); }
                for (var i = dist; i < WindowLen - dist; i++) { var w = Mt63Tables.SymbolShape[i]; _ovBuff[i - dist] = new Cx(_ovBuff[i].Re + _windowBuff[inp + i].Re * w, _ovBuff[i].Im + _windowBuff[inp + i].Im * w); }
                for (var i = WindowLen - dist; i < WindowLen; i++) { var w = Mt63Tables.SymbolShape[i]; _ovBuff[i - dist] = new Cx(_windowBuff[inp + i].Re * w, _windowBuff[inp + i].Im * w); }
                o += dist;
            }
            // I/Q back to a real signal, interpolated
            if (Output.Length != SymbolSepar * _decimate) Output = new double[SymbolSepar * _decimate];
            var len = _aliasLen; var oi = 0;
            for (var i = 0; i < SymbolSepar; i++)
            {
                double I = _ovOut[i].Re, Q = _ovOut[i].Im; int r = 0, t;
                for (t = _combPtr; t < len; t++, r++) _combTap[t] += I * _shapeI[r] + Q * _shapeQ[r];
                for (t = 0; t < _combPtr; t++, r++) _combTap[t] += I * _shapeI[r] + Q * _shapeQ[r];
                var left = len - _combPtr;
                if (left < _decimate)
                {
                    for (r = 0; r < left; r++) { Output[oi++] = _combTap[_combPtr]; _combTap[_combPtr++] = 0.0; }
                    _combPtr = 0;
                    for (; r < _decimate; r++) { Output[oi++] = _combTap[_combPtr]; _combTap[_combPtr++] = 0.0; }
                }
                else for (r = 0; r < _decimate; r++) { Output[oi++] = _combTap[_combPtr]; _combTap[_combPtr++] = 0.0; }
            }
        }

        /// <summary>The audio of a whole transmission: the interleaver is filled with nulls, the text follows, nulls flush it, a burst of jam symbols ends it.</summary>
        public static short[] Generate(Mt63Params p, string text, double centerHz, int idleSymbols = 0, int lead = 0, int tail = 0, double peak = 12000)
        {
            var tx = new Mt63Tx(); tx.Preset(centerHz, p.Bandwidth, p.LongInterleave);
            var all = new List<double>(); all.AddRange(new double[lead]);
            void Send(int c) { tx.SendChar(c); all.AddRange(tx.Output); }
            for (var i = 0; i < tx.DataInterleave; i++) Send(0);
            foreach (var ch in text) Send(ch & 0x7F);
            for (var i = 0; i < idleSymbols; i++) Send(0);
            for (var i = 0; i < tx.DataInterleave + 4; i++) Send(0);
            tx.SendJam(); all.AddRange(tx.Output);
            all.AddRange(new double[tail]);
            var max = all.Max(Math.Abs); if (max <= 0) max = 1;
            return all.Select(v => (short)Math.Round(v / max * peak)).ToArray();
        }
    }

    /// <summary>Receiver: filters and decimates the audio to a complex stream, tracks symbol time and frequency over 16 or 32 symbols, then decodes with the FEC scan.</summary>
    internal sealed class Mt63Rx
    {
        private const int WindowLen = Mt63Tables.SymbolLen, WindowMask = WindowLen - 1, SymbolSepar = Mt63Tables.SymbolSepar, DataCarrSepar = Mt63Tables.DataCarrSepar;
        private const int DataCarriers = 64, SymbolDiv = 4, ScanMargin = 8, DataScanMargin = 8;
        private readonly Mt63Fft _fft = new(); private readonly Mt63Decoder _decoder = new();
        // input filter
        private int _aliasLen, _decimate; private double[] _shapeI = Array.Empty<double>(), _shapeQ = Array.Empty<double>(); private double[] _tap = Array.Empty<double>(); private int _tapLen;
        // processing line
        private Cx[] _line = Array.Empty<Cx>(); private int _lineSize, _lineDataLen, _lineDelay, _inpPtr, _inpLen;
        private int _procDelay, _syncProcPtr, _dataProcPtr, _integLen, _syncStep, _firstDataCarr, _scanFirst, _scanLen, _dataInterleave;
        private Cx[] _fftBuff = new Cx[WindowLen], _fftBuff2 = new Cx[WindowLen];
        private Cx[][] _syncPipe = new Cx[SymbolDiv][], _correlMid = new Cx[SymbolDiv][], _correlOut = new Cx[SymbolDiv][], _correlNorm = new Cx[SymbolDiv][], _correlAver = new Cx[SymbolDiv][];
        private Cx[] _syncPhCorr = Array.Empty<Cx>(); private double[] _powerMid = Array.Empty<double>(), _powerOut = Array.Empty<double>();
        private double _w1, _w2, _w5, _w1p, _w2p, _w5p; private int _syncPtr, _symbPtr, _fitLen; private Cx[] _symbFit = Array.Empty<Cx>(); private int _symbFitPos;
        private double[] _freqPipe = Array.Empty<double>(); private Cx[] _symbPipe = Array.Empty<Cx>(); private int _trackPipeLen, _trackPipePtr; private double _averFreq; private Cx _averSymb;
        private double _syncLockThres, _syncHoldThres; private int _syncLocked; private double _syncSymbConf, _syncFreqOfs, _syncFreqDev, _syncSymbShift;
        // data decoder
        private int _dataScanLen, _dataScanFirst, _dataPipeLen, _dataPipePtr; private Cx[] _refDataSlice = Array.Empty<Cx>(), _dataVect = Array.Empty<Cx>(); private Cx[][] _dataPipe = Array.Empty<Cx[]>();
        private double[] _dataPwrMid = Array.Empty<double>(), _dataPwrOut = Array.Empty<double>(), _dataPhase = Array.Empty<double>(); private double _dW1, _dW2, _dW5;
        public readonly List<byte> Output = new();

        public bool Locked => _syncLocked != 0;
        public double FecSnr => _decoder.SignalToNoise;
        public double SyncConfidence => Math.Min(1.0, _syncSymbConf);
        public double TotalFreqOffset => (_syncFreqOfs + DataCarrSepar * _decoder.CarrOfs) * (8000.0 / _decimate) / WindowLen;

        private static Cx[] Arr(int n) => new Cx[n];

        public void Preset(double freq, int bandwidth, bool longInterleave, int integ)
        {
            var hbw = 1.5 * bandwidth / 2; var low = Math.Max(100, freq - hbw); var high = Math.Min(4000, freq + hbw);
            low *= Math.PI / 4000; high *= Math.PI / 4000;
            switch (bandwidth)
            {
                case 500: _firstDataCarr = (int)Math.Floor((freq - bandwidth / 2.0) * 256 / 500 + .5); _aliasLen = 128; _decimate = 8; break;
                case 1000: _firstDataCarr = (int)Math.Floor((freq - bandwidth / 2.0) * 128 / 500 + .5); _aliasLen = 64; _decimate = 4; break;
                case 2000: _firstDataCarr = (int)Math.Floor((freq - bandwidth / 2.0) * 64 / 500 + .5); _aliasLen = 64; _decimate = 2; break;
                default: throw new ArgumentException("bandwidth");
            }
            _integLen = integ; _syncStep = SymbolSepar / SymbolDiv; _procDelay = integ * SymbolSepar; _trackPipeLen = integ;
            _dataInterleave = longInterleave ? 64 : 32; var patt = longInterleave ? Mt63Tables.LongIntlv : Mt63Tables.ShortIntlv;
            _fft.Preset(WindowLen);
            _shapeI = new double[_aliasLen]; _shapeQ = new double[_aliasLen]; Mt63Dsp.WinFirI(low, high, _shapeI, _aliasLen); Mt63Dsp.WinFirQ(low, high, _shapeQ, _aliasLen);
            _tap = new double[_aliasLen + 4096]; _tapLen = _aliasLen;      // the filter starts with a line of zeros
            _lineDelay = _procDelay + WindowLen + SymbolSepar; _lineSize = 2 * _lineDelay + 4096; _line = new Cx[_lineSize]; _lineDataLen = _lineDelay; _inpPtr = _lineDataLen; _inpLen = 0;
            _syncProcPtr = 0;
            _scanFirst = _firstDataCarr - ScanMargin * DataCarrSepar; if (_scanFirst < 0) _scanFirst += WindowLen;
            _scanLen = (DataCarriers + 2 * ScanMargin) * DataCarrSepar;
            for (var s = 0; s < SymbolDiv; s++) { _syncPipe[s] = Arr(_scanLen); _correlMid[s] = Arr(_scanLen); _correlOut[s] = Arr(_scanLen); _correlNorm[s] = Arr(_scanLen); }
            _syncPtr = 0; _syncPhCorr = Arr(_scanLen);
            for (int c = (_scanFirst * SymbolSepar) & WindowMask, i = 0; i < _scanLen; i++)
            {
                var t = _fft.Twiddle[c]; _syncPhCorr[i] = new Cx(t.Re * t.Re - t.Im * t.Im, 2 * t.Re * t.Im); c = (c + SymbolSepar) & WindowMask;
            }
            _w1 = 1.0 / integ; _w2 = 2.0 / integ; _w5 = 5.0 / integ;
            _powerMid = new double[_scanLen]; _powerOut = new double[_scanLen];
            var ip = integ * SymbolDiv; _w1p = 1.0 / ip; _w2p = 2.0 / ip; _w5p = 5.0 / ip;
            _fitLen = 2 * ScanMargin * DataCarrSepar;
            for (var s = 0; s < SymbolDiv; s++) _correlAver[s] = Arr(_fitLen);
            _symbFit = Arr(_fitLen); _symbPipe = Arr(_trackPipeLen); _freqPipe = new double[_trackPipeLen]; _trackPipePtr = 0;
            _symbFitPos = ScanMargin * DataCarrSepar; _syncLocked = 0; _syncSymbConf = 0; _syncFreqOfs = 0; _syncFreqDev = 0; _symbPtr = 0; _syncSymbShift = 0; _averFreq = 0; _averSymb = default;
            _syncHoldThres = 1.5 * Math.Sqrt(1.0 / (integ * DataCarriers)); _syncLockThres = 1.5 * _syncHoldThres;
            _dataProcPtr = -_procDelay;
            _dataScanLen = DataCarriers + 2 * DataScanMargin; _dataScanFirst = _firstDataCarr - DataScanMargin * DataCarrSepar;
            _refDataSlice = Arr(_dataScanLen); _dataPipeLen = integ / 2; _dW1 = 1.0 / integ; _dW2 = 2.0 / integ; _dW5 = 5.0 / integ;
            _dataPipe = new Cx[_dataPipeLen][]; for (var i = 0; i < _dataPipeLen; i++) _dataPipe[i] = Arr(_dataScanLen);
            _dataPipePtr = 0; _dataPwrMid = new double[_dataScanLen]; _dataPwrOut = new double[_dataScanLen]; _dataVect = Arr(_dataScanLen); _dataPhase = new double[_dataScanLen];
            _decoder.Preset(DataCarriers, _dataInterleave, patt, DataScanMargin, integ);
            Output.Clear();
        }

        /// <summary>Feeds audio at 8000 Hz (full scale = 1.0); decoded characters are appended to Output.</summary>
        public void Process(double[] input, int len)
        {
            // quadrature split + decimation: the analytic signal of the band, one complex sample per Rate input samples
            if (_tapLen + len > _tap.Length) Array.Resize(ref _tap, _tapLen + len + 4096);
            Array.Copy(input, 0, _tap, _tapLen, len); _tapLen += len;
            var outCount = 0; var l = _tapLen - _aliasLen; var outBuf = new Cx[len / _decimate + 2]; int i0;
            for (i0 = 0; i0 < l; i0 += _decimate)
            {
                double sumI = 0, sumQ = 0;
                for (int s = i0, t = 0; t < _aliasLen; t++, s++) { sumI += _tap[s] * _shapeI[t]; sumQ += _tap[s] * _shapeQ[t]; }
                if (outCount == outBuf.Length) Array.Resize(ref outBuf, outCount * 2);
                outBuf[outCount++] = new Cx(sumI, sumQ);
            }
            _tapLen -= i0; Array.Copy(_tap, i0, _tap, 0, _tapLen);
            // processing line
            if (_lineDataLen + outCount > _lineSize)
            {
                Array.Copy(_line, _lineDataLen - _lineDelay, _line, 0, _lineDelay); _lineDataLen = _lineDelay;
                if (_lineDataLen + outCount > _lineSize) { Array.Resize(ref _line, _lineDataLen + outCount + 4096); _lineSize = _line.Length; }
            }
            Array.Copy(outBuf, 0, _line, _lineDataLen, outCount); _inpPtr = _lineDataLen; _inpLen = outCount; _lineDataLen += outCount;
            while (_syncProcPtr + WindowLen < _inpLen)
            {
                SyncProcess(_inpPtr + _syncProcPtr);
                if (_syncPtr == _symbPtr)
                {
                    var s1 = _syncProcPtr - _procDelay + ((int)_syncSymbShift - _symbPtr * _syncStep); var s2 = s1 + SymbolSepar / 2;
                    DataProcess(_inpPtr + s1, _inpPtr + s2, _syncFreqOfs, s1 - _dataProcPtr);
                    _dataProcPtr = s1;
                }
                _syncProcPtr += _syncStep;
            }
            _syncProcPtr -= _inpLen; _dataProcPtr -= _inpLen;
        }

        private void DoCorrelSum(Cx[] c1, int o1, Cx[] c2, int o2, Cx[] aver, int oa)
        {
            var s = 2 * DataCarrSepar; var d = DataCarriers * DataCarrSepar; double sr = 0, si = 0;
            for (var i = 0; i < d; i += s) { sr += c1[o1 + i].Re; si += c1[o1 + i].Im; sr += c2[o2 + i].Re; si += c2[o2 + i].Im; }
            aver[oa] = new Cx(sr / DataCarriers, si / DataCarriers);
            for (var i = 0; i < _fitLen - s;)
            {
                sr -= c1[o1 + i].Re; si -= c1[o1 + i].Im; sr -= c2[o2 + i].Re; si -= c2[o2 + i].Im;
                sr += c1[o1 + i + d].Re; si -= c1[o1 + i + d].Im; sr += c2[o2 + i + d].Re; si -= c2[o2 + i + d].Im;
                i += s; aver[oa + i] = new Cx(sr / DataCarriers, si / DataCarriers);
            }
        }

        private static double ScalProd(double ia, double qa, Cx b) => ia * b.Re + qa * b.Im;

        private void SyncProcess(int off)
        {
            _syncPtr = (_syncPtr + 1) & (SymbolDiv - 1);
            for (var i = 0; i < WindowLen; i++) { var r = _fft.BitRev[i]; var w = Mt63Tables.SymbolShape[i]; _fftBuff[r] = new Cx(_line[off + i].Re * w, _line[off + i].Im * w); }
            _fft.CoreProc(_fftBuff);
            var prev = _syncPipe[_syncPtr];
            for (var i = 0; i < _scanLen; i++)
            {
                var k = (_scanFirst + i) & WindowMask; double I = _fftBuff[k].Re, Q = _fftBuff[k].Im; var P = I * I + Q * Q; var A = Math.Sqrt(P); double dI, dQ;
                if (P > 0.0) { dI = (I * I - Q * Q) / A; dQ = (2 * I * Q) / A; } else dI = dQ = 0.0;
                Mt63Dsp.LowPass2(P, ref _powerMid[i], ref _powerOut[i], _w1p, _w2p, _w5p);
                var pI = prev[i].Re * _syncPhCorr[i].Re - prev[i].Im * _syncPhCorr[i].Im;
                var pQ = prev[i].Re * _syncPhCorr[i].Im + prev[i].Im * _syncPhCorr[i].Re;
                var correl = new Cx(dQ * pQ + dI * pI, dQ * pI - dI * pQ);
                Mt63Dsp.LowPass2(correl, ref _correlMid[_syncPtr][i], ref _correlOut[_syncPtr][i], _w1, _w2, _w5);
                prev[i] = new Cx(dI, dQ);
            }
            if (_syncPtr != (_symbPtr ^ 2)) return;
            for (var s = 0; s < SymbolDiv; s++)
                for (var i = 0; i < _scanLen; i++)
                    _correlNorm[s][i] = _powerOut[i] > 0.0 ? new Cx(_correlOut[s][i].Re / _powerOut[i], _correlOut[s][i].Im / _powerOut[i]) : default;
            for (var s = 0; s < SymbolDiv; s++)
            {
                var s2 = (s + SymbolDiv / 2) & (SymbolDiv - 1);
                for (var k = 0; k < 2 * DataCarrSepar; k++) DoCorrelSum(_correlNorm[s], k, _correlNorm[s2], k + DataCarrSepar, _correlAver[s], k);
            }
            for (var i = 0; i < _fitLen; i++)
                _symbFit[i] = new Cx(Mt63Dsp.Ampl(_correlAver[0][i]) - Mt63Dsp.Ampl(_correlAver[2][i]), Mt63Dsp.Ampl(_correlAver[1][i]) - Mt63Dsp.Ampl(_correlAver[3][i]));
            // strongest point of the fit
            double maxP = Mt63Dsp.Power(_symbFit[2]); var j = 0;
            for (var i = 1; i < _fitLen - 4; i++) { var pw = Mt63Dsp.Power(_symbFit[2 + i]); if (pw > maxP) { maxP = pw; j = i; } }
            j += 2;
            var kk = (j - _symbFitPos) / DataCarrSepar;
            if (kk > 1) j -= (kk - 1) * DataCarrSepar; else if (kk < -1) j -= (kk + 1) * DataCarrSepar;
            j = Math.Clamp(j, 2, _fitLen - 3);
            _symbFitPos = j;
            Cx symbTime; double symbConf, symbShift, freqOfs;
            if (maxP > 0.0)
            {
                symbConf = Mt63Dsp.Ampl(_symbFit[j]) + 0.5 * (Mt63Dsp.Ampl(_symbFit[j + 1]) + Mt63Dsp.Ampl(_symbFit[j - 1])); symbConf *= 0.5;
                var I = _symbFit[j].Re + 0.5 * (_symbFit[j - 1].Re + _symbFit[j + 1].Re); var Q = _symbFit[j].Im + 0.5 * (_symbFit[j - 1].Im + _symbFit[j + 1].Im);
                symbTime = new Cx(I, Q);
                symbShift = Mt63Dsp.Phase(symbTime) / (2 * Math.PI) * SymbolDiv; if (symbShift < 0) symbShift += SymbolDiv;
                var pI = ScalProd(I, Q, _symbFit[j]) + 0.7 * ScalProd(I, Q, _symbFit[j - 1]) + 0.7 * ScalProd(I, Q, _symbFit[j + 1]);
                var pQ = 0.7 * ScalProd(I, Q, _symbFit[j + 1]) - 0.7 * ScalProd(I, Q, _symbFit[j - 1]) + 0.5 * ScalProd(I, Q, _symbFit[j + 2]) - 0.5 * ScalProd(I, Q, _symbFit[j - 2]);
                freqOfs = j + Math.Atan2(pQ, pI) / (2.0 * Math.PI / 8);
                var i2 = Math.Clamp((int)Math.Floor(freqOfs + 0.5), 0, _fitLen - 1); var s = Math.Min(SymbolDiv - 1, (int)Math.Floor(symbShift)); var s2 = (s + 1) & (SymbolDiv - 1);
                var w0 = s + 1 - symbShift; var w1 = symbShift - s; var A = 0.5 * WindowLen / SymbolSepar;
                I = w0 * _correlAver[s][i2].Re + w1 * _correlAver[s2][i2].Re; Q = w0 * _correlAver[s][i2].Im + w1 * _correlAver[s2][i2].Im;
                var F0 = i2 + Math.Atan2(Q, I) / (2.0 * Math.PI) * A - freqOfs; var Fl = F0 - A; var Fu = F0 + A;
                if (Math.Abs(Fl) < Math.Abs(F0)) freqOfs += Math.Abs(Fu) < Math.Abs(Fl) ? Fu : Fl; else freqOfs += Math.Abs(Fu) < Math.Abs(F0) ? Fu : F0;
            }
            else { symbTime = default; symbConf = 0; symbShift = 0; freqOfs = 0; }
            double a, f0, fl, fu;
            if (_syncLocked != 0)
            {
                if (symbTime.Re * _averSymb.Re + symbTime.Im * _averSymb.Im < 0.0) { symbTime = new Cx(-symbTime.Re, -symbTime.Im); freqOfs -= DataCarrSepar; }
                a = 2 * DataCarrSepar; var k2 = (int)Math.Floor((freqOfs - _averFreq) / a + 0.5); freqOfs -= k2 * a;
                a = 0.5 * WindowLen / SymbolSepar; f0 = freqOfs - _averFreq; fl = f0 - a; fu = f0 + a;
                if (Math.Abs(fl) < Math.Abs(f0)) freqOfs += Math.Abs(fu) < Math.Abs(fl) ? a : -a; else freqOfs += Math.Abs(fu) < Math.Abs(f0) ? a : 0.0;
            }
            else
            {
                var sp = _symbPipe[_trackPipePtr];
                if (symbTime.Re * sp.Re + symbTime.Im * sp.Im < 0.0) { symbTime = new Cx(-symbTime.Re, -symbTime.Im); freqOfs -= DataCarrSepar; }
                a = 2 * DataCarrSepar; var k2 = (int)Math.Floor(freqOfs / a + 0.5); freqOfs -= k2 * a;
                f0 = freqOfs - _freqPipe[_trackPipePtr]; fl = f0 - a; fu = f0 + a;
                if (Math.Abs(fl) < Math.Abs(f0)) freqOfs += Math.Abs(fu) < Math.Abs(fl) ? a : -a; else freqOfs += Math.Abs(fu) < Math.Abs(f0) ? a : 0.0;
            }
            _trackPipePtr += 1; if (_trackPipePtr >= _trackPipeLen) _trackPipePtr -= _trackPipeLen;
            _symbPipe[_trackPipePtr] = symbTime; _freqPipe[_trackPipePtr] = freqOfs;
            Mt63Dsp.SelFitAver(_symbPipe, _trackPipeLen, 3.0, 4, out _averSymb, out _);
            Mt63Dsp.SelFitAver(_freqPipe, _trackPipeLen, 2.5, 4, out _averFreq, out var rms);
            _syncFreqDev = rms;
            symbConf = Mt63Dsp.Ampl(_averSymb); _syncSymbConf = symbConf; _syncFreqOfs = _averFreq;
            if (symbConf > 0.0)
            {
                symbShift = Mt63Dsp.Phase(_averSymb) / (2 * Math.PI) * SymbolSepar; if (symbShift < 0.0) symbShift += SymbolSepar;
                _symbPtr = (int)Math.Floor(Mt63Dsp.Phase(_averSymb) / (2 * Math.PI) * SymbolDiv); if (_symbPtr < 0) _symbPtr += SymbolDiv;
                _syncSymbShift = symbShift;
            }
            if (_syncLocked != 0) { if (_syncSymbConf < _syncHoldThres || _syncFreqDev > 0.250) _syncLocked = 0; }
            else if (_syncSymbConf > _syncLockThres && _syncFreqDev < 0.125) _syncLocked = 1;
            _syncSymbConf *= 0.5;
        }

        private void DataProcess(int evenOff, int oddOff, double freqOfs, int timeDist)
        {
            var p = -2 * Math.PI * freqOfs / WindowLen; double fr = Math.Cos(p), fi = Math.Sin(p); double pr = 1, pi = 0;
            for (var i = 0; i < WindowLen; i++)
            {
                var r = _fft.BitRev[i]; var w = Mt63Tables.SymbolShape[i]; var e = _line[evenOff + i]; var o = _line[oddOff + i];
                _fftBuff[r] = new Cx((e.Re * pr - e.Im * pi) * w, (e.Re * pi + e.Im * pr) * w);
                _fftBuff2[r] = new Cx((o.Re * pr - o.Im * pi) * w, (o.Re * pi + o.Im * pr) * w);
                var nr = pr * fr - pi * fi; var ni = pr * fi + pi * fr; pr = nr; pi = ni;
            }
            _fft.CoreProc(_fftBuff); _fft.CoreProc(_fftBuff2);
            var incr = (timeDist * DataCarrSepar) & WindowMask; var pp = (timeDist * _dataScanFirst) & WindowMask; var c = _dataScanFirst;
            for (var i = 0; i < _dataScanLen;)
            {
                for (var half = 0; half < 2; half++)
                {
                    var src = (half == 0 ? _fftBuff : _fftBuff2)[c & WindowMask]; var ph = _fft.Twiddle[pp]; var rf = _refDataSlice[i];
                    var dr = rf.Re * ph.Re - rf.Im * ph.Im; var di = rf.Re * ph.Im + rf.Im * ph.Re;      // reference times the phase correction
                    _dataVect[i] = new Cx(src.Re * dr + src.Im * di, src.Im * dr - src.Re * di);        // current times conj(reference)
                    Mt63Dsp.LowPass2(Mt63Dsp.Power(src), ref _dataPwrMid[i], ref _dataPwrOut[i], _dW1, _dW2, _dW5);
                    _refDataSlice[i++] = src; c = (c + DataCarrSepar) & WindowMask; pp = (pp + incr) & WindowMask;
                }
            }
            p = -timeDist * 2 * Math.PI * freqOfs / WindowLen; fr = Math.Cos(p); fi = Math.Sin(p);
            for (var i = 0; i < _dataScanLen; i++)
            {
                var d = _dataVect[i]; var ft = new Cx(d.Re * fr - d.Im * fi, d.Re * fi + d.Im * fr);
                _dataVect[i] = _dataPipe[_dataPipePtr][i]; _dataPipe[_dataPipePtr][i] = ft;
            }
            _dataPipePtr += 1; if (_dataPipePtr >= _dataPipeLen) _dataPipePtr = 0;
            for (var i = 0; i < _dataScanLen; i++)
                _dataPhase[i] = _dataPwrOut[i] > 0.0 ? Math.Clamp(_dataVect[i].Re / _dataPwrOut[i], -1.0, 1.0) : 0.0;
            _decoder.Process(_dataPhase);
            Output.Add(_decoder.Output);
        }
    }
}
