using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// BPSK31 / 63 / 125 / 250 (G3PLX varicode) and QPSK31 / 63 / 125 / 250 / 500 (rate 1/2 K=5 convolutional code, as fldigi). The carrier is found from the audio spectrum and followed with a small AFC,
    /// the signal is brought to baseband, the symbol timing is taken from the amplitude dips at the phase reversals, and each
    /// symbol is compared with the previous one: a reversal is a 0, no reversal a 1.
    /// </summary>
    public sealed class PskDecoder : IStreamDecoder
    {
        private const int Fs = ModeCatalog.InputRate;
        private const int MaxBuckets = 16;
        private int Buckets => _buckets;
        private readonly int _buckets;

        private static readonly Dictionary<string, char> Decode = BuildTable();

        private readonly bool _fast; private readonly double _lpA; private double _l1i, _l1q, _l2i, _l2q;
        private readonly double _baud; private readonly bool _qpsk; private readonly FecViterbi? _vit; private uint _shreg;
        private readonly int _n;                   // samples per symbol
        private readonly AudioSpectrum _spectrum = new(4096, Fs, 0.6);
        private bool _locked;
        private int _misses;
        private double _f0, _ph;
        private double _accI, _accQ, _prevI, _prevQ;
        private long _t;
        private int _tau;                          // sample offset (mod _n) of the symbol boundaries
        private readonly double[] _dip = new double[MaxBuckets];
        private int _symCount;
        private readonly StringBuilder _bits = new();
        private string _lastInfo = "";
        private int _zeros;

        public event Action<string>? Text;
        public event Action<string>? Info;

        // PSK-R / PSK63F: BPSK with a rate 1/2 K=7 code, MFSK varicode and (not for PSK63F) a 2 x 2 x depth interleaver; two Viterbi decoders run half a bit apart and the better one wins
        private readonly bool _pskr; private readonly FecViterbi? _dec, _dec2; private readonly FecInterleave? _inlv, _inlv2;
        private readonly byte[] _sp = new byte[2]; private int _rxbitstate; private double _fecmet, _fecmet2, _averageAmp; private uint _shreg1 = 1, _shreg2 = 1;

        public PskDecoder(double baud, bool qpsk = false, int pskrDepth = -1)
        {
            _baud = baud; _qpsk = qpsk; _buckets = Math.Min(MaxBuckets, Math.Max(4, (int)Math.Round(Fs / baud))); _fast = baud >= 400; _lpA = 1 - Math.Exp(-2 * Math.PI * baud * 0.9 / Fs); if (qpsk) _vit = new FecViterbi(5, 0x17, 0x19);
            if (pskrDepth >= 0)
            {
                _pskr = true; _dec = new FecViterbi(7, 0x6d, 0x4f); _dec2 = new FecViterbi(7, 0x6d, 0x4f); _dec.SetChunkSize(4); _dec2.SetChunkSize(4);
                if (pskrDepth > 0) { _inlv = new FecInterleave(2, pskrDepth, false); _inlv2 = new FecInterleave(2, pskrDepth, false); }
            }
            _n = (int)Math.Round(Fs / baud);
            _spectrum.BlockDone += OnSpectrum;
            for (var i = 0; i < Buckets; i++) _dip[i] = 1;
            Info?.Invoke(Loc.T("In ascolto del segnale…", "Listening for the signal…"));
        }

        private static Dictionary<string, char> BuildTable()
        {
            var d = new Dictionary<string, char>();
            for (var i = 0; i < PskVaricode.Codes.Length; i++) d[PskVaricode.Codes[i]] = (char)i;
            return d;
        }

        // ------------------------------------------------------------------ carrier search

        private void OnSpectrum()
        {
            var raw = _spectrum.Power;
            var n = raw.Length;
            // smooth over about one baud so the two sidebands of an idle PSK signal merge into one hump centred on the carrier
            var w = Math.Max(2, (int)Math.Round(_baud * 1.2 / _spectrum.BinHz));
            var lo = _spectrum.BinOf(300); var hi = _spectrum.BinOf(3200);
            var p = new double[n];
            double run = 0;
            for (var i = 0; i < n; i++) { run += raw[i]; if (i >= w) run -= raw[i - w]; p[i] = run / Math.Min(w, i + 1); }
            var median = ModeDsp.Median(p, lo, hi) + 1e-9;
            // the smoothed value at i covers the bins i-w..i, so its centre is i - w/2: search the centres between lo and hi
            var k = lo + w / 2;
            for (var i = lo + w / 2; i < Math.Min(n, hi + w / 2); i++) if (p[i] > p[k]) k = i;
            if (p[k] / median < (_fast ? 1.6 : 9)) { if (++_misses >= 8) Lock(false, 0); return; }
            _misses = 0;
            // the smoothed hump peaks w/2 bins after its centre
            var f = (k - w / 2.0) * _spectrum.BinHz;
            if (!_locked || Math.Abs(f - _f0) > Math.Max(30, _baud)) Lock(true, f);
        }

        private void Lock(bool locked, double f)
        {
            if (locked) { _f0 = f; if (!_locked) { _ph = 0; _symCount = 0; _bits.Clear(); _zeros = 0; _shreg = 0; _vit?.Reset(); _dec?.Reset(); _dec2?.Reset(); _shreg1 = _shreg2 = 1; _inlv?.Flush(); _inlv2?.Flush(); } }
            _locked = locked;
            var info = locked ? string.Format(CultureInfo.InvariantCulture, "{2}{0:0} · {1:0} Hz", _baud, _f0, _qpsk ? "QPSK" : _pskr ? "PSK-R" : "BPSK") : Loc.T("Nessun segnale PSK", "No PSK signal");
            if (info != _lastInfo) { _lastInfo = info; Info?.Invoke(info); }
        }

        // ------------------------------------------------------------------ demodulation

        public void Feed(ReadOnlySpan<short> pcm)
        {
            _spectrum.Feed(pcm);
            if (!_locked) return;
            foreach (var s in pcm)
            {
                _ph += 2 * Math.PI * _f0 / Fs; if (_ph > 2 * Math.PI) _ph -= 2 * Math.PI;
                var i = s * Math.Cos(_ph); var q = -s * Math.Sin(_ph);
                if (_fast)
                {
                    // at 500 baud and above a symbol is only 16 samples or fewer: the double-frequency product of the mixer would swamp the amplitude dips used for the timing, so low-pass it first (two one-pole stages)
                    _l1i += _lpA * (i - _l1i); _l1q += _lpA * (q - _l1q); _l2i += _lpA * (_l1i - _l2i); _l2q += _lpA * (_l1q - _l2q);
                    i = _l2i; q = _l2q;
                }
                _accI += i; _accQ += q;
                _t++;
                var phase = (int)((_t - _tau) % _n); if (phase < 0) phase += _n;
                if (phase == 0) EndSymbol();
                else _bucketEnergy[(int)(((long)phase * Buckets) / _n)] += i * i + q * q;   // energy per slice of the symbol
            }
        }

        private readonly double[] _bucketEnergy = new double[MaxBuckets];

        private void EndSymbol()
        {
            // symbol decision: compare with the previous symbol
            var di = _accI * _prevI + _accQ * _prevQ;       // Re(S_k * conj(S_{k-1}))
            var dq = _accQ * _prevI - _accI * _prevQ;       // Im(...)
            var mag = Math.Sqrt(_accI * _accI + _accQ * _accQ) + 1e-9;
            var prevMag = Math.Sqrt(_prevI * _prevI + _prevQ * _prevQ) + 1e-9;
            var cosd = di / (mag * prevMag);
            if (_symCount > 0)
            {
                if (_qpsk)
                {
                    // the phase step between symbols is a multiple of a quarter turn: four times its angle is the frequency error (the AFC), the nearest quarter is the symbol
                    var th = Math.Atan2(dq, di);
                    var err = 0.25 * Math.Atan2(Math.Sin(4 * th), Math.Cos(4 * th));
                    if (mag * prevMag > 1e3) _f0 += 0.05 * err / (2 * Math.PI) * _baud;
                    _f0 = Math.Clamp(_f0, 200, 3400);
                    th = -th;   // fldigi's modulator turns the carrier the other way round (I cos + Q sin), so its quadrants are mirrored against ours
                    if (th < 0) th += 2 * Math.PI;
                    QpskSymbol(((int)(th / (Math.PI / 2) + 0.5)) & 3);
                }
                else if (_pskr)
                {
                    var err = 0.5 * Math.Atan2(2 * di * dq, di * di - dq * dq);
                    if (mag * prevMag > 1e3) _f0 += 0.05 * err / (2 * Math.PI) * _baud;
                    _f0 = Math.Clamp(_f0, 200, 3400);
                    // soft decision as fldigi's rx_symbol: the angle of the phase step and how the amplitude compares with the average
                    var sigamp = mag * mag; _averageAmp += (sigamp - _averageAmp) / 50;
                    double softamp = 2;
                    if (sigamp > 0 && _averageAmp > 0) softamp = Math.Clamp(sigamp > _averageAmp ? Math.Sqrt(sigamp / _averageAmp) : Math.Sqrt(_averageAmp / sigamp), 1.0, 1e6);
                    var ph = Math.Atan2(dq, di); if (ph < 0) ph += 2 * Math.PI;
                    var alpha = ph / Math.PI; if (alpha > 1.0) alpha = 2.0 - alpha;
                    var softangle = 127.0 - 255.0 * alpha;
                    PskrSymbol((byte)Math.Clamp((int)(softangle / (1.0 + softamp / 2.0) + 128), 0, 255));
                }
                else
                {
                    // AFC: the phase step between symbols should be 0 or pi; its deviation is a frequency error
                    var err = 0.5 * Math.Atan2(2 * di * dq, di * di - dq * dq);
                    if (mag * prevMag > 1e3) _f0 += 0.05 * err / (2 * Math.PI) * _baud;
                    _f0 = Math.Clamp(_f0, 200, 3400);
                    Bit(cosd > 0 ? 1 : 0);
                }
            }
            _symCount++;
            _prevI = _accI; _prevQ = _accQ; _accI = 0; _accQ = 0;

            // symbol timing: the phase reversals make the amplitude dip to zero exactly on the symbol boundary, so the
            // least-energetic slice of the symbol (averaged over time) shows where the boundary really is
            for (var b = 0; b < Buckets; b++) { _dip[b] = 0.97 * _dip[b] + 0.03 * _bucketEnergy[b]; _bucketEnergy[b] = 0; }
            if ((_symCount & 3) == 0)
            {
                var m = 0;
                for (var b = 1; b < Buckets; b++) if (_dip[b] < _dip[m]) m = b;
                var centre = (m + 0.5) * _n / Buckets;                    // samples after my boundary
                var offset = centre <= _n / 2.0 ? centre : centre - _n;   // signed: positive = the dip is late
                // a perfectly timed boundary sees the dip split over the first and last slice, i.e. an offset of about +-half a slice
                var tolerance = 1.2 * _n / Buckets;
                if (offset > tolerance) _tau += (int)Math.Min(2, Math.Max(1, (offset - tolerance) / 4));
                else if (offset < -tolerance) _tau -= (int)Math.Min(2, Math.Max(1, (-offset - tolerance) / 4));
            }
        }

        // fldigi's rx_qpsk: the symbol is inverted (unless "reverse"), split into two soft bits, Viterbi decoded eight bits at a time, then PSK varicode
        private static readonly Dictionary<int, int> MfskVari = BuildMfskVari();
        private static Dictionary<int, int> BuildMfskVari()
        {
            var d = new Dictionary<int, int>();
            for (var i = 0; i < MfskVaricodeTable.Codes.Length; i++) { var v = 0; foreach (var c in MfskVaricodeTable.Codes[i]) v = (v << 1) | (c - '0'); d.TryAdd(v, i); }
            return d;
        }

        // fldigi's rx_pskr: two soft symbols make one coded bit pair; the pairs alternate between the two Viterbi decoders
        private void PskrSymbol(byte symbol)
        {
            _sp[1] = _sp[0]; _sp[0] = symbol;
            var second = _rxbitstate == 0; _rxbitstate = second ? 1 : 0;
            var two = new byte[] { _sp[0], _sp[1] };
            (second ? _inlv2 : _inlv)?.Symbols(two);
            var vit = second ? _dec2! : _dec!;
            var c = vit.Decode(two[1], two[0], out var met);
            if (c < 0) return;
            if (second) _fecmet2 += (met - _fecmet2) / 20; else _fecmet += (met - _fecmet) / 20;
            for (var i = 3; i >= 0; i--) PskrBit((c >> i) & 1, second);
        }

        private void PskrBit(int bit, bool second)
        {
            var sh = second ? _shreg2 : _shreg1;
            sh = (sh << 1) | (uint)bit;
            if ((sh & 7) == 1)
            {
                var ok = second ? _fecmet < _fecmet2 : _fecmet >= _fecmet2;
                if (ok && MfskVari.TryGetValue((int)(sh >> 1), out var ch) && ch != 0 && (ch >= 32 && ch < 127 || ch == 10)) Text?.Invoke(((char)ch).ToString());
                sh = 1;
            }
            if (second) _shreg2 = sh; else _shreg1 = sh;
        }

        internal Action<int>? SymbolTap;
        private void QpskSymbol(int bits)
        {
            SymbolTap?.Invoke(bits);
            bits = (4 - bits) & 3;
            var c = _vit!.Decode((byte)((bits & 1) != 0 ? 255 : 0), (byte)((bits & 2) != 0 ? 0 : 255), out _);
            if (c < 0) return;
            for (var i = 7; i >= 0; i--)
            {
                _shreg = (_shreg << 1) | (uint)((c >> i) & 1);
                if ((_shreg & 3) == 0)
                {
                    if (_shreg != 0 && QpskDecode.TryGetValue((int)(_shreg >> 2), out var ch) && (ch >= 32 && ch < 127 || ch == (char)10)) Text?.Invoke(ch.ToString());
                    _shreg = 0;
                }
            }
        }

        private static readonly Dictionary<int, char> QpskDecode = BuildQpsk();
        private static Dictionary<int, char> BuildQpsk()
        {
            var d = new Dictionary<int, char>();
            for (var i = 0; i < PskVaricode.Codes.Length; i++) { var v = 0; foreach (var c in PskVaricode.Codes[i]) v = (v << 1) | (c - '0'); d[v] = (char)i; }
            return d;
        }

        private void Bit(int bit)
        {
            if (bit == 0) { _zeros++; }
            else
            {
                if (_zeros >= 2)
                {
                    // "00" ends a character: the bits collected before it are one varicode word
                    var word = _bits.ToString(); _bits.Clear();
                    if (word.Length > 0 && Decode.TryGetValue(word, out var c) && (c >= 32 && c < 127 || c == '\n' || c == '\r')) Text?.Invoke(c == '\r' ? "" : c.ToString());
                    _bits.Append('1');
                }
                else
                {
                    for (var z = 0; z < _zeros; z++) _bits.Append('0');
                    _bits.Append('1');
                }
                _zeros = 0;
            }
            if (_bits.Length > 14) _bits.Clear();
        }

        public void Dispose() { }
    }
}
