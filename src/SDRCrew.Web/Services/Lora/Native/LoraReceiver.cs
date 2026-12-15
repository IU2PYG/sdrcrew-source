using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.Lora.Native
{
    /// <summary>
    /// Takes one channel out of a wideband complex stream: shifts it to zero, low-pass filters it to about the LoRa bandwidth and resamples it to <c>os</c> times the bandwidth
    /// in one step (a windowed-sinc kernel evaluated at the fractional output positions).
    /// </summary>
    public sealed class LoraChannelizer
    {
        private const int Phases = 64;
        public event Action<Complex[], int>? Output;

        private readonly double _ratio; private readonly int _half, _klen, _pad; private readonly float[][] _kernel;
        private readonly double _wc, _ws;               // the oscillator step per input sample (cosine and sine of the phase increment)
        private float[] _hr, _hi; private int _count; private long _base;
        private double _next;                            // position (absolute input sample index) of the next output sample
        private readonly Complex[] _out = new Complex[1 << 15];

        /// <param name="inRate">input sample rate (Hz)</param><param name="offsetHz">channel centre relative to the middle of the input band</param>
        public LoraChannelizer(double inRate, double offsetHz, int bwHz, int os)
        {
            _ratio = inRate / (bwHz * (double)os); _wc = Math.Cos(-2 * Math.PI * offsetHz / inRate); _ws = Math.Sin(-2 * Math.PI * offsetHz / inRate);
            var fc = 0.55 * bwHz / inRate;                                   // cutoff as a fraction of the input rate
            _half = (int)Math.Ceiling(4 / (2 * fc)); if (_half < 2) _half = 2;
            var vw = System.Numerics.Vector<float>.Count; _klen = (2 * _half + vw - 1) / vw * vw; _pad = _klen + vw;
            _hr = new float[1 << 16]; _hi = new float[1 << 16]; _count = _pad; _base = -_pad;
            _kernel = new float[Phases][];
            for (var q = 0; q < Phases; q++)
            {
                var k = new float[_klen]; double sum = 0; var f = q / (double)Phases;
                for (var m = -_half + 1; m <= _half; m++)
                {
                    var t = m - f; var x = 2 * fc * t; var s = Math.Abs(x) < 1e-9 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);
                    var wnd = Math.Abs(t) >= _half ? 0 : 0.42 + 0.5 * Math.Cos(Math.PI * t / _half) + 0.08 * Math.Cos(2 * Math.PI * t / _half);
                    var v = 2 * fc * s * wnd; k[m + _half - 1] = (float)v; sum += v;
                }
                for (var i = 0; i < 2 * _half; i++) k[i] = (float)(k[i] / sum);
                _kernel[q] = k;
            }
            _next = 0;
        }

        public void ProcessU8(byte[] data, int length)
        {
            var n = length / 2; Reserve(n);
            for (var i = 0; i < n; i++) { Push((data[2 * i] - 127.5f) / 127.5f, (data[2 * i + 1] - 127.5f) / 127.5f); }
            Resample();
        }

        public void ProcessComplex(ReadOnlySpan<float> iq)
        {
            var n = iq.Length / 2; Reserve(n);
            for (var i = 0; i < n; i++) Push(iq[2 * i], iq[2 * i + 1]);
            Resample();
        }

        private void Reserve(int n)
        {
            if (_count + n <= _hr.Length) return;
            Array.Resize(ref _hr, Math.Max(_hr.Length * 2, _count + n)); Array.Resize(ref _hi, _hr.Length);
        }

        private double _pr = 1, _pi = 0; private int _sincePhaseFix;
        private void Push(float re, float im)
        {
            // rotate by the oscillator, which is advanced by a complex multiplication per sample (renormalised now and then)
            var c = (float)_pr; var s = (float)_pi;
            _hr[_count] = re * c - im * s; _hi[_count] = re * s + im * c; _count++;
            var nr = _pr * _wc - _pi * _ws; var ni = _pr * _ws + _pi * _wc; _pr = nr; _pi = ni;
            if (++_sincePhaseFix >= 2048) { var m = 1 / Math.Sqrt(_pr * _pr + _pi * _pi); _pr *= m; _pi *= m; _sincePhaseFix = 0; }
        }

        private void Resample()
        {
            var n = 0;
            while (true)
            {
                var fl = (long)Math.Floor(_next); var rel = (int)(fl - _base); var start = rel - _half + 1;
                if (start + _klen > _count) break;
                var q = (int)((_next - fl) * Phases); if (q >= Phases) q = Phases - 1;
                var k = _kernel[q]; var vr = System.Numerics.Vector<float>.Zero; var vi = System.Numerics.Vector<float>.Zero; var vw = System.Numerics.Vector<float>.Count;
                for (var m = 0; m < _klen; m += vw) { var kv = new System.Numerics.Vector<float>(k, m); vr += kv * new System.Numerics.Vector<float>(_hr, start + m); vi += kv * new System.Numerics.Vector<float>(_hi, start + m); }
                var ar = System.Numerics.Vector.Sum(vr); var ai = System.Numerics.Vector.Sum(vi);
                _out[n++] = new Complex(ar, ai); _next += _ratio;
                if (n == _out.Length) { Output?.Invoke(_out, n); n = 0; }
            }
            if (n > 0) Output?.Invoke(_out, n);
            // drop the history that can no longer be reached
            var keepFrom = (long)Math.Floor(_next) - _half - _klen; var drop = (int)Math.Max(0, keepFrom - _base);
            if (drop > 1 << 15) { Array.Copy(_hr, drop, _hr, 0, _count - drop); Array.Copy(_hi, drop, _hi, 0, _count - drop); _count -= drop; _base += drop; }
        }
    }

    /// <summary>
    /// Multi-channel, multi-spreading-factor LoRa receiver on a wideband IQ stream (the dongle's 8-bit IQ, or complex floats): one channelizer per channel and bandwidth, one demodulator per spreading factor.
    /// </summary>
    public sealed class LoraReceiver
    {
        public event Action<LoraPacket>? PacketReceived;
        public long Frames { get; private set; }
        public Action<string>? Trace { get; set; }
        public List<int>? DebugBins { set { foreach (var d in _demods) d.DebugBins = value; } }
        private readonly List<LoraChannelizer> _channelizers = new(); private readonly object _gate = new();
        private readonly List<LoraDemodulator> _demods = new();

        /// <param name="sampleRate">input IQ rate (Hz)</param><param name="centerHz">frequency of the middle of the input band</param>
        /// <param name="channelsHz">absolute channel centre frequencies</param><param name="bandwidthsHz">LoRa bandwidths to look for</param><param name="spreadingFactors">SF 5..12</param>
        /// <param name="syncWord">0x12 / 0x34 ..., 0 = any</param><param name="os">oversampling of the demodulator input (samples per chip)</param>
        public LoraReceiver(double sampleRate, double centerHz, IEnumerable<double> channelsHz, IEnumerable<int> bandwidthsHz, IEnumerable<int> spreadingFactors, int syncWord, int os = 4)
        {
            var sfs = spreadingFactors.Distinct().ToArray();
            foreach (var ch in channelsHz)
                foreach (var bw in bandwidthsHz.Distinct())
                {
                    if (Math.Abs(ch - centerHz) + bw / 2.0 > sampleRate / 2) continue;               // channel not inside the band
                    var demods = sfs.Select(sf => { var d = new LoraDemodulator(sf, bw, os, syncWord) { ChannelFrequencyHz = ch, CarrierHz = ch }; d.PacketReceived += p => { lock (_gate) { Frames++; PacketReceived?.Invoke(p); } }; d.Trace = l => Trace?.Invoke($"[{ch / 1e6:0.###}M SF{sf}/{bw / 1000.0:0.#}k] {l}"); return d; }).ToArray();
                    _demods.AddRange(demods);
                    var cz = new LoraChannelizer(sampleRate, ch - centerHz, bw, os);
                    cz.Output += (buf, n) => { foreach (var d in demods) d.Process(buf, n); };
                    _channelizers.Add(cz);
                }
        }

        public int ChannelCount => _channelizers.Count;
        /// <summary>The channels are independent, so they are worked on in parallel; packets are reported one at a time (from a worker thread).</summary>
        public void ProcessU8(byte[] data, int length)
        {
            if (_channelizers.Count == 1) _channelizers[0].ProcessU8(data, length);
            else System.Threading.Tasks.Parallel.ForEach(_channelizers, c => c.ProcessU8(data, length));
        }

        public void ProcessComplex(ReadOnlySpan<float> iq)
        {
            if (_channelizers.Count == 1) { _channelizers[0].ProcessComplex(iq); return; }
            var copy = iq.ToArray();
            System.Threading.Tasks.Parallel.ForEach(_channelizers, c => c.ProcessComplex(copy));
        }
    }
}
