using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// AX.25 packets sent as BPSK on an audio subcarrier (what an SSB receiver delivers for the amateur cubesats that use BPSK instead of FM: PicSat, PW-Sat2,
    /// ITASAT-1, KR01, GR01, MYSAT-1 at 1200 baud; Duchifat-3, EntrySat, FMN-1, IL01, Shaonian Xing, Zhou Enlai, PicSat at 9600 baud). The carrier is found
    /// with the square of the analytic signal (a suppressed-carrier BPSK has a line at twice the carrier), the signal is mixed down, low-passed, followed
    /// by a Costas loop and a Gardner clock, and the bits go to two HDLC deframers side by side: with the G3RUH descrambler (1 + x^12 + x^17) and NRZI
    /// (most of them) and with NRZI only (ITASAT-1). BPSK has a polarity ambiguity; NRZI removes it. A frame counts only with a good CRC-16.
    /// </summary>
    public sealed class BpskPacketReceiver
    {
        private readonly int _fs, _baud, _decim;
        private readonly double _sps;
        private readonly double[] _taps; private readonly double[] _hr, _hi; private int _hp;
        private readonly List<float> _acq = new();
        private int _acqNeed, _sinceCheck; private long _lastLockSample;
        private bool _acquired;
        private double _fc, _ncoPhase, _ncoStep;
        private int _decCount;
        // Costas
        private double _th, _fr, _al, _be;
        // Gardner
        private readonly List<float> _r = new();
        private double _pos, _tfr, _prev, _scale = 1e-3; private int _warm = 8;
        private readonly Hdlc _plain = new(false), _scr = new(true);
        public double CarrierHz => _fc;
        public int Frames;
        /// <summary>A frame with a good CRC (the two CRC bytes removed) and whether the G3RUH descrambler was in use.</summary>
        public Action<byte[], bool>? OnFrame;
        public Action<string>? Debug;
        /// <summary>Soft value of every symbol (positive/negative = the two phases), for decoders that want the symbols and not the AX.25 frames.</summary>
        public Action<float>? OnSoftSymbol;
        public long LastFrameSample; private long _samples;

        public BpskPacketReceiver(int sampleRate, int baud)
        {
            _fs = sampleRate; _baud = baud; _decim = Math.Max(1, (int)Math.Round(sampleRate / (baud * 8.0)));
            var fd = sampleRate / (double)_decim; _sps = fd / baud;
            var n = ((int)(6.0 * sampleRate / baud)) | 1; _taps = new double[n]; _hr = new double[n]; _hi = new double[n];
            var fcut = 1.0 * baud / sampleRate; double sum = 0;
            for (var i = 0; i < n; i++)
            {
                var x = i - (n - 1) / 2.0; var s = Math.Abs(x) < 1e-9 ? 2 * fcut : Math.Sin(2 * Math.PI * fcut * x) / (Math.PI * x);
                _taps[i] = s * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (n - 1))); sum += _taps[i];
            }
            for (var i = 0; i < n; i++) _taps[i] /= sum;
            var bw = 0.1 / _sps; _al = bw * 2.5; _be = bw * bw * 2.0;
            _acqNeed = Math.Max(sampleRate / 2, 16 * sampleRate / baud);
            _plain.OnFrame = f => Emit(f, false); _scr.OnFrame = f => Emit(f, true);
            _pos = 2 * _sps;
        }

        private void Emit(byte[] f, bool scrambled) { Frames++; LastFrameSample = _samples; OnFrame?.Invoke(f, scrambled); }

        public void Process(ReadOnlySpan<float> audio)
        {
            foreach (var a in audio)
            {
                _samples++;
                // keep the last window for the carrier search; the search runs until a carrier line shows up, and again after 6 s without a frame
                var searching = !_acquired || _samples - Math.Max(LastFrameSample, _lastLockSample) > 6L * _fs;
                if (searching)
                {
                    _acq.Add(a); if (_acq.Count >= 2 * _acqNeed) _acq.RemoveRange(0, _acq.Count - _acqNeed);     // trimmed now and then, not at every sample
                    if (++_sinceCheck >= _acqNeed / 2 && _acq.Count >= _acqNeed) { _sinceCheck = 0; if (TryLock()) continue; }
                    if (!_acquired) continue;
                }
                Feed(a);
            }
            RunClock();
        }

        private bool TryLock()
        {
            if (_acq.Count > _acqNeed) _acq.RemoveRange(0, _acq.Count - _acqNeed);
            var fc = PickLine(Spectra?.Get(_acq) ?? SquaredSpectrum(_acq), _acq.Count, _fs, _baud, out var snr);
            Debug?.Invoke($"t={_samples / (double)_fs:0.0}s fc={fc:0} Hz line={snr:0.0} dB");
            if (snr < 15) return false;
            if (_acquired && Math.Abs(fc - _fc) < 30) { _lastLockSample = _samples; return false; }
            _fc = fc; _ncoStep = -2 * Math.PI * fc / _fs; _acquired = true; _lastLockSample = _samples;
            var held = _acq.ToArray(); _acq.Clear(); _sinceCheck = 0;
            foreach (var a in held) Feed(a);
            return true;
        }

        /// <summary>Carrier of a suppressed-carrier BPSK: half the frequency of the strongest line of the squared analytic signal.</summary>
        public static double FindCarrier(IReadOnlyList<float> x, int fs, int baud) => FindCarrier(x, fs, baud, out _);

        /// <summary>Same, also giving how far the line stands over the median of the search band (dB).</summary>
        public static double FindCarrier(IReadOnlyList<float> x, int fs, int baud, out double snrDb) => PickLine(SquaredSpectrum(x), x.Count, fs, baud, out snrDb);

        /// <summary>The last window searched and its spectrum, shared by receivers that listen to the same audio (different baud rates).</summary>
        public sealed class SpectrumCache
        {
            private float[] _window = Array.Empty<float>(); private double[] _power = Array.Empty<double>();
            internal double[] Get(List<float> x)
            {
                if (System.Runtime.InteropServices.CollectionsMarshal.AsSpan(x).SequenceEqual(_window)) return _power;
                _window = x.ToArray(); _power = SquaredSpectrum(x); return _power;
            }
        }
        public SpectrumCache? Spectra;

        /// <summary>Power spectrum of the squared analytic signal.</summary>
        private static double[] SquaredSpectrum(IReadOnlyList<float> x)
        {
            var n = 1; while (n < x.Count) n <<= 1;
            var re = new double[2 * n]; var im = new double[2 * n];
            // analytic signal at twice the rate: FFT, keep positive frequencies, zero-pad to 2n, inverse FFT
            var ar = new double[n]; var ai = new double[n];
            for (var i = 0; i < x.Count; i++) { var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / x.Count); ar[i] = x[i] * w; }
            Fft(ar, ai, false);
            for (var k = 1; k < n / 2; k++) { re[k] = 2 * ar[k]; im[k] = 2 * ai[k]; }
            re[0] = ar[0]; im[0] = ai[0];
            Fft(re, im, true);                                        // analytic signal at 2*fs, 2n points
            for (var i = 0; i < 2 * n; i++) { var r = re[i]; var m = im[i]; re[i] = r * r - m * m; im[i] = 2 * r * m; }
            Fft(re, im, false);
            var power = new double[2 * n];
            for (var k = 0; k < 2 * n; k++) power[k] = re[k] * re[k] + im[k] * im[k];
            return power;
        }

        private static double PickLine(double[] pw, int count, int fs, int baud, out double snrDb)
        {
            var n = 1; while (n < count) n <<= 1;
            var rate = 2.0 * fs; var binHz = rate / (2 * n);              // bins of the squared signal
            var lo = Math.Max(2, (int)(2 * (0.6 * baud + 300) / binHz)); var hi = Math.Min(2 * n - 3, (int)(2 * (fs / 2.0 - 0.6 * baud - 300) / binHz));
            var cum = new double[2 * n + 1];
            for (var k = 0; k < 2 * n; k++) cum[k + 1] = cum[k] + pw[k];
            var nb = Math.Max(4, (int)(1500 / binHz)); var g = Math.Max(1, (int)(60 / binHz));     // neighbourhood +-1.5 kHz, guard +-60 Hz
            double best = 0; var bk = lo; double top = 0;
            for (var k = lo; k <= hi; k++) if (pw[k] > top) top = pw[k];
            for (var k = lo; k <= hi; k++)
            {
                if (pw[k] < top * 1e-3) continue;               // numerical dust far below the strongest line is not a carrier
                int a0 = Math.Max(0, k - nb), a1 = Math.Min(2 * n - 1, k + nb);
                var around = cum[a1 + 1] - cum[a0] - (cum[Math.Min(2 * n, k + g + 1)] - cum[Math.Max(0, k - g)]);
                var cnt = (a1 - a0 + 1) - (2 * g + 1); if (cnt <= 0) continue;
                var contrast = pw[k] / (around / cnt + 1e-30);
                if (contrast > best) { best = contrast; bk = k; }
            }
            snrDb = 10 * Math.Log10(best + 1e-30);
            return bk * binHz / 2;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, (double[] Cos, double[] Sin)> Twiddles = new();

        private static void Fft(double[] re, double[] im, bool inverse)
        {
            var n = re.Length;
            for (int i = 1, j = 0; i < n; i++) { var bit = n >> 1; for (; (j & bit) != 0; bit >>= 1) j ^= bit; j ^= bit; if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); } }
            var (cos, sin) = Twiddles.GetOrAdd(n, size =>
            {
                var c = new double[size]; var s = new double[size];          // one run per stage, at offset len/2, read in order
                for (var half = 1; half < size; half <<= 1)
                    for (var k = 0; k < half; k++) { c[half + k] = Math.Cos(Math.PI * k / half); s[half + k] = Math.Sin(Math.PI * k / half); }
                return (c, s);
            });
            var sign = inverse ? 1.0 : -1.0;
            for (var len = 2; len <= n; len <<= 1)
            {
                var half = len / 2;
                for (var i = 0; i < n; i += len)
                    for (var k = 0; k < half; k++)
                    {
                        double cr = cos[half + k], ci = sign * sin[half + k];
                        int a = i + k, b = a + half; double tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - tr; im[b] = im[a] - ti; re[a] += tr; im[a] += ti;
                    }
            }
            if (inverse) for (var i = 0; i < n; i++) { re[i] /= n; im[i] /= n; }
        }

        private void Feed(float a)
        {
            _ncoPhase += _ncoStep; if (_ncoPhase < -Math.PI) _ncoPhase += 2 * Math.PI;
            _hr[_hp] = a * Math.Cos(_ncoPhase); _hi[_hp] = a * Math.Sin(_ncoPhase); _hp = (_hp + 1) % _taps.Length;
            if (++_decCount < _decim) return; _decCount = 0;
            double ar = 0, ai = 0; var p = _hp;
            for (var k = 0; k < _taps.Length; k++) { ar += _hr[p] * _taps[k]; ai += _hi[p] * _taps[k]; if (++p == _hr.Length) p = 0; }
            // Costas loop for BPSK
            var c = Math.Cos(-_th); var s = Math.Sin(-_th);
            var yr = ar * c - ai * s; var yi = ar * s + ai * c;
            var e = Math.Sign(yr) * yi / (Math.Sqrt(yr * yr + yi * yi) + 1e-12);
            _fr += _be * e; _th += _fr + _al * e; if (_th > Math.PI) _th -= 2 * Math.PI; else if (_th < -Math.PI) _th += 2 * Math.PI;
            _r.Add((float)yr);
        }

        private float At(double pos) { var k = (int)pos; var f = (float)(pos - k); return _r[k] * (1 - f) + _r[k + 1] * f; }

        private void RunClock()
        {
            while (_pos + _sps + 2 < _r.Count)
            {
                var s = At(_pos); var m = At(_pos - _sps / 2);
                _scale += 0.001 * (Math.Abs(s) - _scale);
                var sn = (float)(s / (_scale + 1e-12)); var mn = (float)(m / (_scale + 1e-12));
                var e = Math.Clamp((sn - _prev) * mn, -1.0, 1.0);
                if (_warm > 0) { e = 0; _warm--; }
                _tfr -= 0.0002 * e; _tfr = Math.Clamp(_tfr, -0.02, 0.02);
                _pos += _sps * (1 + _tfr) - 0.02 * e * _sps; _prev = sn;
                var bit = sn > 0; OnSoftSymbol?.Invoke(sn);
                _plain.Accept ??= SatHamLive.LooksLikeAx25; _scr.Accept ??= SatHamLive.LooksLikeAx25;       // packets with a few wrong symbols are repaired
                _plain.PushSoft(sn); _scr.PushSoft(sn);
            }
            var drop = (int)_pos - 4; if (drop > 4096) { _r.RemoveRange(0, drop); _pos -= drop; }
        }

        /// <summary>NRZI (optionally after the G3RUH descrambler) then HDLC with CRC-16/X.25.</summary>
        internal sealed class Hdlc
        {
            private readonly bool _g3ruh; private uint _lfsr; private bool _prevD;
            private int _sh, _ones; private bool _in; private readonly List<byte> _bits = new();
            public Action<byte[]>? OnFrame;
            public Hdlc(bool g3ruh) { _g3ruh = g3ruh; }

            // Repair of a packet whose CRC fails: the symbols since the opening flag are kept with the state the descrambler had then, and the least certain ones are turned over, one at a time and as
            // neighbouring pairs. Only a packet that then also passes Accept (the caller's check of the addresses) is delivered, so a chance CRC match on noise stays out.
            public Func<byte[], bool>? Accept;
            private readonly List<float> _soft = new(); private uint _lfsr0; private bool _prevD0;

            public void PushSoft(float v)
            {
                if (_in && Accept != null) _soft.Add(v);
                PushRaw(v > 0);
            }

            private void Repair()
            {
                if (_soft.Count < 19 * 8 || _soft.Count > 8 * 340) return;
                var order = Enumerable.Range(0, _soft.Count - 8).OrderBy(i => Math.Abs(_soft[i])).Take(24).ToArray();
                byte[]? found = null;
                var trial = new Hdlc(_g3ruh) { OnFrame = f => { if (Accept!(f)) found = f; } };
                for (var width = 1; width <= 2 && found == null; width++)
                    foreach (var at in order)
                    {
                        trial._lfsr = _lfsr0; trial._prevD = _prevD0; trial._in = true; trial._sh = 0x7e; trial._ones = 0; trial._bits.Clear();
                        for (var i = 0; i < _soft.Count; i++) trial.PushRaw((_soft[i] > 0) != (i >= at && i < at + width));
                        if (found != null) break;
                    }
                if (found != null) OnFrame?.Invoke(found);
            }

            public void PushRaw(bool raw)
            {
                bool d;
                if (_g3ruh)
                {
                    var inBit = raw ? 1u : 0u; d = (((_lfsr >> 16) ^ (_lfsr >> 11) ^ inBit) & 1) != 0; _lfsr = ((_lfsr << 1) | inBit) & 0x1FFFF;
                }
                else d = raw;
                var bit = d == _prevD; _prevD = d;                          // NRZI: no change = 1
                Bit(bit);
            }

            private void Bit(bool b)
            {
                _sh = ((_sh >> 1) | (b ? 0x80 : 0)) & 0xff;
                if (_sh == 0x7e)
                {
                    if (_in)
                    {
                        var good = _bits.Count == 0;
                        Check(7); if (_bits.Count % 8 != 0) Check(6);
                        if (!good && _bits.Count > 0 && (_bits.Count - 7) % 8 == 0) Repair();          // a whole number of bytes that failed the CRC
                    }
                    _soft.Clear(); _lfsr0 = _lfsr; _prevD0 = _prevD;
                    _bits.Clear(); _in = true; _ones = 0; return;
                }
                if (!_in) return;
                if (b) _ones++;
                else { if (_ones == 5) { _ones = 0; return; } _ones = 0; }
                _bits.Add(b ? (byte)1 : (byte)0);
                if (_ones >= 7 || _bits.Count > 8 * 400) { _in = false; _bits.Clear(); }
            }

            private void Check(int drop)
            {
                var n = _bits.Count - drop; if (n < 8 * 17 || n % 8 != 0) return;
                var by = new byte[n / 8];
                for (var i = 0; i < by.Length; i++) { var v = 0; for (var k = 0; k < 8; k++) v |= _bits[i * 8 + k] << k; by[i] = (byte)v; }
                var crc = Crc(by, by.Length - 2);
                if (crc == (by[^2] | (by[^1] << 8))) { var f = new byte[by.Length - 2]; Array.Copy(by, f, f.Length); OnFrame?.Invoke(f); _bits.Clear(); }
            }

            private static int Crc(byte[] d, int len)
            {
                var c = 0xFFFF;
                for (var i = 0; i < len; i++) { c ^= d[i]; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0x8408 : c >> 1; }
                return c ^ 0xFFFF;
            }
        }
    }
}
