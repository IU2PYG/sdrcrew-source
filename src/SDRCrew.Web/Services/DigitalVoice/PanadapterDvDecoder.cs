using System;
using SDRCrew.Web.Services.Dsp;

namespace SDRCrew.Web.Services.DigitalVoice
{
    /// <summary>
    /// The native digital voice receivers (DMR, P25, NXDN, YSF, D-STAR, M17: <see cref="NativeDvPipeline"/>) fed from the raw I/Q of the Panadapter instead of from a dongle of their own:
    /// the channel under the VFO is mixed to zero, filtered, brought to 48 kHz and handed to the pipeline. It shares the dongle with the Panadapter, so a repeater heard in FM can be decoded
    /// without stopping the spectrum. Events (who talks to whom) and the decoded voice (8 kHz mono) come back through the two callbacks.
    /// </summary>
    public sealed class PanadapterDvDecoder
    {
        private const int MidRate = 64_000;
        private readonly object _gate = new();
        private readonly int _inputRate;
        private readonly ChannelDownconverter _down;
        private readonly NativeDvPipeline _pipe;
        private readonly CarrierCentering _centring = new();
        private double _offsetHz;
        private readonly double _step;                 // input samples (at the downconverter's output rate) per 48 kHz sample
        private float[] _re = new float[0], _im = new float[0];
        // cubic interpolation state: the last samples of the previous block, and the fractional read position
        private float _a0, _a1, _a2, _b0, _b1, _b2; private double _pos;
        private readonly System.Collections.Generic.List<float> _outRe = new(), _outIm = new();

        public NativeDvPipeline Pipeline => _pipe;

        /// <summary>Diagnostics only: the 48 kHz complex baseband handed to the receivers (the probe writes it out to feed another decoder with the same signal).</summary>
        public Action<float[], float[]>? BasebandTap;

        public long Frames => _pipe.DmrFrames + _pipe.P25Frames + _pipe.NxdnFrames + _pipe.YsfFrames + _pipe.DStarFrames + _pipe.M17Frames;

        /// <param name="inputRate">Sample rate of the I/Q blocks (the Panadapter's capture rate).</param>
        /// <param name="offsetHz">VFO frequency minus the dongle's centre frequency.</param>
        public PanadapterDvDecoder(int inputRate, double offsetHz, Action<string> eventLine, Action<short[]> audio)
        {
            _inputRate = inputRate;
            _offsetHz = offsetHz;
            var boxcar = Math.Max(1, inputRate / MidRate);
            _down = new ChannelDownconverter(inputRate, offsetHz, boxcar, 1, 7_500, 127);
            _step = _down.OutputRate / (double)NativeDvPipeline.SampleRateHz;
            // a DMR call is reported once per call (a header is repeated in every superframe), in the same words the Digital Voice tab uses
            var seen = new System.Collections.Generic.Dictionary<int, (uint Tgt, uint Src, DateTime At)>();
            _pipe = new NativeDvPipeline(eventLine, (slot, tgt, src) =>
            {
                if (src == 0) return;
                var now = DateTime.Now;
                if (seen.TryGetValue(slot, out var prev) && prev.Src == src && prev.Tgt == tgt && now - prev.At < TimeSpan.FromSeconds(3)) { seen[slot] = (tgt, src, now); return; }
                seen[slot] = (tgt, src, now);
                eventLine($"DMR TGT: {tgt:D8}; SRC: {src:D8}; CC: {_pipe?.ColourCode ?? 0:D2}; Group;  Slot {slot}");
            }, audio);
        }

        /// <summary>The VFO moved: follows it without breaking the phase of the mixer (the receivers keep their state, a new channel simply stops decoding for a moment).</summary>
        public void SetOffsetHz(double offsetHz)
        {
            lock (_gate)
            {
                if (Math.Abs(offsetHz - _offsetHz) > 1) _centring.Reset();      // another channel: its carrier error is not the one found so far
                _offsetHz = offsetHz; _down.SetOffsetHz(offsetHz + _centring.CorrectionHz);
            }
        }

        /// <summary>How far the carrier heard is from the VFO (found and removed automatically).</summary>
        public double CorrectionHz => _centring.CorrectionHz;

        /// <summary>One block of the Panadapter's raw I/Q (unsigned 8 bit, interleaved) with its length in I/Q pairs.</summary>
        public void ProcessIq(byte[] iq, int frames)
        {
            lock (_gate)
            {
                var need = frames / Math.Max(1, _inputRate / MidRate) + 4;
                if (_re.Length < need) { _re = new float[need]; _im = new float[need]; }
                var n = _down.Process(iq, frames, _re, _im);
                if (n == 0) return;
                _outRe.Clear(); _outIm.Clear();
                Resample(n);
                if (_outRe.Count > 0) BasebandTap?.Invoke(_outRe.ToArray(), _outIm.ToArray());
                if (_outRe.Count > 0 && _centring.Process(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_outRe), System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_outIm))) _down.SetOffsetHz(_offsetHz + _centring.CorrectionHz);   // moves the next block
                if (_outRe.Count > 0) _pipe.Process(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_outRe), System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_outIm));
            }
        }

        // 64 kHz -> 48 kHz with a cubic (Catmull-Rom) interpolation; the signal is already low-passed to 7.5 kHz so the interpolation error stays far below the noise.
        private void Resample(int n)
        {
            // virtual input x[-3..n-1]: the three carried-over samples first
            float X(float[] cur, float c0, float c1, float c2, int i) => i >= 0 ? cur[i] : i == -1 ? c2 : i == -2 ? c1 : c0;
            while (true)
            {
                var i0 = (int)Math.Floor(_pos); var t = (float)(_pos - i0);
                if (i0 + 2 >= n) break;                                  // needs two samples ahead
                float Cubic(float[] cur, float c0, float c1, float c2)
                {
                    var p0 = X(cur, c0, c1, c2, i0 - 1); var p1 = X(cur, c0, c1, c2, i0); var p2 = X(cur, c0, c1, c2, i0 + 1); var p3 = X(cur, c0, c1, c2, i0 + 2);
                    return p1 + 0.5f * t * (p2 - p0 + t * (2 * p0 - 5 * p1 + 4 * p2 - p3 + t * (3 * (p1 - p2) + p3 - p0)));
                }
                _outRe.Add(Cubic(_re, _a0, _a1, _a2)); _outIm.Add(Cubic(_im, _b0, _b1, _b2));
                _pos += _step;
            }
            _a0 = _re[n - 3 >= 0 ? n - 3 : 0]; _a1 = _re[n - 2 >= 0 ? n - 2 : 0]; _a2 = _re[n - 1];
            _b0 = _im[n - 3 >= 0 ? n - 3 : 0]; _b1 = _im[n - 2 >= 0 ? n - 2 : 0]; _b2 = _im[n - 1];
            _pos -= n;
        }
    }
}
