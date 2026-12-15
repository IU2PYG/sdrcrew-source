using System;
using System.Collections.Generic;
using System.Globalization;
using SDRCrew.Web.Services.Codec;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// Receiver of fldigi's 8PSK modes (8PSK125 ... 8PSK1200F) and of its OFDM modes (several 8PSK or 4PSK carriers side by side), following psk.cxx (GPL-3): the carrier is found in the
    /// spectrum and followed with an AFC, the audio is brought to 16 kHz and to baseband, and every symbol is compared with the previous one of the same carrier. The phase step is a
    /// multi-bit symbol: without error correction its bits go straight to the MFSK varicode; with it, fldigi's Gray-mapped soft bits (plus the "puncture" for a doubtful phase) go
    /// through the 2 x 2 x depth deinterleaver and one or two Viterbi decoders whose metrics vote on each character.
    /// </summary>
    internal sealed class Psk8Decoder : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate, Fd = Psk8Params.Rate;
        private readonly Psk8Params _p; private readonly int _n; private readonly double _baud; private readonly int _cars; private readonly double _interCarrier;
        private readonly AudioSpectrum _spectrum = new(4096, Fs, 0.6);
        private readonly PcmResampler _up = new(Fs, Fd);
        private bool _locked, _forced; private int _misses; private double _f0;

        // fldigi's front end: a matched sinc filter (cutoff = the baud rate) that also decimates to 16 samples per symbol, a second sinc filter, then a symbol clock that balances the
        // two halves of the amplitude lobe (the "syncbuf" loop); the symbol is the filtered sample at the end of the clock cycle. Every carrier has its own mixer and filters, the clock is shared.
        private const int FirLen = 64;
        private readonly double[] _c1 = new double[FirLen + 1], _c2 = new double[FirLen + 1];
        private sealed class Carrier
        {
            public double Ph, PrevRe = 1, PrevIm, OutI, OutQ;
            public readonly double[] H1i = new double[FirLen], H1q = new double[FirLen], H2i = new double[FirLen], H2q = new double[FirLen];
            public int W1, W2;
            public void Reset() { Ph = 0; PrevRe = 1; PrevIm = 0; Array.Clear(H1i); Array.Clear(H1q); Array.Clear(H2i); Array.Clear(H2q); W1 = W2 = 0; }
        }
        private readonly Carrier[] _carrier;
        private int _cnt1; private readonly int _decim;
        private readonly double[] _syncbuf = new double[16]; private double _bitclk; private readonly int _bitsteps;
        private double _afcMetric;
        private string _lastInfo = "";

        // text layer (rx_bit / rx_bit2 / rx_pskr)
        private readonly FecViterbi? _dec, _dec2; private readonly FecInterleave? _inlv, _inlv2;
        private readonly byte[] _sp = new byte[2]; private int _rxbitstate;
        private double _fecmet, _fecmet2; private uint _shreg = 1, _shreg2 = 1;
        private static readonly Dictionary<int, int> MfskVari = BuildMfskVari();

        // data carrier detect (the part of rx_symbol that decides when characters count)
        private double _qRe, _qIm; private uint _dcdshreg = 0xFFFFFFFF; private bool _dcd; private int _settle; private int _dcdOffCounter; private double _lastPhaseQuality;
        public double Metric { get; private set; }
        // what comes out of the Viterbi decoder before the deinterleaver and the traceback are full is made of unknown symbols: it is not text
        private int SettleSymbols => !_p.Fec ? 0 : 2 * (_p.Depth + _p.Traceback + 8);
        private bool OfdmFec => _p.Carriers > 1 && _p.Fec;      // fldigi has no "carrier lost" for these: once on, the detector stays on

        /// <summary>Quality (0-100) the phase must reach before characters are accepted when the carrier is not marked by the preamble.</summary>
        public double Squelch;

        public event Action<string>? Text;
        public event Action<string>? Info;
        internal Action<int>? SymbolTap;

        public Psk8Decoder(Psk8Params p)
        {
            _p = p; _n = p.SymLen; _baud = p.Baud; _cars = p.Carriers; _interCarrier = p.Separation * _baud;
            _decim = _n > 15 ? _n / 16 : 1; _bitsteps = _n >= 16 ? 16 : _n;
            WindowedSinc(_c1, 1.0 / _n); WindowedSinc(_c2, 1.0 / 16.0);
            _carrier = new Carrier[_cars]; for (var i = 0; i < _cars; i++) _carrier[i] = new Carrier();
            Squelch = p.Fec ? (p.Carriers > 1 ? 0 : 1.5) : 12;
            if (p.Fec)
            {
                _dec = new FecViterbi(p.K, p.Poly1, p.Poly2); _dec.SetChunkSize(4);
                _inlv = new FecInterleave(2, p.Depth, false);
                if (p.Traceback != p.K * 12) _dec.SetTraceback(p.Traceback);
                if (!p.Puncture && !p.Xpsk)      // an odd number of bits per symbol: a second decoder reads the pairs shifted by one bit
                {
                    _dec2 = new FecViterbi(p.K, p.Poly1, p.Poly2); _dec2.SetChunkSize(4); _inlv2 = new FecInterleave(2, p.Depth, false);
                    if (p.Traceback != p.K * 12) _dec2.SetTraceback(p.Traceback);
                }
            }
            _spectrum.BlockDone += OnSpectrum;
            Info?.Invoke(Loc.T("In ascolto del segnale…", "Listening for the signal…"));
        }

        private static Dictionary<int, int> BuildMfskVari()
        {
            var d = new Dictionary<int, int>();
            for (var i = 0; i < MfskVaricodeTable.Codes.Length; i++) { var v = 0; foreach (var c in MfskVaricodeTable.Codes[i]) v = (v << 1) | (c - '0'); d.TryAdd(v, i); }
            return d;
        }

        // ------------------------------------------------------------------ carrier search

        private void OnSpectrum()
        {
            if (_forced) return;
            var raw = _spectrum.Power; var n = raw.Length;
            var occupied = _baud * (1 + _p.Separation * (_cars - 1));      // the whole comb of carriers, or the one hump
            var w = Math.Max(2, (int)Math.Round(Math.Max(_baud * 1.2, occupied) / _spectrum.BinHz));
            var lo = _spectrum.BinOf(300); var hi = _spectrum.BinOf(3200);
            var pw = new double[n]; double run = 0;
            for (var i = 0; i < n; i++) { run += raw[i]; if (i >= w) run -= raw[i - w]; pw[i] = run / Math.Min(w, i + 1); }
            var median = ModeDsp.Median(pw, lo, hi) + 1e-9;
            // a wide comb of carriers (OFDM 2000F: nearly 2 kHz) fills much of the search range, so the median is signal: take a low percentile as the noise floor
            if (_cars > 1) { var slice = new double[hi - lo]; Array.Copy(pw, lo, slice, 0, slice.Length); Array.Sort(slice); median = slice[slice.Length / 8] + 1e-9; }
            var k = lo + w / 2;
            for (var i = lo + w / 2; i < Math.Min(n, hi + w / 2); i++) if (pw[i] > pw[k]) k = i;
            if (pw[k] / median < (_baud >= 400 ? 1.3 : (_cars > 1 ? 1.6 : 4))) { if (++_misses >= 8) Lock(false, 0); return; }
            _misses = 0;
            var f = (k - w / 2.0) * _spectrum.BinHz;
            // refine with the centroid of the power around the hump: the phase AFC can only pull in an error smaller than a sixteenth of the baud rate, and the peak of the smoothed hump is not that exact
            var floor = ModeDsp.Median(raw, lo, hi); var half = (int)Math.Round((occupied / 2 + _baud * 0.3) / _spectrum.BinHz); var c0 = (int)Math.Round(f / _spectrum.BinHz);
            double sw = 0, sf = 0;
            for (var i = Math.Max(0, c0 - half); i <= Math.Min(n - 1, c0 + half); i++) { var wgt = Math.Max(0, raw[i] - 2 * floor); sw += wgt; sf += wgt * i; }
            if (sw > 0) f = sf / sw * _spectrum.BinHz;
            if (_cars > 1) f = FitComb(raw, f);
            if (!_locked || Math.Abs(f - _f0) > Math.Max(30, _baud)) Lock(true, f);
        }

        /// <summary>The carriers of an OFDM signal are a comb with a fixed spacing: the centre that puts the most power under the teeth is far more exact than the centroid of the whole band.</summary>
        private double FitComb(double[] raw, double start)
        {
            var n = raw.Length; var cum = new double[n + 1]; for (var i = 0; i < n; i++) cum[i + 1] = cum[i] + raw[i];
            double Score(double fc, double toothBaud)
            {
                var h = Math.Max(1, (int)Math.Round(_baud * toothBaud / _spectrum.BinHz)); double s = 0;
                for (var k = 0; k < _cars; k++)
                {
                    var b = (int)Math.Round((fc + (2 * k - (_cars - 1)) * _interCarrier / 2) / _spectrum.BinHz);
                    var i0 = Math.Clamp(b - h, 0, n - 1); var i1 = Math.Clamp(b + h, 0, n - 1);
                    s += cum[i1 + 1] - cum[i0];
                }
                return s;
            }
            // wide teeth first (the unmodulated preamble has its lines half a baud rate either side of each carrier, none on it), then narrow ones for the exact position
            double best = start, bestScore = Score(start, 0.6);
            for (var df = -_baud * 0.7; df <= _baud * 0.7; df += _spectrum.BinHz / 4) { var sc = Score(start + df, 0.6); if (sc > bestScore) { bestScore = sc; best = start + df; } }
            if (!_p.Fec) return best;       // no FEC: the stream starts with that preamble and nothing else says where the middle is
            var coarse = best; bestScore = Score(coarse, 0.35);
            for (var df = -_baud * 0.15; df <= _baud * 0.15; df += _spectrum.BinHz / 4) { var sc = Score(coarse + df, 0.35); if (sc > bestScore) { bestScore = sc; best = coarse + df; } }
            return best;
        }

        /// <summary>Tests: skip the carrier search and receive at this centre frequency (a manually tuned fldigi does the same).</summary>
        internal void ForceCarrier(double hz) { Lock(true, hz); _forced = true; }

        private void Lock(bool locked, double f)
        {
            if (locked)
            {
                _f0 = f;
                if (!_locked)
                {
                    foreach (var c in _carrier) c.Reset();
                    _afcMetric = 0; Array.Clear(_syncbuf); _bitclk = 0; _cnt1 = 0; _shreg = _shreg2 = 1; _dec?.Reset(); _dec2?.Reset(); _inlv?.Flush(); _inlv2?.Flush();
                    _fecmet = _fecmet2 = 0; _rxbitstate = 0; _dcdshreg = 0xFFFFFFFF; _dcd = false; _settle = SettleSymbols; _qRe = _qIm = 0; _lastPhaseQuality = 0; _dcdOffCounter = 0;
                }
            }
            _locked = locked;
            var info = locked ? string.Format(CultureInfo.InvariantCulture, "{0} · {1:0} Hz", _p.Name, _f0) : Loc.T("Nessun segnale PSK", "No PSK signal");
            if (info != _lastInfo) { _lastInfo = info; Info?.Invoke(info); }
        }

        // ------------------------------------------------------------------ demodulation

        // wsincfilt (pskcoeff.cxx): windowed sinc low-pass, Blackman window, normalised to unity gain
        private static void WindowedSinc(double[] c, double fc)
        {
            var len = FirLen; var l2 = len / 2.0; var k1 = 2 * Math.PI / len; var k2 = 2 * Math.PI * fc; double norm = 0;
            for (var i = 0; i <= len; i++) c[i] = i == l2 ? 1.0 : Math.Sin(k2 * (i - l2)) / (k2 * (i - l2));
            for (var i = 0; i <= len; i++) c[i] *= 0.42 - 0.5 * Math.Cos(k1 * i) + 0.08 * Math.Cos(2.0 * k1 * i);
            for (var i = 0; i <= len; i++) norm += c[i];
            for (var i = 0; i <= len; i++) c[i] /= norm;
        }

        private static double Mac(double[] hist, int write, double[] c)
        {
            double sum = 0; var j = write;       // the oldest sample is at the write position of the ring
            for (var k = 0; k < FirLen; k++) { sum += hist[j] * c[k]; if (++j == FirLen) j = 0; }
            return sum;
        }

        // multi-carrier modes (OFDM) start with a few NUL characters and no preamble, and the carriers are found only after a second of spectrum: the audio kept
        // since the start is decoded once the carriers are known, so the first characters are not lost
        private readonly short[] _ring = new short[8000 * 10]; private int _ringFill;

        public void Feed(ReadOnlySpan<short> pcm)
        {
            var wasLocked = _locked;
            if (!wasLocked && _cars > 1)
            {
                if (pcm.Length >= _ring.Length) { pcm[^_ring.Length..].CopyTo(_ring); _ringFill = _ring.Length; }
                else { if (_ringFill + pcm.Length > _ring.Length) { var drop = _ringFill + pcm.Length - _ring.Length; Array.Copy(_ring, drop, _ring, 0, _ringFill - drop); _ringFill -= drop; } pcm.CopyTo(_ring.AsSpan(_ringFill)); _ringFill += pcm.Length; }
            }
            _spectrum.Feed(pcm);
            if (!_locked) return;
            if (!wasLocked && _cars > 1) { var kept = _ring.AsSpan(0, _ringFill).ToArray(); _ringFill = 0; Process(kept); return; }
            Process(pcm);
        }

        private void Process(ReadOnlySpan<short> pcm)
        {
            var f = new float[pcm.Length]; for (var i = 0; i < f.Length; i++) f[i] = pcm[i];
            foreach (var s in _up.Process(f))
            {
                var emit = ++_cnt1 == _decim; if (emit) _cnt1 = 0;
                double ampSum = 0;
                for (var k = 0; k < _cars; k++)
                {
                    var c = _carrier[k];
                    var off = (2 * k - (_cars - 1)) * _interCarrier / 2;
                    c.Ph += 2 * Math.PI * (_f0 + off) / Fd; if (c.Ph > 2 * Math.PI) c.Ph -= 2 * Math.PI;
                    double zi = s * Math.Cos(c.Ph), zq = s * Math.Sin(c.Ph);       // fldigi mixes with the NCO this way round (psk::rx_process)
                    // first filter: the output is computed from the samples before the newest one, as fldigi does, every _decim samples
                    double o1i = 0, o1q = 0;
                    if (emit) { o1i = Mac(c.H1i, c.W1, _c1); o1q = Mac(c.H1q, c.W1, _c1); }
                    c.H1i[c.W1] = zi; c.H1q[c.W1] = zq; if (++c.W1 == FirLen) c.W1 = 0;
                    if (!emit) continue;
                    c.OutI = Mac(c.H2i, c.W2, _c2); c.OutQ = Mac(c.H2q, c.W2, _c2);
                    c.H2i[c.W2] = o1i; c.H2q[c.W2] = o1q; if (++c.W2 == FirLen) c.W2 = 0;
                    ampSum += Math.Sqrt(c.OutI * c.OutI + c.OutQ * c.OutQ) / _cars;
                }
                if (!emit) continue;

                // symbol clock
                var idx = (int)_bitclk; if (idx >= _bitsteps) idx = _bitsteps - 1;
                _syncbuf[idx] = 0.8 * _syncbuf[idx] + 0.2 * ampSum;
                var symsteps = _bitsteps / 2; double sum = 0, ampsum = 0;
                for (var i = 0; i < symsteps; i++) { sum += _syncbuf[i] - _syncbuf[i + symsteps]; ampsum += _syncbuf[i] + _syncbuf[i + symsteps]; }
                sum = ampsum == 0 ? 0 : sum / ampsum;
                _bitclk -= sum / (5.0 * 16 / _bitsteps);
                _bitclk += 1;
                if (_bitclk < 0) _bitclk += _bitsteps;
                if (_bitclk >= _bitsteps) { _bitclk -= _bitsteps; for (var k = 0; k < _cars; k++) RxSymbol(_carrier[k]); }
            }
        }

        // rx_symbol: the phase step from the previous symbol, then signal quality, carrier detect and the bits
        private void RxSymbol(Carrier c)
        {
            double zi = c.OutI, zq = c.OutQ;
            var phase = Math.Atan2(c.PrevRe * zq - c.PrevIm * zi, c.PrevRe * zi + c.PrevIm * zq);   // arg(conj(prev) * symbol)
            c.PrevRe = zi; c.PrevIm = zq;
            if (!_p.Fec) phase -= Math.PI;       // align the receive constellation with the transmit one
            while (phase < 0) phase += 2 * Math.PI;
            var bits = _p.Xpsk ? ((int)(phase / (Math.PI / 2))) & 3 : ((int)(phase / (Math.PI / 4) + 0.5)) & 7;
            Symbol(phase, bits);
        }

        private static double DecayAvg(double avg, double input, double weight) => weight <= 1 ? input : input * (1 / weight) + avg * (1 - 1 / weight);

        private void Symbol(double phase, int bits)
        {
            SymbolTap?.Invoke(bits);
            var xpsk = _p.Xpsk; var n = xpsk ? 4 : 8; var symbits = xpsk ? 2 : 3; const double sqlDecay = 50;
            var cval = Math.Cos(n * phase); var sval = Math.Sin(n * phase);
            double attack = xpsk ? sqlDecay : sqlDecay * 2, decay = xpsk ? sqlDecay : sqlDecay * 4;
            _qRe = DecayAvg(_qRe, cval, cval > _qRe ? attack : decay);
            _qIm = DecayAvg(_qIm, sval, sval > _qRe ? attack : decay);
            var metric = Math.Min(100, 100 * (_qRe * _qRe + _qIm * _qIm)); Metric = metric;
            _afcMetric = DecayAvg(_afcMetric, _qRe * _qRe + _qIm * _qIm, 50);
            // phase AFC (psk::phaseafc, with the sector of this constellation): the distance of the phase from the nearest constellation point is a frequency error
            if (_afcMetric >= 0.05)
            {
                var e = phase - (xpsk ? (bits + 0.5) * Math.PI / 2 : bits * Math.PI / 4);
                if (e > Math.PI) e -= 2 * Math.PI; if (e < -Math.PI) e += 2 * Math.PI;
                var limit = Math.PI / n;
                if (e >= -limit && e <= limit)
                {
                    var hz = e * _baud / (2 * Math.PI);
                    if (Math.Abs(hz) < _baud) _f0 = Math.Clamp(_f0 - hz / Math.Min(_p.DcdBits, 32) / _cars, 200, 3400);
                }
            }

            _dcdshreg = (_dcdshreg << (symbits + 1)) | (uint)bits;
            var setDcd = -1;
            switch (_dcdshreg)
            {
                case 0x44444444: if (!_p.Fec && !xpsk) setDcd = 0; break;     // the unmodulated carrier of the postamble (non-FEC 8PSK only)
                case 0x00000000: setDcd = 1; break;                           // eight zero symbols: the preamble
                default:
                    if (metric > Squelch) _dcd = true; else if (!OfdmFec) _dcd = false;
                    if (_dcdOffCounter > 0) _dcdOffCounter--;
                    break;
            }
            if (setDcd == 1) { _dcdOffCounter = 0; _dcd = true; _qRe = 1; _qIm = 0; }
            else if (setDcd == 0 && ++_dcdOffCounter > 5) { _dcdOffCounter = 0; _dcd = false; _qRe = _qIm = 0; }

            if (!_dcd) return;
            if (!_p.Fec)
            {
                if (_dcdshreg == 0x44444444) return;   // the unmodulated carrier of the postamble carries no data
                for (var i = 0; i < symbits; i++) Bit((bits >> i) & 1, false);
                return;
            }

            // soft decision of the Gray-mapped constellation
            var softPuncture = false;
            var phaseQuality = Math.Abs(Math.Cos(n / 2 * phase)); phaseQuality = (phaseQuality + _lastPhaseQuality) / 2; _lastPhaseQuality = phaseQuality;   // differential modem: average with the previous symbol
            int err;
            if (xpsk)
            {
                err = (int)(128 * phaseQuality);
                if (err > 255 - 12) softPuncture = true;
                else if (err < 128 / 3) err = 0;
                else if (err > 128 - 128 / 8) softPuncture = true;
                else err /= 2;
            }
            else
            {
                err = (int)(128 - 128 * phaseQuality);
                if (err > 255 - 25) softPuncture = true;
                else if (err < 128 / 3) err = 0;
                else if (err > 128 - 128 / 8) softPuncture = true;
                else err /= 2;
            }
            if (softPuncture) { for (var i = 0; i < symbits; i++) Soft(128); }
            else
            {
                var row = xpsk ? Psk8Params.XpskSoft[bits] : Psk8Params.GraySoft[bits];
                for (var i = symbits - 1; i >= 0; i--) Soft(row[i] > 128 ? (byte)(row[i] - err) : (byte)(row[i] + err));
            }
            if (_p.Puncture) Soft(128);   // the punctured bit comes back as "unknown"
        }

        // rx_pskr: one soft bit at a time; the bit pairs alternate between the two Viterbi decoders (only one reading exists when the code is punctured or has two bits per symbol)
        private void Soft(byte symbol)
        {
            if (_settle > 0) _settle--;
            _sp[1] = _sp[0]; _sp[0] = symbol;
            if (_rxbitstate == 0)
            {
                _rxbitstate = 1;
                if (_dec2 == null) { _fecmet2 = -9999; return; }
                var two = new[] { _sp[0], _sp[1] }; _inlv2!.Symbols(two);
                var c = _dec2.Decode(two[1], two[0], out var met);
                if (c < 0) return;
                _fecmet2 = DecayAvg(_fecmet2, met, 20);
                for (var i = 3; i >= 0; i--) Bit((c >> i) & 1, true);
            }
            else
            {
                _rxbitstate = 0;
                var two = new[] { _sp[0], _sp[1] }; _inlv!.Symbols(two);
                var c = _dec!.Decode(two[1], two[0], out var met);
                if (c < 0) return;
                _fecmet = DecayAvg(_fecmet, met, 20);
                for (var i = 3; i >= 0; i--) Bit((c >> i) & 1, false);
            }
        }

        // rx_bit / rx_bit2: MFSK varicode, a character ends at "001"; with two decoders only the one with the better metric speaks
        private void Bit(int bit, bool second)
        {
            var sh = second ? _shreg2 : _shreg;
            sh = (sh << 1) | (uint)bit;
            if ((sh & 7) == 1)
            {
                var ok = !_p.Fec || (second ? _fecmet < _fecmet2 : _fecmet >= _fecmet2);
                if (ok && _settle == 0 && MfskVari.TryGetValue((int)(sh >> 1), out var ch) && ch != 0 && (ch >= 32 && ch < 127 || ch == 10)) Text?.Invoke(((char)ch).ToString());
                sh = 1;
            }
            if (second) _shreg2 = sh; else _shreg = sh;
        }

        public void Dispose() { }
    }
}
