using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Symbol clock recovery for FSK/GFSK/GMSK that has already gone through an FM discriminator (receiver audio at any rate): low-pass filter, Gardner
    /// timing error with a cubic interpolator, mean removal. One soft value per symbol comes out (positive/negative = the two frequencies).
    /// </summary>
    public sealed class FskSymbolClock
    {
        private readonly double _fs, _baud, _per, _alpha;
        private readonly int _step; private int _phase;
        private readonly double[] _taps;
        private readonly List<float> _y = new();       // filtered samples not yet consumed
        private readonly double[] _hist;
        private int _hp;
        private double _mean, _amp = 0.3, _pos, _fr, _prev;
        private int _warm;
        public Action<float>? OnSymbol;
        private List<FskSymbolClock>? _followers;
        public double Kp = 0.02, Ki = 0.0002;

        public FskSymbolClock(double sampleRate, double baud, double cutoffRatio = 0.75)
        {
            _fs = sampleRate; _baud = baud; _per = sampleRate / baud;
            var n = Math.Max(15, ((int)(4 * _per) | 1)); _taps = new double[n]; _hist = new double[2 * n];   // every sample twice, so the window is contiguous
            var fc = cutoffRatio * baud / sampleRate; double sum = 0;
            for (var i = 0; i < n; i++)
            {
                var x = i - (n - 1) / 2.0; var s = Math.Abs(x) < 1e-9 ? 2 * fc : Math.Sin(2 * Math.PI * fc * x) / (Math.PI * x);
                _taps[i] = s * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (n - 1))); sum += _taps[i];
            }
            for (var i = 0; i < n; i++) _taps[i] /= sum;
            _step = Math.Max(1, (int)(_per / 24));                       // at least 24 filtered samples per symbol are plenty for the cubic interpolator
            _per /= _step; _alpha = 0.0005 * _step;
            _pos = 2 * _per;
        }

        /// <summary>
        /// Makes <paramref name="other"/>, a clock with the same rate, baud and cutoff but other loop gains, run on this clock's filter output:
        /// only this one is then fed, and the filter is computed once.
        /// </summary>
        public void AddFollower(FskSymbolClock other)
        {
            if (other._taps.Length != _taps.Length || other._baud != _baud || other._taps[0] != _taps[0]) throw new ArgumentException("different filter", nameof(other));
            (_followers ??= new()).Add(other);
        }

        public void Push(ReadOnlySpan<float> audio)
        {
            var n = _taps.Length; var first = _y.Count;
            foreach (var a in audio)
            {
                _mean += 0.0005 * (a - _mean);
                _hist[_hp] = _hist[_hp + n] = a - _mean;
                if (++_hp == n) _hp = 0;
                if (++_phase < _step) continue;
                _phase = 0;
                var acc = Dot(new ReadOnlySpan<double>(_hist, _hp, n), _taps);
                _amp += _alpha * (Math.Abs(acc) - _amp);
                _y.Add((float)acc);
            }
            if (_followers != null)
                foreach (var f in _followers)
                {
                    for (var i = first; i < _y.Count; i++) f._y.Add(_y[i]);
                    f._amp = _amp;
                }
            Run();
            if (_followers != null) foreach (var f in _followers) f.Run();
        }

        private static double Dot(ReadOnlySpan<double> a, ReadOnlySpan<double> b)
        {
            var va = MemoryMarshal.Cast<double, Vector<double>>(a);
            var vb = MemoryMarshal.Cast<double, Vector<double>>(b);
            var sum = Vector<double>.Zero;
            for (var i = 0; i < va.Length; i++) sum += va[i] * vb[i];
            var acc = Vector.Sum(sum);
            for (var i = va.Length * Vector<double>.Count; i < a.Length; i++) acc += a[i] * b[i];
            return acc;
        }

        private double At(double pos, double scale)
        {
            var k = (int)Math.Floor(pos); var f = pos - k;
            double a = _y[k - 1], b = _y[k], c = _y[k + 1], d = _y[k + 2];
            return (b + 0.5 * f * (c - a + f * (2 * a - 5 * b + 4 * c - d + f * (3 * (b - c) + d - a)))) * scale;
        }

        private void Run()
        {
            var scale = 1.0 / (1.3 * _amp + 1e-9);
            while (_pos + _per + 3 < _y.Count)
            {
                var s = At(_pos, scale); var m = At(_pos - _per / 2, scale);
                var e = Math.Clamp((s - _prev) * m, -1, 1);
                if (_warm < 8) { e = 0; _warm++; }
                _fr -= Ki * e; _fr = Math.Clamp(_fr, -0.02, 0.02);
                _pos += _per * (1 + _fr) - Kp * e * _per;
                _prev = s;
                OnSymbol?.Invoke((float)s);
            }
            var drop = (int)(_pos - _per) - 8;
            if (drop > 4096) { _y.RemoveRange(0, drop); _pos -= drop; }
        }
    }

    /// <summary>
    /// Extended Golay (24,12,8) code as used by the GomSpace AX100 length field: the 12 data bits are the low half of the 24-bit word, the 12 parity
    /// bits the high half. Eight rows of the parity matrix were measured from real satellite frames, the other four follow from the code being self-dual
    /// with minimum distance 8 (the choice among the equivalent completions does not matter: only the set of code words is used).
    /// </summary>
    public static class Golay24
    {
        private static readonly int[] Rows = { 0xffe, 0x477, 0xa3b, 0xd1d, 0x68f, 0xb47, 0xda3, 0xed1, 0x1db, 0x3b5, 0x769, 0x8ed };
        private static readonly uint[] Words = Build();
        private static uint[] Build()
        {
            var w = new uint[4096];
            for (var d = 0; d < 4096; d++) { var p = 0; for (var i = 0; i < 12; i++) if ((d >> i & 1) != 0) p ^= Rows[i]; w[d] = (uint)((p << 12) | d); }
            return w;
        }
        public static uint Encode(int data12) => Words[data12 & 0xfff];

        /// <summary>Nearest code word within <paramref name="maxErrors"/> bit errors; returns the 12 data bits, or -1.</summary>
        public static int Decode(uint word24, out int errors, int maxErrors = 3)
        {
            var best = 99; var bi = -1;
            for (var d = 0; d < 4096; d++)
            {
                var e = System.Numerics.BitOperations.PopCount(Words[d] ^ word24);
                if (e < best) { best = e; bi = d; if (e == 0) break; }
            }
            errors = best; return best <= maxErrors ? bi : -1;
        }
    }

    /// <summary>
    /// AX100 "ASM + Golay" frames (GomSpace NanoCom AX100 mode used by GreenCube, Delphini-1, Suomi 100, Luojia-1, Spooqy-1, TY-2, FACSAT-1 ...):
    /// sync word 0x930B51DE, 24-bit Golay(24,12) field whose low byte is the frame length, then that many bytes: a CCSDS-scrambled, shortened
    /// Reed-Solomon (255,223) codeword in the conventional basis (32 parity bytes). Layout verified on 11 real recordings: every frame passes the RS check.
    /// </summary>
    public sealed class Ax100Deframer
    {
        /// <summary>The sync word of the AX100 mode; Skylink (Foresail-1p) uses the same Golay length field, CCSDS whitening and Reed-Solomon with the sync word 0x1ACFFC1D.</summary>
        public const uint Ax100Sync = 0x930B51DE, SkylinkSync = 0x1ACFFC1D;
        private readonly uint Asm;
        public Ax100Deframer(uint sync = Ax100Sync) { Asm = sync; }
        private readonly Ccsds.ReedSolomon _rs = new();
        private uint _sr; private bool _have;
        private int _state;        // 0 searching, 1 golay, 2 payload
        private int _need, _got, _len; private uint _golay;
        private bool _inverted;
        private byte[] _buf = new byte[256]; private int _bitInByte, _curByte;
        /// <summary>A frame whose Reed-Solomon code checked: the data bytes (parity removed) and how many bytes were corrected.</summary>
        public Action<byte[], int>? OnFrame;
        public int FramesGood, FramesBad, SyncHits;

        public void PushSoft(float s) => PushBit(s > 0);

        public void PushBit(bool bit)
        {
            _sr = (_sr << 1) | (bit ? 1u : 0u);
            switch (_state)
            {
                case 0:
                    {
                        var d = System.Numerics.BitOperations.PopCount(_sr ^ Asm); var di = 32 - d;
                        if (d <= 2 || di <= 2) { _inverted = di < d; _state = 1; _need = 24; _got = 0; _golay = 0; SyncHits++; }
                        break;
                    }
                case 1:
                    _golay = (_golay << 1) | ((bit ^ _inverted) ? 1u : 0u);
                    if (++_got == 24)
                    {
                        var d = Golay24.Decode(_golay, out _);
                        var len = d < 0 ? 0 : d & 0xff;
                        if (len < 33) { _state = 0; if (d < 0) FramesBad++; break; }
                        _len = len; _state = 2; _got = 0; _bitInByte = 0; _curByte = 0; _buf = new byte[len];
                    }
                    break;
                default:
                    _curByte = (_curByte << 1) | ((bit ^ _inverted) ? 1 : 0);
                    if (++_bitInByte == 8) { _buf[_got++] = (byte)_curByte; _bitInByte = 0; _curByte = 0; }
                    if (_got == _len) { Finish(); _state = 0; _sr = 0; }
                    break;
            }
        }

        internal static bool PaddingIntact(byte[] full, int pad) { for (var i = 0; i < pad; i++) if (full[i] != 0) return false; return true; }

        private void Finish()
        {
            Ccsds.Randomize(_buf);
            var k = _len - 32; var full = new byte[255];
            Array.Copy(_buf, 0, full, 223 - k, _len);
            var n = _rs.Decode(full);
            if (n < 0 || !PaddingIntact(full, 223 - k)) { FramesBad++; return; }
            FramesGood++;
            var data = new byte[k]; Array.Copy(full, 223 - k, data, 0, k);
            OnFrame?.Invoke(data, n);
        }
    }

    /// <summary>Audio (FM discriminator output) to AX100 ASM+Golay frames at a given baud rate.</summary>
    public sealed class Ax100AudioReceiver
    {
        private readonly FskSymbolClock _clock; private readonly Ax100Deframer _de = new();
        public Action<byte[], int>? OnFrame { get => _de.OnFrame; set => _de.OnFrame = value; }
        public int FramesGood => _de.FramesGood;
        public Ax100AudioReceiver(double sampleRate, double baud) { _clock = new FskSymbolClock(sampleRate, baud); _clock.OnSymbol = _de.PushSoft; }
        public void Process(ReadOnlySpan<float> audio) => _clock.Push(audio);
    }
}

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// AX100 "Reed-Solomon" mode (GOMX-3, TW-1B/C, CA03...): the bit stream is G3RUH-scrambled (1 + x^12 + x^17) but not NRZI; after the descrambler comes
    /// the sync word 0x930B51DE, one length byte (total bytes that follow, parity included) and a shortened conventional-basis Reed-Solomon (255,223)
    /// codeword with no CCSDS scrambler. Confirmed on real TW-1B, TW-1C, CA03 and GOMX-3 recordings.
    /// </summary>
    public sealed class Ax100RsDeframer
    {
        private const uint Asm = 0x930B51DE;
        private readonly Ccsds.ReedSolomon _rs = new();
        private uint _sr; private uint _lfsr;
        private int _state, _got, _len, _bitInByte, _curByte; private byte[] _buf = new byte[256];
        public Action<byte[], int>? OnFrame;
        public int FramesGood, FramesBad, SyncHits;

        public void PushSoft(float s) => PushBit(s > 0);

        public void PushBit(bool raw)
        {
            var inBit = raw ? 1u : 0u;
            var bit = (((_lfsr >> 16) ^ (_lfsr >> 11) ^ inBit) & 1) != 0;       // self-synchronising descrambler
            _lfsr = ((_lfsr << 1) | inBit) & 0x1FFFF;
            _sr = (_sr << 1) | (bit ? 1u : 0u);
            switch (_state)
            {
                case 0:
                    if (System.Numerics.BitOperations.PopCount(_sr ^ Asm) <= 3) { _state = 1; _got = 0; _bitInByte = 0; _curByte = 0; SyncHits++; }
                    break;
                case 1:
                    _curByte = (_curByte << 1) | (bit ? 1 : 0);
                    if (++_bitInByte == 8)
                    {
                        _len = _curByte; _bitInByte = 0; _curByte = 0;
                        if (_len < 33) _state = 0; else { _state = 2; _got = 0; _buf = new byte[_len]; }
                    }
                    break;
                default:
                    _curByte = (_curByte << 1) | (bit ? 1 : 0);
                    if (++_bitInByte == 8) { _buf[_got++] = (byte)_curByte; _bitInByte = 0; _curByte = 0; }
                    if (_got == _len) { Finish(); _state = 0; _sr = 0; }
                    break;
            }
        }

        private void Finish()
        {
            var k = _len - 32; var full = new byte[255];
            Array.Copy(_buf, 0, full, 223 - k, _len);
            var n = _rs.Decode(full);
            if (n < 0 || !Ax100Deframer.PaddingIntact(full, 223 - k)) { FramesBad++; return; }
            FramesGood++;
            var data = new byte[k]; Array.Copy(full, 223 - k, data, 0, k);
            OnFrame?.Invoke(data, n);
        }
    }

    public sealed class Ax100RsAudioReceiver
    {
        private readonly FskSymbolClock _clock; private readonly Ax100RsDeframer _de = new();
        public Action<byte[], int>? OnFrame { get => _de.OnFrame; set => _de.OnFrame = value; }
        public int FramesGood => _de.FramesGood;
        public Ax100RsAudioReceiver(double sampleRate, double baud) { _clock = new FskSymbolClock(sampleRate, baud); _clock.OnSymbol = _de.PushSoft; }
        public void Process(ReadOnlySpan<float> audio) => _clock.Push(audio);
    }
}

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// GomSpace NanoCom U482C frames (GOMX-1, ATHENOXAT-1, AU02, AU03, CZ02): AFSK at 4800 baud on a 3600 Hz audio carrier, tones 2400 Hz = 1 and 4800 Hz = 0.
    /// Layout (from the public descriptions of the radio): preamble of 0x55, sync word 0xC3AA6655, a 24-bit extended Golay(24,12) header whose low byte is the
    /// length of what follows and whose bits 8..10 say whether the payload is convolutionally coded, CCSDS-scrambled (restarting at the first payload byte)
    /// and Reed-Solomon coded (CCSDS (255,223), conventional basis, shortened, 32 parity bytes). No CRC: integrity comes from Golay and RS. The payload is a CSP packet.
    /// Because some satellites send wrong flags, the frame is also tried with the flags forced.
    /// </summary>
    public sealed class U482cDeframer
    {
        private const uint Sync = 0xC3AA6655;
        private readonly Ccsds.ReedSolomon _rs = new();
        private uint _sr; private int _state, _got, _len, _flags, _bitInByte, _curByte; private uint _golay; private bool _inverted; private byte[] _buf = new byte[256];
        public Action<byte[], int>? OnFrame;
        public Action<byte[], int>? OnRaw;          // every frame body exactly as received after the header (diagnostics)
        public Action<byte[], int>? OnUnverified;   // frames sent without Reed-Solomon: no check is possible, the caller judges them (flags passed)
        public int FramesGood, FramesBad, SyncHits, LastFlags = -1, LastLen = -1;

        public void PushSoft(float s) => PushBit(s > 0);

        public void PushBit(bool bit)
        {
            _sr = (_sr << 1) | (bit ? 1u : 0u);
            switch (_state)
            {
                case 0:
                    {
                        var d = System.Numerics.BitOperations.PopCount(_sr ^ Sync); var di = 32 - d;
                        if (d <= 3 || di <= 3) { _inverted = di < d; _state = 1; _got = 0; _golay = 0; SyncHits++; }
                        break;
                    }
                case 1:
                    _golay = (_golay << 1) | ((bit ^ _inverted) ? 1u : 0u);
                    if (++_got == 24)
                    {
                        var d = Golay24.Decode(_golay, out _);
                        if (d < 0) { _state = 0; FramesBad++; break; }
                        _len = d & 0xff; _flags = d >> 8; LastFlags = _flags; LastLen = _len;
                        if (_len < 33 || _len > 255) { _state = 0; break; }
                        _state = 2; _got = 0; _bitInByte = 0; _curByte = 0; _buf = new byte[_len];
                    }
                    break;
                default:
                    _curByte = (_curByte << 1) | ((bit ^ _inverted) ? 1 : 0);
                    if (++_bitInByte == 8) { _buf[_got++] = (byte)_curByte; _bitInByte = 0; _curByte = 0; }
                    if (_got == _len) { Finish(); _state = 0; _sr = 0; }
                    break;
            }
        }

        private bool TryRs(byte[] data, bool scramble, out byte[] outData, out int fixedBytes)
        {
            outData = Array.Empty<byte>(); fixedBytes = -1;
            var b = (byte[])data.Clone(); if (scramble) Ccsds.Randomize(b);
            var k = b.Length - 32; if (k < 1) return false;
            var full = new byte[255]; Array.Copy(b, 0, full, 223 - k, b.Length);
            var n = _rs.Decode(full);
            if (n < 0 || !Ax100Deframer.PaddingIntact(full, 223 - k)) return false;
            outData = new byte[k]; Array.Copy(full, 223 - k, outData, 0, k); fixedBytes = n; return true;
        }

        private static int Parity(int x) => System.Numerics.BitOperations.PopCount((uint)x) & 1;

        /// <summary>Hard-decision Viterbi for a rate 1/2, constraint length 7 code with the two given generators (bit 0 of a generator = the newest input bit when <paramref name="newestIsLsb"/>).</summary>
        internal static byte[]? ViterbiHard(byte[] coded, int ga, int gb, bool newestIsLsb) => ViterbiHard(coded, ga, gb, newestIsLsb, out _);
        internal static byte[]? ViterbiHard(byte[] coded, int ga, int gb, bool newestIsLsb, out int pathMetric)
        {
            pathMetric = int.MaxValue;
            var nBits = coded.Length * 8 / 2; if (nBits < 16) return null;
            var sym = new int[nBits];
            for (var i = 0; i < nBits; i++) { var a = coded[(2 * i) / 8] >> (7 - (2 * i) % 8) & 1; var b = coded[(2 * i + 1) / 8] >> (7 - (2 * i + 1) % 8) & 1; sym[i] = (a << 1) | b; }
            int Out(int reg) => (Parity(reg & ga) << 1) | Parity(reg & gb);
            if (!newestIsLsb) { var ra = Rev(ga); var rb = Rev(gb); ga = ra; gb = rb; }
            var metric = new int[64]; Array.Fill(metric, 1 << 20); metric[0] = 0;
            var from = new byte[nBits, 64]; var bitIn = new byte[nBits, 64];
            for (var t = 0; t < nBits; t++)
            {
                var nm = new int[64]; Array.Fill(nm, 1 << 20);
                for (var st = 0; st < 64; st++)
                {
                    if (metric[st] >= 1 << 20) continue;
                    for (var u = 0; u < 2; u++)
                    {
                        var reg = (st << 1 | u) & 0x7f; var o = Out(reg); var ns = reg & 0x3f;
                        var m = metric[st] + System.Numerics.BitOperations.PopCount((uint)(o ^ sym[t]));
                        if (m < nm[ns]) { nm[ns] = m; from[t, ns] = (byte)st; bitIn[t, ns] = (byte)u; }
                    }
                }
                metric = nm;
            }
            var best = 0; for (var st = 1; st < 64; st++) if (metric[st] < metric[best]) best = st;
            pathMetric = metric[best];
            var bits = new byte[nBits]; var cur = best;
            for (var t = nBits - 1; t >= 0; t--) { bits[t] = bitIn[t, cur]; cur = from[t, cur]; }
            var outBytes = new byte[nBits / 8];
            for (var i = 0; i < outBytes.Length * 8; i++) outBytes[i / 8] |= (byte)(bits[i] << (7 - i % 8));
            return outBytes;
        }
        private static int Rev(int g) { var r = 0; for (var i = 0; i < 7; i++) if ((g >> i & 1) != 0) r |= 1 << (6 - i); return r; }

        private void Finish()
        {
            OnRaw?.Invoke(_buf, _flags);
            // the flags say convolutional code (bit 0), scrambler (bit 1) and RS (bit 2); try them first, then the other combinations
            var scr = new List<bool> { (_flags & 2) != 0, (_flags & 2) == 0 };
            if ((_flags & 1) == 0)
            {
                foreach (var sc in scr)
                    if (TryRs(_buf, sc, out var data, out var n)) { FramesGood++; OnFrame?.Invoke(data, n); return; }
            }
            else
            {
                foreach (var (ga, gb) in new[] { (0x6d, 0x4f), (0x4f, 0x6d) })
                    foreach (var lsb in new[] { true, false })
                    {
                        var dec = ViterbiHard(_buf, ga, gb, lsb); if (dec == null) continue;
                        var info = dec.AsSpan(0, Math.Max(0, Math.Min(dec.Length, _len / 2 - 1))).ToArray();
                        foreach (var sc in scr)
                            if (TryRs(info, sc, out var data, out var n)) { FramesGood++; OnFrame?.Invoke(data, n); return; }
                    }
            }
            if ((_flags & 4) == 0)
            {
                // no Reed-Solomon in this frame (convolutional code and scrambler only): nothing proves it, hand the bytes over for the caller to judge
                byte[]? info = _buf;
                if ((_flags & 1) != 0) { byte[]? bestDec = null; var bestM = int.MaxValue;
                    foreach (var (ga, gb) in new[] { (0x6d, 0x4f), (0x4f, 0x6d) })
                        foreach (var lsb in new[] { true, false }) { var dd = ViterbiHard(_buf, ga, gb, lsb, out var pm); if (dd != null && pm < bestM) { bestM = pm; bestDec = dd; } }
                    // a code that fits leaves almost no mismatches between the received symbols and the re-encoded path (random data leaves a quarter)
                    info = bestDec == null || bestM > _buf.Length * 8 / 8 ? null : bestDec.AsSpan(0, Math.Max(0, Math.Min(bestDec.Length, _len / 2 - 1))).ToArray(); }
                if (info != null) { if ((_flags & 2) != 0) Ccsds.Randomize(info); OnUnverified?.Invoke(info, _flags); return; }
            }
            FramesBad++;
        }
    }

    /// <summary>Audio (receiver output, any rate) of a U482C downlink: the 3600 Hz audio carrier is mixed to zero, low-passed, its phase differentiated (tones become ±1200 Hz) and the symbol clock recovered.</summary>
    public sealed class U482cAudioReceiver
    {
        private readonly int _rate; private readonly double[] _taps; private readonly FskSymbolClock _clock; private readonly U482cDeframer _de = new();
        private double _ph, _pr = 1, _pi; private readonly double[] _hr, _hi; private int _hp;
        public Action<byte[], int>? OnFrame { get => _de.OnFrame; set => _de.OnFrame = value; }
        public Action<byte[], int>? OnUnverified { get => _de.OnUnverified; set => _de.OnUnverified = value; }
        public Action<byte[], int>? OnRaw { get => _de.OnRaw; set => _de.OnRaw = value; }
        public int FramesGood => _de.FramesGood; public int SyncHits => _de.SyncHits; public int LastFlags => _de.LastFlags; public int LastLen => _de.LastLen;
        public double Carrier = 3600;
        public U482cAudioReceiver(double sampleRate, double cutoffRatio = 0.75, double carrier = 3600)
        {
            _rate = (int)sampleRate; Carrier = carrier;
            var n = 301; _taps = new double[n]; _hr = new double[n]; _hi = new double[n]; double sum = 0, fc = 3000.0 / sampleRate;
            for (var i = 0; i < n; i++) { var x = i - (n - 1) / 2.0; var s = Math.Abs(x) < 1e-9 ? 2 * fc : Math.Sin(2 * Math.PI * fc * x) / (Math.PI * x); _taps[i] = s * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (n - 1))); sum += _taps[i]; }
            for (var i = 0; i < n; i++) _taps[i] /= sum;
            _clock = new FskSymbolClock(sampleRate, 4800, cutoffRatio) { OnSymbol = _de.PushSoft };
        }
        public void Process(ReadOnlySpan<float> audio)
        {
            var o = new float[audio.Length]; var step = -2 * Math.PI * Carrier / _rate;
            for (var i = 0; i < audio.Length; i++)
            {
                _hr[_hp] = audio[i] * Math.Cos(_ph); _hi[_hp] = audio[i] * Math.Sin(_ph); _ph += step; if (_ph < -Math.PI) _ph += 2 * Math.PI;
                _hp = (_hp + 1) % _hr.Length;
                double ar = 0, ai = 0; var p = _hp; for (var k = 0; k < _taps.Length; k++) { ar += _hr[p] * _taps[k]; ai += _hi[p] * _taps[k]; if (++p == _hr.Length) p = 0; }
                o[i] = (float)Math.Atan2(ai * _pr - ar * _pi, ar * _pr + ai * _pi); _pr = ar; _pi = ai;
            }
            _clock.Push(o);
        }
    }
}
