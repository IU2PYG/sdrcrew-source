using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services
{
    // Finds which channels of a frequency range carry a signal, without decoding anything: a short IQ capture per
    // ~1.6 MHz window, averaged power spectrum (Welch, 1 kHz bins), then the power inside each channel is compared with
    // the window's noise floor. A whole 2 MHz range costs a few seconds, so the slow part - dsd-neo needing tens of
    // seconds to lock a DMR/P25 signal - is spent only on channels that really have a carrier.
    internal static class DvEnergyScan
    {
        public record Carrier(long FrequencyHz, double SnrDb);

        private const int SampleRate = 2_048_000;
        private const int FftSize = 2048;                 // 1 kHz bins
        private const double UsableHalfWidthHz = 800_000; // the dongle's filter rolls off beyond this
        private const double DcExclusionHz = 12_000;      // the RTL-SDR's DC spike
        private const double SettleSeconds = 0.5;         // tuner/AGC settling, discarded
        private const double CaptureSeconds = 3.0;    // long enough to catch the next over of a conversation
        private const int SegmentBlocks = 64;            // ~64 ms: a channel counts if ANY segment has the carrier (peak hold)
        private const double ThresholdDb = 8.0;           // channel power above the noise floor to count as a carrier
        private const double SkirtDb = 10.0;              // a channel this much weaker than an adjacent one is its skirt

        public static async Task<List<Carrier>> ScanAsync(
            int deviceIndex, long startHz, long endHz, long stepHz, int gain, int ppmError,
            Action<long>? windowStarting, CancellationToken token)
        {
            var channels = new List<long>();
            for (var f = startHz; f <= endHz; f += stepHz) channels.Add(f);

            // Plan the windows: each channel is measured in a window where it is inside the usable band and away from DC.
            var centers = new List<long>();
            long? BestCenter(long f)
            {
                long? best = null;
                foreach (var c in centers)
                {
                    var off = Math.Abs(f - c);
                    if (off < DcExclusionHz || off > UsableHalfWidthHz) continue;
                    if (best == null || off < Math.Abs(f - best.Value)) best = c;
                }
                return best;
            }
            foreach (var f in channels)
            {
                if (BestCenter(f) != null) continue;
                // first channel not yet covered: put it near the low edge of a new window; if the window's own DC hole
                // swallows later channels, they get a shifted window by this same loop
                var c = f + (long)(UsableHalfWidthHz - 100_000);
                if (c > endHz + 100_000) c = f + 150_000;
                centers.Add(c);
                if (BestCenter(f) == null) centers[^1] = f + 150_000;
            }
            centers.Sort();

            var carriers = new List<Carrier>();
            foreach (var center in centers)
            {
                token.ThrowIfCancellationRequested();
                windowStarting?.Invoke(center);
                var mine = channels.Where(f => BestCenter(f) == center).ToList();
                if (mine.Count == 0) continue;
                var spectrum = await CaptureSpectrumAsync(deviceIndex, center, gain, ppmError, token);
                if (spectrum == null) continue;
                carriers.AddRange(FindCarriers(spectrum, center, mine, stepHz));
            }
            return carriers.OrderBy(c => c.FrequencyHz).ToList();
        }

        // Power spectra of consecutive ~64 ms segments (each averaged over its blocks), DC bin at index FftSize/2 (fftshifted):
        // bin i is (i - FftSize/2) * 1 kHz from the centre.
        private static async Task<List<double[]>?> CaptureSpectrumAsync(int deviceIndex, long centerHz, int gain, int ppmError, CancellationToken token)
        {
            using var client = await RtlTcp.ConnectAsync(deviceIndex, token);
            var stream = client.GetStream();
            RtlTcp.Send(stream, RtlTcp.CmdSampleRate, SampleRate);
            RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, centerHz);
            if (gain > 0) { RtlTcp.Send(stream, RtlTcp.CmdGainMode, 1); RtlTcp.Send(stream, RtlTcp.CmdGain, gain * 10); }
            else RtlTcp.Send(stream, RtlTcp.CmdGainMode, 0);
            RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, ppmError);

            var block = new byte[FftSize * 2];
            var settleBlocks = (int)(SettleSeconds * SampleRate / FftSize);
            var measureBlocks = (int)(CaptureSeconds * SampleRate / FftSize);
            var window = new double[FftSize];
            for (var i = 0; i < FftSize; i++) window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FftSize - 1));
            var segments = new List<double[]>();
            var acc = new double[FftSize];
            var fft = new Complex[FftSize];

            for (var b = 0; b < settleBlocks + measureBlocks; b++)
            {
                await RtlTcp.ReadExactAsync(stream, block, token);
                if (b < settleBlocks) continue;
                double mi = 0, mq = 0;
                for (var i = 0; i < FftSize; i++) { mi += block[2 * i]; mq += block[2 * i + 1]; }
                mi /= FftSize; mq /= FftSize; // per-block DC removal flattens the dongle's centre spike
                for (var i = 0; i < FftSize; i++)
                    fft[i] = new Complex((block[2 * i] - mi) * window[i], (block[2 * i + 1] - mq) * window[i]);
                Fft.Forward(fft);
                for (var i = 0; i < FftSize; i++)
                {
                    var shifted = (i + FftSize / 2) % FftSize; // fftshift
                    acc[shifted] += fft[i].Real * fft[i].Real + fft[i].Imaginary * fft[i].Imaginary;
                }
                if ((b - settleBlocks + 1) % SegmentBlocks == 0)
                {
                    for (var i = 0; i < FftSize; i++) acc[i] /= SegmentBlocks;
                    segments.Add(acc);
                    acc = new double[FftSize];
                }
            }
            return segments;
        }

        private static List<Carrier> FindCarriers(List<double[]> segments, long centerHz, List<long> channels, long stepHz)
        {
            const double binHz = (double)SampleRate / FftSize;
            var half = FftSize / 2;
            var spectrum = new double[FftSize]; // mean over the whole capture, for the noise floor
            foreach (var seg in segments) for (var i = 0; i < FftSize; i++) spectrum[i] += seg[i] / segments.Count;

            // Noise floor: median bin power across the usable band, away from DC (robust against a few strong signals).
            var usable = new List<double>();
            for (var i = 0; i < FftSize; i++)
            {
                var off = Math.Abs((i - half) * binHz);
                if (off > UsableHalfWidthHz || off < DcExclusionHz) continue;
                usable.Add(spectrum[i]);
            }
            if (usable.Count == 0) return new List<Carrier>();
            usable.Sort();
            var noiseBin = Math.Max(usable[usable.Count / 2], 1e-12);

            // Peak (over the segments) power inside a channel of width stepHz centred at the given offset from the window centre.
            double ChannelPower(double offHz, out int bins)
            {
                var lo = (int)Math.Round((offHz - stepHz / 2.0) / binHz) + half;
                var hi = (int)Math.Round((offHz + stepHz / 2.0) / binHz) + half;
                lo = Math.Clamp(lo, 0, FftSize - 1);
                hi = Math.Clamp(hi, lo + 1, FftSize);
                double peak = 0;
                foreach (var seg in segments)
                {
                    double sum = 0;
                    for (var i = lo; i < hi; i++) sum += seg[i];
                    if (sum > peak) peak = sum;
                }
                bins = hi - lo;
                return peak;
            }

            var result = new List<Carrier>();
            foreach (var f in channels)
            {
                var off = f - centerHz;
                var power = ChannelPower(off, out var bins);
                var snr = 10 * Math.Log10(power / (noiseBin * bins));
                if (snr < ThresholdDb) continue;

                // skirt of a stronger neighbour rather than a signal of its own
                var skirt = false;
                foreach (var d in new[] { -stepHz, stepHz })
                {
                    var no = off + d;
                    if (Math.Abs(no) > UsableHalfWidthHz) continue;
                    var np = ChannelPower(no, out var nb);
                    var nsnr = 10 * Math.Log10(np / (noiseBin * nb));
                    if (nsnr - snr > SkirtDb) skirt = true;
                }
                if (!skirt) result.Add(new Carrier(f, snr));
            }
            return result;
        }
    }
}
