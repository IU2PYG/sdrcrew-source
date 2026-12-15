using System;
using System.Collections.Generic;
using System.Numerics;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// FUNcube-1 (AO-73) and the other satellites that use the same telemetry (UKube-1, JY1SAT, ...): 1200 baud differential BPSK carrying the
    /// AO-40 forward error correction. A frame is 256 bytes -&gt; two interleaved Reed-Solomon (160,128) codewords -&gt; the CCSDS pseudo-random
    /// sequence -&gt; convolutional code K=7 rate 1/2 (0x4F, then 0x6D inverted) -&gt; 65 rows x 79 columns block interleaver, each row preceded by one
    /// bit of a fixed 65-bit synchronisation vector: 5200 bits, one frame every 6000 symbol times (5 s). The parameters were found by correlating a
    /// rebuilt encoder with a real SatNOGS recording and confirmed by decoding 32 of its frames, all identical to those SatNOGS decoded.
    /// </summary>
    public static class FuncubeFec
    {
        public const int FrameBits = 5200, Rows = 65, Cols = 79, RowLen = 80;
        /// <summary>The sync vector in the differential domain (1 = symbol equal to the previous one), majority of 32 real frames.</summary>
        public const string SyncBits = "11111110000111011110010110010010000001000100110001011101011011000";
        public static readonly float[] Sync = BuildSync();
        private static readonly Ccsds.ReedSolomon Rs = new();
        private static float[] BuildSync() { var s = new float[Rows]; for (var i = 0; i < Rows; i++) s[i] = SyncBits[i] == '1' ? 1f : -1f; return s; }

        /// <summary>Correlation of the sync vector with the 5200 differential soft values starting at <paramref name="start"/>.</summary>
        public static float SyncScore(List<float> d, int start)
        {
            float c = 0; for (var r = 0; r < Rows; r++) c += Sync[r] * d[start + r * RowLen];
            return c;
        }

        /// <summary>Decodes one frame from 5200 soft differential values (positive = bit 1 once multiplied by <paramref name="sign"/>).</summary>
        public static bool TryDecode(IReadOnlyList<float> d, int start, int sign, out byte[] frame, out int corrected)
        {
            frame = Array.Empty<byte>(); corrected = 0;
            var soft = new float[2 * 2566];
            // deinterleave: data bit (c * 65 + r) sits at row r, column c + 1 (column 0 is the sync bit)
            for (var k = 0; k < 2 * 2566; k++)
            {
                int c = k / Rows, r = k % Rows;
                soft[k] = sign * d[start + r * RowLen + 1 + c];
            }
            // the shared decoder is built for 171/133 with the second branch inverted; FUNcube sends 0x4F first and inverts 0x6D, so swap the pair and flip both
            var fed = new float[soft.Length];
            for (var i = 0; i < soft.Length; i += 2) { fed[i] = -soft[i + 1]; fed[i + 1] = -soft[i]; }
            var bits = Ccsds.Conv.Decode(fed);
            var cw = new byte[320];
            for (var i = 0; i < 320; i++) { byte b = 0; for (var j = 0; j < 8; j++) b = (byte)((b << 1) | bits[i * 8 + j]); cw[i] = b; }
            Ccsds.Randomize(cw);
            frame = new byte[256]; corrected = 0;
            for (var blk = 0; blk < 2; blk++)
            {
                var full = new byte[255];
                for (var i = 0; i < 160; i++) full[95 + i] = cw[2 * i + blk];
                var n = Rs.Decode(full);
                if (n < 0) return false;
                corrected += n;
                for (var i = 0; i < 128; i++) frame[2 * i + blk] = full[95 + i];
            }
            return true;
        }
    }

    /// <summary>
    /// Receiver for the FUNcube telemetry from complex baseband: finds the carrier, tracks it with a Costas loop, recovers the symbol clock
    /// (Gardner), differentially decodes and looks for the sync vector; every candidate position is confirmed by the error correction itself.
    /// </summary>
    public sealed class FuncubeDecoder
    {
        private readonly double Baud;
        private readonly double _fs;
        private readonly int _decim;
        private readonly double _fd;              // sample rate after decimation
        private readonly Complex[] _fir;          // low-pass filter
        private readonly Complex[] _hist;
        private int _histPos;
        private double _nco, _ncoFreq;
        private int _decCount;
        // carrier loop
        private double _phase, _freq;             // rad, rad/sample at _fd
        private double _alpha = 0.04, _beta = 0.0008;
        // timing
        private readonly List<float> _iq = new();   // real part after the Costas loop (decimated)
        private double _mu;                         // fractional position of the next symbol centre, in samples of _iq
        private int _iqBase;                        // absolute index of _iq[0]
        private double _per;
        private float _lastSym;
        private double _tFreq;
        // symbols and sync
        private readonly List<float> _d = new();    // differential soft values
        private int _dBase;
        private float _prevSym; private bool _havePrev;
        private double _agc = 1e-3;
        private readonly float[] _corr = new float[5];
        private double _corrVar = 1;
        private int _nextCheck;
        public Action<byte[], int>? OnFrame;        // frame, corrected bytes
        public Action<string>? Log;
        public int Frames, Attempts, Symbols;

        /// <param name="sampleRate">rate of the complex baseband fed to <see cref="Push"/></param>
        /// <param name="carrierOffset">Hz of the carrier from the centre of that baseband (positive = above)</param>
        /// <param name="baud">symbol rate: 1200 for FUNcube, 400 for the QO-100 AO-40 beacon</param>
        public FuncubeDecoder(double sampleRate, double carrierOffset, double baud = 1200)
        {
            Baud = baud; _fs = sampleRate; _decim = Math.Max(1, (int)Math.Round(sampleRate / (Baud * 8))); _fd = sampleRate / _decim; _per = _fd / Baud;
            _ncoFreq = -2 * Math.PI * carrierOffset / sampleRate;
            // windowed-sinc low pass, 0.85 x the symbol rate (1000 Hz for FUNcube)
            var cut = 0.85 * baud; _alpha *= 8 / _per; _beta *= (8 / _per) * (8 / _per);
            var taps = Math.Max(31, (int)(sampleRate / cut * 4) | 1); var h = new double[taps]; double sum = 0;
            for (var i = 0; i < taps; i++)
            {
                var x = i - (taps - 1) / 2.0; var fc = cut / sampleRate;
                var s = x == 0 ? 2 * fc : Math.Sin(2 * Math.PI * fc * x) / (Math.PI * x);
                h[i] = s * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (taps - 1))); sum += h[i];
            }
            _fir = new Complex[taps]; for (var i = 0; i < taps; i++) _fir[i] = h[i] / sum;
            _hist = new Complex[taps];
            _mu = 0;
        }

        /// <summary>The receiver was retuned by <paramref name="hz"/> (positive = up): the carrier moves the other way in the baseband, so the loop is shifted at once instead of having to lock again.</summary>
        public void ShiftCarrier(double hz) { _freq -= 2 * Math.PI * hz / _fd; }

        public void Push(ReadOnlySpan<Complex> iq)
        {
            foreach (var s in iq)
            {
                _hist[_histPos] = s * Complex.FromPolarCoordinates(1, _nco); _nco += _ncoFreq; if (_nco > Math.PI) _nco -= 2 * Math.PI; else if (_nco < -Math.PI) _nco += 2 * Math.PI;
                _histPos = (_histPos + 1) % _hist.Length;
                if (++_decCount < _decim) continue; _decCount = 0;
                Complex acc = 0; var p = _histPos;
                for (var k = 0; k < _fir.Length; k++) { acc += _hist[p] * _fir[k]; if (++p == _hist.Length) p = 0; }
                OnBaseband(acc);
            }
        }

        // carrier acquisition: the square of a BPSK signal has a line at twice the carrier offset
        private const int AcqLen = 16384;
        private readonly List<Complex> _acq = new();
        private bool _acquired; private long _acqCount, _lastFrameAt;
        private double Acquire(IReadOnlyList<Complex> z, int n)
        {
            var re = new double[n]; var im = new double[n];
            for (var i = 0; i < n; i++) { var q = z[i] * z[i]; var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / n); re[i] = q.Real * w; im[i] = q.Imaginary * w; }
            Fft(re, im);
            var best = 0.0; var bi = 0; var lim = (int)(2 * 700 / _fd * n);        // +-700 Hz of carrier offset -> +-1400 Hz in the squared signal
            for (var k = -lim; k <= lim; k++) { var kk = (k + n) % n; var m = re[kk] * re[kk] + im[kk] * im[kk]; if (m > best) { best = m; bi = k; } }
            return bi * _fd / n / 2;
        }
        private static void Fft(double[] re, double[] im)
        {
            var n = re.Length;
            for (int i = 1, j = 0; i < n; i++) { var bit = n >> 1; for (; (j & bit) != 0; bit >>= 1) j ^= bit; j ^= bit; if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); } }
            for (var len = 2; len <= n; len <<= 1)
            {
                var ang = -2 * Math.PI / len; double wr = Math.Cos(ang), wi = Math.Sin(ang);
                for (var i = 0; i < n; i += len)
                {
                    double cr = 1, ci = 0;
                    for (var k = 0; k < len / 2; k++)
                    {
                        int a = i + k, b = i + k + len / 2; double tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - tr; im[b] = im[a] - ti; re[a] += tr; im[a] += ti;
                        var nr = cr * wr - ci * wi; ci = cr * wi + ci * wr; cr = nr;
                    }
                }
            }
        }

        private void OnBaseband(Complex z)
        {
            _acqCount++;
            if (!_acquired || _acqCount - _lastFrameAt > 40 * _fd)
            {
                _acq.Add(z);
                if (_acq.Count < AcqLen) { if (!_acquired) return; }
                else
                {
                    var first = !_acquired;
                    var f = Acquire(_acq, AcqLen); _freq = 2 * Math.PI * f / _fd; _acquired = true; _lastFrameAt = _acqCount; Log?.Invoke($"portante a {f:F1} Hz dal centro");
                    var held = _acq.ToArray(); _acq.Clear();
                    if (first) foreach (var h in held) Process(h); else Process(z);
                    return;
                }
                if (_acq.Count < AcqLen) { Process(z); return; }
            }
            Process(z);
        }

        private void Process(Complex z)
        {
            // Costas loop for BPSK
            var y = z * Complex.FromPolarCoordinates(1, -_phase);
            var e = Math.Sign(y.Real) * y.Imaginary / (Math.Abs(y.Real) + Math.Abs(y.Imaginary) + 1e-12);
            _freq += _beta * e; _phase += _freq + _alpha * e;
            if (_phase > Math.PI) _phase -= 2 * Math.PI; else if (_phase < -Math.PI) _phase += 2 * Math.PI;
            _iq.Add((float)y.Real);
            // symbol clock: _mu is the position of the next symbol centre
            while (_mu + 1 < _iq.Count - _iqBase - 1)
            {
                var c = (int)Math.Floor(_mu); var fr = (float)(_mu - c);
                float At(double pos) { var i = (int)Math.Floor(pos); var f = (float)(pos - i); return _iq[_iqBase + i] * (1 - f) + _iq[_iqBase + i + 1] * f; }
                if (_mu - _per < 0) { _mu += _per; continue; }
                // integrate-and-dump around the centre (a full symbol, 8 points)
                float acc = 0; for (var k = -4; k < 4; k++) { var pos = _mu + (k + 0.5) * _per / 8; if (pos < 0 || pos + 1 >= _iq.Count - _iqBase) { acc = float.NaN; break; } acc += At(pos); }
                if (float.IsNaN(acc)) break;
                var sym = acc / 8; var mid = At(_mu - _per / 2);
                // Gardner timing error
                var te = (sym - _lastSym) * mid; _lastSym = sym;
                var scale = _agc * _agc; te = (float)(te / (scale + 1e-18)); te = Math.Clamp(te, -1f, 1f);
                _tFreq -= 0.0005 * te; _tFreq = Math.Clamp(_tFreq, -0.01, 0.01);
                _mu += _per * (1 + _tFreq) - 0.02 * te;
                OnSymbol(sym);
            }
            // drop consumed samples
            var drop = (int)Math.Floor(_mu) - 16;
            if (drop > 4096) { _iq.RemoveRange(0, drop); _iqBase += 0; _mu -= drop; }
        }

        private void OnSymbol(float s)
        {
            Symbols++;
            _agc = 0.999 * _agc + 0.001 * Math.Abs(s);
            var n = s / (float)(_agc + 1e-12);
            if (_havePrev)
            {
                _d.Add(Math.Clamp(n * _prevSym, -4f, 4f));
                CheckSync();
            }
            _prevSym = n; _havePrev = true;
        }

        private void CheckSync()
        {
            var total = _dBase + _d.Count;
            // frame candidate start p; corr needs p..p+5199, plus two neighbours either side
            var p = total - FuncubeFec.FrameBits - 2;
            if (p < _dBase) return;
            var cur = FuncubeFec.SyncScore(_d, p - _dBase);
            Array.Copy(_corr, 1, _corr, 0, 4); _corr[4] = cur;
            _corrVar = 0.9995 * _corrVar + 0.0005 * cur * cur;
            var mid = _corr[2]; var thr = 3.2 * Math.Sqrt(_corrVar);
            if (Math.Abs(mid) > thr && Math.Abs(mid) >= Math.Abs(_corr[1]) && Math.Abs(mid) >= Math.Abs(_corr[3]) && Math.Abs(mid) >= Math.Abs(_corr[0]) && Math.Abs(mid) >= Math.Abs(_corr[4]) && p - 2 >= _nextCheck)
            {
                var start = p - 2;       // the middle value belongs to position p - 2
                Attempts++;
                var sign = mid > 0 ? 1 : -1;
                foreach (var dk in new[] { 0, 1, -1, 2, -2 })
                {
                    var st = start + dk;
                    if (st < _dBase || st + FuncubeFec.FrameBits > total) continue;
                    if (FuncubeFec.TryDecode(_d, st - _dBase, sign, out var frame, out var corr))
                    {
                        Frames++; _lastFrameAt = _acqCount; _nextCheck = st + FuncubeFec.FrameBits - 8; OnFrame?.Invoke(frame, corr); break;
                    }
                }

            }
            // keep memory bounded
            if (_d.Count > 4 * FuncubeFec.FrameBits) { var cut = _d.Count - 2 * FuncubeFec.FrameBits; _d.RemoveRange(0, cut); _dBase += cut; }
        }
    }
}

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>The FUNcube receiver for the dongle's raw 8-bit IQ: picks the channel at the tuned frequency (the Doppler is followed by retuning) and feeds <see cref="FuncubeDecoder"/>.</summary>
    public sealed class FuncubeIqReceiver
    {
        private readonly SDRCrew.Web.Services.Dsp.ChannelDownconverter _down;
        private readonly FuncubeDecoder _dec;
        private readonly float[] _re = new float[1024], _im = new float[1024];
        private readonly Complex[] _buf = new Complex[1024];
        public event Action<byte[], int>? FrameDecoded;
        public event Action<string>? Log;
        public int Frames => _dec.Frames;
        public int Symbols => _dec.Symbols;

        public FuncubeIqReceiver(int inputRate = 2_048_000)
        {
            _down = new SDRCrew.Web.Services.Dsp.ChannelDownconverter(inputRate, 0, boxcar: 32, firDecimation: 4, cutoffHz: 2000, taps: 255);
            _dec = new FuncubeDecoder(_down.OutputRate, 0) { };
            _dec.OnFrame = (f, c) => FrameDecoded?.Invoke(f, c);
            _dec.Log = s => Log?.Invoke(s);
        }

        public void ShiftCarrier(double hz) => _dec.ShiftCarrier(hz);

        public void ProcessIq(byte[] iq, int frames)
        {
            for (var off = 0; off < frames; off += 65536)
            {
                var chunk = Math.Min(65536, frames - off);
                var tmp = off == 0 && chunk == frames ? iq : Slice(iq, off, chunk);
                var n = _down.Process(tmp, chunk, _re, _im);
                for (var i = 0; i < n; i++) _buf[i] = new Complex(_re[i], _im[i]);
                _dec.Push(_buf.AsSpan(0, n));
            }
        }

        private static byte[] Slice(byte[] iq, int frameOffset, int frames)
        {
            var b = new byte[frames * 2];
            Buffer.BlockCopy(iq, frameOffset * 2, b, 0, b.Length);
            return b;
        }
    }
}
