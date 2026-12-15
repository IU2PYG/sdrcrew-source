using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>The parameters of one DominoEX / THOR speed: samples per symbol at the modem's own sampling rate, tone spacing multiplier, rate and where fldigi puts the first tone.</summary>
    internal sealed record IfkParams(string Id, string Name, int SymLen, int Doubled, int SampleRate, bool Thor, int InterleaveDepth = 10)
    {
        public const int NumTones = 18;
        public double Spacing => (double)SampleRate * Doubled / SymLen;
        public double Bandwidth => NumTones * Spacing;
        public bool K15 => Thor && InterleaveDepth >= 50;
        public double BaseFreq => Thor ? 1500.0 : 1000.0;
        public double FirstIf => Thor ? 2000.0 : 1500.0;

        public static readonly IfkParams[] All =
        {
            new("domino4", "DominoEX 4", 2048, 2, 8000, false), new("domino5", "DominoEX 5", 2048, 2, 11025, false), new("domino8", "DominoEX 8", 1024, 2, 8000, false),
            new("domino11", "DominoEX 11", 1024, 1, 11025, false), new("domino16", "DominoEX 16", 512, 1, 8000, false), new("domino22", "DominoEX 22", 512, 1, 11025, false),
            new("domino44", "DominoEX 44", 256, 2, 11025, false), new("domino88", "DominoEX 88", 128, 1, 11025, false),
            new("thor4", "THOR 4", 2048, 2, 8000, true), new("thor5", "THOR 5", 2048, 2, 11025, true), new("thor8", "THOR 8", 1024, 2, 8000, true),
            new("thor11", "THOR 11", 1024, 1, 11025, true), new("thor16", "THOR 16", 512, 1, 8000, true), new("thor22", "THOR 22", 512, 1, 11025, true),
            // the fast THOR modes: a rate 1/2 K=15 code and a 4x4x50 interleaver (fldigi's THOR25x4, THOR50x1, THOR50x2 and THOR100)
            new("thor25x4", "THOR 25x4", 320, 4, 8000, true, 50), new("thor50x1", "THOR 50x1", 160, 1, 8000, true, 50), new("thor50x2", "THOR 50x2", 160, 2, 8000, true, 50), new("thor100", "THOR 100", 80, 1, 8000, true, 50),
        };

        public static IfkParams? Find(string id) { foreach (var p in All) if (p.Id == id) return p; return null; }
    }

    /// <summary>
    /// The receiving front end of DominoEX and THOR, a port of fldigi's dominoex.cxx / thor.cxx (GPL-3, W1HKJ): analytic signal, shift to a fixed intermediate frequency, five sliding DFT banks
    /// offset by a fifth of a bin each, a strongest-bin decision once per symbol and a timing loop that follows where the previous tone peaks.
    /// </summary>
    internal sealed class IfkReceiver
    {
        private const int Paths = 5; private const int ExTones = IfkParams.NumTones / 2;
        private readonly IfkParams _p; private readonly int _basetone, _lotone, _hitone, _numbins, _twosym;
        public double Frequency;
        public event Action<int, int, bool>? Symbol;

        // Hilbert transformer + band pass (37 taps) of fldigi's C_FIR_filter
        private readonly double[] _fi = new double[37], _fq = new double[37]; private readonly double[] _bi = new double[37], _bq = new double[37]; private int _bpos;
        private readonly double[] _phase = new double[Paths + 1];
        private readonly Sfft[] _bins = new Sfft[Paths];
        private readonly float[][] _pipeRe, _pipeIm; private int _pipeptr;
        private int _synccounter; private int _curr, _prev1, _prev2; private double _syncAvg; private readonly double[] _syncBuf; private int _syncPtr; private bool _syncEmpty = true;
        public bool StaticBurst { get; private set; }

        public IfkReceiver(IfkParams p)
        {
            _p = p; _basetone = (int)Math.Floor(p.BaseFreq * p.SymLen / p.SampleRate + 0.5);
            _lotone = _basetone - ExTones * p.Doubled; _hitone = _basetone + IfkParams.NumTones * p.Doubled + ExTones * p.Doubled; _numbins = _hitone - _lotone; _twosym = 2 * p.SymLen;
            for (var i = 0; i < Paths; i++) _bins[i] = new Sfft(p.SymLen, _lotone, _hitone);
            _pipeRe = new float[_twosym][]; _pipeIm = new float[_twosym][];
            for (var i = 0; i < _twosym; i++) { _pipeRe[i] = new float[Paths * _numbins]; _pipeIm[i] = new float[Paths * _numbins]; }
            BandpassFir(37, false, 0.05, 0.45, _fi); BandpassFir(37, true, 0.05, 0.45, _fq);
            _syncBuf = new double[p.Thor ? 8 : 16]; _synccounter = 0;
        }

        private static double Sinc(double x) => Math.Abs(x) < 1e-10 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);
        private static double Cosc(double x) => Math.Abs(x) < 1e-10 ? 0.0 : (1.0 - Math.Cos(Math.PI * x)) / (Math.PI * x);
        private static void BandpassFir(int len, bool hilbert, double f1, double f2, double[] fir)
        {
            for (var i = 0; i < len; i++)
            {
                var t = i - (len - 1.0) / 2.0; var h = i * (1.0 / (len - 1.0)); double x;
                var w = 0.54 - 0.46 * Math.Cos(2 * Math.PI * h);
                if (!hilbert) x = (2 * f2 * Sinc(2 * f2 * t) - 2 * f1 * Sinc(2 * f1 * t)) * w;
                else x = -((2 * f2 * Cosc(2 * f2 * t) - 2 * f1 * Cosc(2 * f1 * t)) * w);
                fir[i] = x;
            }
        }

        // one sample of the modulated signal in, at the modem's sampling rate
        public void Feed(double x)
        {
            // analytic signal
            _bi[_bpos] = x; _bq[_bpos] = x; _bpos = (_bpos + 1) % 37;
            double zr = 0, zi = 0;
            for (var k = 0; k < 37; k++) { var idx = (_bpos + k) % 37; zr += _bi[idx] * _fi[k]; zi += _bq[idx] * _fq[k]; }
            var (r0, i0) = Mix(0, zr, zi);
            var vr = _pipeRe[_pipeptr]; var vi = _pipeIm[_pipeptr];
            for (var j = 0; j < Paths; j++)
            {
                var (mr, mi) = Mix(j + 1, r0, i0);
                _bins[j].Run(mr, mi, vr, vi, j, Paths);
            }
            if (--_synccounter <= 0)
            {
                _synccounter = _p.SymLen;
                _curr = HardDecode();
                Symbol?.Invoke(_curr, _prev1, StaticBurst);
                Synchronize();
                _prev2 = _prev1; _prev1 = _curr;
            }
            if (++_pipeptr >= _twosym) _pipeptr = 0;
        }

        private (double, double) Mix(int n, double re, double im)
        {
            double f = n == 0 ? Frequency - _p.FirstIf : _p.FirstIf - _p.BaseFreq - _p.Bandwidth * 0.5 + ((double)_p.SampleRate / _p.SymLen) * ((double)n / Paths);
            var c = Math.Cos(_phase[n]); var s = Math.Sin(_phase[n]);
            var r = c * re - s * im; var i = c * im + s * re;
            _phase[n] -= 2 * Math.PI * f / _p.SampleRate; if (_phase[n] < 0) _phase[n] += 2 * Math.PI;
            return (r, i);
        }

        private int HardDecode()
        {
            var vr = _pipeRe[_pipeptr]; var vi = _pipeIm[_pipeptr]; var count = Paths * _numbins; double avg = 0;
            for (var i = 0; i < count; i++) avg += Math.Sqrt((double)vr[i] * vr[i] + (double)vi[i] * vi[i]);
            avg /= count; if (avg < 1e-10) avg = 1e-10;
            double max = 0; var symbol = 0;
            for (var i = 0; i < count; i++)
            {
                var x = Math.Sqrt((double)vr[i] * vr[i] + (double)vi[i] * vi[i]); avg += x;
                if (x > max) { max = x; symbol = i; }
            }
            avg /= count;
            StaticBurst = max / avg < 1.2;
            return symbol;
        }

        private double SyncFilter(double a)
        {
            if (_syncEmpty) { _syncEmpty = false; Array.Fill(_syncBuf, a); _syncAvg = a * _syncBuf.Length; _syncPtr = 0; return a; }
            _syncAvg = _syncAvg - _syncBuf[_syncPtr] + a; _syncBuf[_syncPtr] = a; if (++_syncPtr >= _syncBuf.Length) _syncPtr = 0;
            return _syncAvg / _syncBuf.Length;
        }

        private void Synchronize()
        {
            if (StaticBurst) return;
            if (_curr == _prev1) return;
            if (_prev1 == _prev2) return;
            double max = 0; double syn = -1; var j = _pipeptr;
            for (var i = 0; i < _twosym; i++)
            {
                var val = Math.Sqrt((double)_pipeRe[j][_prev1] * _pipeRe[j][_prev1] + (double)_pipeIm[j][_prev1] * _pipeIm[j][_prev1]);
                if (val > max) { max = val; syn = i; }
                j = (j + 1) % _twosym;
            }
            syn = SyncFilter(syn);
            _synccounter += (int)Math.Floor(1.0 * (syn - _p.SymLen) / IfkParams.NumTones + 0.5);
        }

        /// <summary>fldigi's sliding DFT (filters.cxx, class sfft): the bins first..last-1 of a DFT of the last <c>len</c> samples, updated sample by sample with a damping factor.</summary>
        private sealed class Sfft
        {
            private const double K1 = 0.99999999999;
            private readonly int _len, _first, _last; private readonly double[] _vr, _vi, _br, _bi, _dr, _di; private int _ptr; private readonly double _k2 = 1.0;
            public Sfft(int len, int first, int last)
            {
                _len = len; _first = first; _last = last; _vr = new double[len]; _vi = new double[len]; _br = new double[len]; _bi = new double[len]; _dr = new double[len]; _di = new double[len];
                double phi = 0, tau = 2 * Math.PI / len; var k2 = 1.0;
                for (var i = 0; i < len; i++) { _vr[i] = K1 * Math.Cos(phi); _vi[i] = K1 * Math.Sin(phi); phi += tau; k2 *= K1; }
                _k2 = k2;
            }

            public void Run(double inR, double inI, float[] outR, float[] outI, int offset, int stride)
            {
                var zr = inR - _k2 * _dr[_ptr]; var zi = inI - _k2 * _di[_ptr];
                _dr[_ptr] = inR; _di[_ptr] = inI;
                if (++_ptr >= _len) _ptr = 0;
                var o = offset;
                for (var k = _first; k < _last; k++, o += stride)
                {
                    // bins = bins * vrot + z * vrot
                    var sr = _br[k] + zr; var si = _bi[k] + zi;
                    var nr = sr * _vr[k] - si * _vi[k]; var ni = sr * _vi[k] + si * _vr[k];
                    _br[k] = nr; _bi[k] = ni; outR[o] = (float)nr; outI[o] = (float)ni;
                }
            }
        }
    }
}
