using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.Vdl.Native
{
    /// <summary>The octets of one AVLC frame and how it was received.</summary>
    public sealed class VdlFrame
    {
        public byte[] Octets = Array.Empty<byte>();     // address fields, control, information (without the FCS)
        public bool CrcOk;
    }

    /// <summary>One burst: its frames, the Reed-Solomon work done and the signal quality.</summary>
    public sealed class VdlBurst
    {
        public long StartSample; public double FrequencyOffsetHz, UwScore; public int LengthBits, Blocks, CorrectedBytes, FailedBlocks;
        public List<VdlFrame> Frames = new();
        public byte[] RawBytes = Array.Empty<byte>();
    }

    /// <summary>
    /// VDL Mode 2 burst receiver (D8PSK, 10500 baud, 25 kHz channel), written from the ICAO / ETSI description: matched filter, search of the 16 symbol unique word by differential
    /// correlation (blind to the carrier offset), the phase steps -> Gray -> bits, descrambling from the 25 bit header (length with a (25,20) code), de-interleaving of the Reed-Solomon
    /// (255,249) blocks with erasures for the missing parity of the last block, and the HDLC framing of AVLC with its CRC.
    /// </summary>
    public sealed class VdlReceiver
    {
        public event Action<VdlBurst>? BurstReceived;
        public long Bursts { get; private set; }
        public double DetectionThreshold { get; set; } = 0.8;
        public bool Diagnostics { get; set; }
        public static bool MsbFirstBytes, PadFront, SymLsbFirst;
        /// <summary>Gain of the symbol timing loop (fraction of the early-late difference applied per symbol); 0 switches it off.</summary>
        public static double TimingGain = 0.0;
        public event Action<string>? Log;

        private readonly double _fs, _sps; private readonly Complex[] _taps, _ring; private int _ringPos;
        private readonly List<Complex> _y = new(); private long _base, _next;
        private bool _inPeak; private double _bestRho; private long _bestIdx;
        private readonly List<long> _pending = new();
        private const int HeaderSymbols = 16 + 12;
        private const int MaxSymbols = 16 + 22000;

        public VdlReceiver(double sampleRateHz, double rollOff = 0.6, bool matchedFilter = true)
        {
            _fs = sampleRateHz; _sps = sampleRateHz / VdlTables.SymbolRate;
            if (_sps < 3) throw new ArgumentException("at least 3 samples per symbol are needed");
            var n = (int)Math.Round(8 * _sps) | 1; _taps = new Complex[n]; _ring = new Complex[n]; double sum = 0;
            for (var k = 0; k < n; k++) { var t = (k - n / 2) / _sps; var h = Srrc(t, rollOff); _taps[k] = h; sum += h * h; }
            var norm = 1 / Math.Sqrt(sum); for (var k = 0; k < n; k++) _taps[k] *= norm;
            if (!matchedFilter) { for (var k = 0; k < n; k++) _taps[k] = k == n / 2 ? 1 : 0; }
        }

        private static double Srrc(double t, double a)
        {
            if (Math.Abs(t) < 1e-9) return 1 - a + 4 * a / Math.PI;
            if (Math.Abs(Math.Abs(4 * a * t) - 1) < 1e-9) return a / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(Math.PI / (4 * a)) + (1 - 2 / Math.PI) * Math.Cos(Math.PI / (4 * a)));
            return (Math.Sin(Math.PI * t * (1 - a)) + 4 * a * t * Math.Cos(Math.PI * t * (1 + a))) / (Math.PI * t * (1 - Math.Pow(4 * a * t, 2)));
        }

        public void Process(ReadOnlySpan<float> i, ReadOnlySpan<float> q)
        {
            for (var k = 0; k < i.Length; k++)
            {
                _ring[_ringPos] = new Complex(i[k], q[k]);
                Complex acc = 0; var idx = _ringPos; var n = _taps.Length;
                for (var j = 0; j < n; j++) { acc += _ring[idx] * _taps[j]; if (--idx < 0) idx = n - 1; }
                _ringPos = (_ringPos + 1) % n;
                _y.Add(acc);
            }
            Detect(); Complete(); Trim();
        }

        private Complex At(double p)
        {
            var i0 = (long)Math.Floor(p) - _base; var f = p - Math.Floor(p);
            if (i0 < 0 || i0 + 1 >= _y.Count) return Complex.Zero;                    // outside what has been received (a candidate at the very edge)
            return _y[(int)i0] * (1 - f) + _y[(int)i0 + 1] * f;
        }

        /// <summary>Differential correlation with the 15 phase steps of the unique word starting at the (fractional) position p, 0..1; for either sense of rotation (the sign tells which).</summary>
        private double Uw(double p, out int sign)
        {
            Complex c1 = 0, c2 = 0; double energy = 0; var prev = At(p);
            for (var k = 0; k < 15; k++)
            {
                var cur = At(p + (k + 1) * _sps); var d = cur * Complex.Conjugate(prev);
                var t = VdlTables.UniqueWordSteps[k] * Math.PI / 4;
                c1 += d * Complex.FromPolarCoordinates(1, -t); c2 += d * Complex.FromPolarCoordinates(1, t); energy += d.Magnitude; prev = cur;
            }
            if (energy < 1e-12) { sign = 1; return 0; }
            if (c1.Magnitude >= c2.Magnitude) { sign = 1; return c1.Magnitude / energy; }
            sign = -1; return c2.Magnitude / energy;
        }

        private void Detect()
        {
            if (_next < _base) _next = _base;
            var need = (int)(16 * _sps) + 4;
            while (_next + need < _base + _y.Count)
            {
                var r = Uw(_next, out _);
                if (r > DetectionThreshold)
                {
                    if (!_inPeak || r > _bestRho) { _bestRho = r; _bestIdx = _next; }
                    _inPeak = true;
                }
                else if (_inPeak && _next > _bestIdx + (long)(2 * _sps)) { _pending.Add(_bestIdx); _inPeak = false; _bestRho = 0; }
                _next++;
            }
        }

        private void Complete()
        {
            // every candidate is looked at; one that is still waiting for samples (a false alarm with a long length, say) must not hold back the ones behind it
            for (var idx = 0; idx < _pending.Count;)
            {
                var c = _pending[idx];
                var have = _base + _y.Count - c;
                if (have < (HeaderSymbols + 4) * _sps + 8) { idx++; continue; }
                // the header says how long the burst is; before that, wait for enough samples to read it
                var dec = Prepare(c, out var needSamples);
                if (dec == null) { _pending.RemoveAt(idx); continue; }
                if (have < needSamples + 8) { idx++; continue; }
                _pending.RemoveAt(idx);
                try { var b = dec(); if (b != null) { Bursts++; BurstReceived?.Invoke(b); } } catch (Exception ex) { if (Diagnostics) Log?.Invoke("VDL2: " + ex.Message); }
            }
        }

        private void Trim()
        {
            var keep = _next - 2; if (_pending.Count > 0) keep = Math.Min(keep, _pending[0] - 4);
            var drop = (int)Math.Max(0, keep - _base);
            if (drop > 30000) { _y.RemoveRange(0, drop); _base += drop; }
        }

        // ---------------------------------------------------------------------------------------------------------------------------------

        private Func<VdlBurst?>? Prepare(long cand, out double needSamples)
        {
            needSamples = 0;
            double p0 = cand, best = -1;
            var sign = 1; for (var d = -1.0; d <= 1.0; d += 0.125) { var r = Uw(cand + d, out var sg); if (r > best) { best = r; p0 = cand + d; sign = sg; } }
            // carrier offset: the average phase left over by the unique word
            Complex acc = 0; var prev = At(p0);
            for (var k = 0; k < 15; k++) { var cur = At(p0 + (k + 1) * _sps); acc += cur * Complex.Conjugate(prev) * Complex.FromPolarCoordinates(1, -sign * VdlTables.UniqueWordSteps[k] * Math.PI / 4); prev = cur; }
            var theta = Math.Atan2(acc.Imaginary, acc.Real);
            var bits = new List<byte>(); var scr = new VdlScrambler();
            var tpos = p0 + 15 * _sps;          // where the next symbol starts to be read (follows the clock drift when the timing loop is on)
            void Symbols(int from, int count)
            {
                for (var k = from; k < from + count; k++)
                {
                    var a = At(tpos); var bpos = tpos + _sps; var b = At(bpos);
                    if (TimingGain > 0)
                    {
                        var dl = 0.3 * _sps; var e = At(bpos - dl).Magnitude; var l = At(bpos + dl).Magnitude;
                        tpos = bpos + TimingGain * _sps * (l - e) / (l + e + 1e-12);
                    }
                    else tpos = bpos;
                    var ph = Math.Atan2((b * Complex.Conjugate(a)).Imaginary, (b * Complex.Conjugate(a)).Real) - theta;
                    if (sign < 0) ph = -ph;                                  // the other sense of rotation: mirror the steps
                    var step = ((int)Math.Round(ph / (Math.PI / 4)) % 8 + 8) % 8;
                    var v = VdlTables.Gray[step];
                    for (var j = 0; j < 3; j++) bits.Add((byte)(((v >> (SymLsbFirst ? j : 2 - j)) & 1) ^ scr.Next()));
                }
            }
            Symbols(15, 12);                                          // the 25 header bits (and two more)
            var w = 0; for (var i = 0; i < 25; i++) w = (w << 1) | bits[i];
            var len = VdlTables.DecodeHeader(w);
            if (Diagnostics) Log?.Invoke($"  candidate at {cand / _fs:0.000}s uw {best:0.00} sign {sign} offset {theta:0.00} header {Convert.ToString(w, 2).PadLeft(25, '0')} -> length {len}");
            if (len <= 0 || len > 131071) return null;
            var octets = (len + 7) / 8; var layout = Layout(octets);
            var totalBits = 25 + 8 * (octets + layout.fecOctets);
            var symbolsNeeded = 15 + (totalBits + 2) / 3 + 2;
            if (symbolsNeeded > MaxSymbols) return null;
            needSamples = (symbolsNeeded + 1) * _sps + (p0 - cand) + 4;
            return () =>
            {
                Symbols(27, symbolsNeeded - 27);
                return Finish(cand, p0, theta, best, len, octets, layout, bits);
            };
        }

        /// <summary>Block structure of a burst: data octets of each block and the parity octets of the last one.</summary>
        public static (int blocks, int lastData, int lastParity, int fecOctets) Layout(int dataOctets)
        {
            var blocks = (dataOctets + 248) / 249; var last = dataOctets - 249 * (blocks - 1);
            var par = last <= 2 ? 0 : last <= 30 ? 2 : last <= 67 ? 4 : 6;
            return (blocks, last, par, 6 * (blocks - 1) + par);
        }

        private VdlBurst? Finish(long cand, double p0, double theta, double score, int len, int octets, (int blocks, int lastData, int lastParity, int fecOctets) lay, List<byte> bits)
        {
            // octets, least significant bit first, after the 25 header bits
            var total = octets + lay.fecOctets; var wire = new byte[total];
            if (bits.Count < 25 + 8 * total) return null;
            for (var i = 0; i < total; i++) { var v = 0; for (var b = 0; b < 8; b++) v |= bits[25 + 8 * i + b] << (MsbFirstBytes ? 7 - b : b); wire[i] = (byte)v; }
            var data = new byte[lay.blocks][]; var par = new byte[lay.blocks][];
            for (var b = 0; b < lay.blocks; b++) { var n = b == lay.blocks - 1 ? lay.lastData : 249; data[b] = new byte[n]; par[b] = new byte[b == lay.blocks - 1 ? lay.lastParity : 6]; }
            var at = 0;
            for (var j = 0; j < 249; j++) for (var b = 0; b < lay.blocks; b++) if (j < data[b].Length) data[b][j] = wire[at++];
            for (var j = 0; j < 6; j++) for (var b = 0; b < lay.blocks; b++) if (j < par[b].Length) par[b][j] = wire[at++];
            var burst = new VdlBurst { StartSample = cand, UwScore = score, LengthBits = len, Blocks = lay.blocks, FrequencyOffsetHz = theta * _fs / (2 * Math.PI) * 0 + theta * VdlTables.SymbolRate / (2 * Math.PI) };
            var stream = new List<byte>();
            for (var b = 0; b < lay.blocks; b++)
            {
                var cw = new byte[255]; var padAt = PadFront ? 249 - data[b].Length : 0; Array.Copy(data[b], 0, cw, padAt, data[b].Length); Array.Copy(par[b], 0, cw, 249, par[b].Length);
                var erased = new List<int>(); for (var p = 249 + par[b].Length; p < 255; p++) erased.Add(p);
                var before = (byte[])cw.Clone();
                var fixedBytes = VdlReedSolomon.Decode(cw, erased);
                if (Diagnostics) Log?.Invoke($"    block {b}: data {data[b].Length} parity {par[b].Length} -> {(fixedBytes < 0 ? "FAILED" : fixedBytes + " fixed")} at [{string.Join(",", Enumerable.Range(0, 255).Where(i => before[i] != cw[i]))}]");
                if (fixedBytes < 0) { burst.FailedBlocks++; } else burst.CorrectedBytes += fixedBytes;
                // use the corrected bytes when the block could be corrected, the received ones otherwise
                stream.AddRange(fixedBytes >= 0 ? cw.Skip(PadFront ? 249 - data[b].Length : 0).Take(data[b].Length) : data[b]);
            }
            var bytes = stream.ToArray(); burst.RawBytes = bytes;
            burst.Frames = Hdlc(bytes, len);
            return burst;
        }

        /// <summary>HDLC framing of AVLC: flags 0x7E, a 0 inserted after five 1s, octets least significant bit first, FCS-16.</summary>
        public static List<VdlFrame> Hdlc(byte[] bytes, int lenBits)
        {
            var bits = new List<byte>(); for (var i = 0; i < Math.Min(lenBits, bytes.Length * 8); i++) bits.Add((byte)((bytes[i / 8] >> (i % 8)) & 1));
            var frames = new List<VdlFrame>(); var cur = new List<byte>(); var ones = 0; var inFrame = false; var hist = 0;
            foreach (var bit in bits)
            {
                hist = ((hist << 1) | bit) & 0xFF;
                if (hist == 0x7E)
                {
                    if (inFrame && cur.Count >= 8 + 11 * 8) AddFrame(frames, cur.Take(cur.Count - 7).ToList());   // seven bits of the closing flag are already in cur (its last 0 is the bit being read)
                    cur.Clear(); ones = 0; inFrame = true; continue;
                }
                if (!inFrame) continue;
                if (bit == 1) { ones++; cur.Add(1); if (ones >= 7) { cur.Clear(); inFrame = false; } }
                else { if (ones == 5) { ones = 0; continue; } ones = 0; cur.Add(0); }
            }
            return frames;
        }

        private static void AddFrame(List<VdlFrame> frames, List<byte> bits)
        {
            // the closing flag has been taken off; whole octets only
            var n = bits.Count / 8; if (n < 11) return;
            var o = new byte[n]; for (var i = 0; i < n; i++) { var v = 0; for (var b = 0; b < 8; b++) v |= bits[8 * i + b] << b; o[i] = (byte)v; }
            var ok = VdlCrc.Good(o);
            frames.Add(new VdlFrame { Octets = ok ? o[..^2] : o, CrcOk = ok });
        }
    }
}
