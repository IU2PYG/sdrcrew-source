using System;
using System.Numerics;

namespace SDRCrew.Web.Services.Dab
{
    /// <summary>
    /// A sub-second "is there a DAB signal here at all?" check on the first samples of a channel, used by the channel sweep to
    /// give up on empty channels after ~1 s instead of waiting for the engine's full lock acquisition (~4.5 s each).
    ///
    /// What it looks for is the one thing only a DAB multiplex has and noise, interference and other services do not: the
    /// NULL SYMBOL, a ~1.3 ms stretch of silence that opens every 96 ms transmission frame (196 608 samples at 2.048 MS/s).
    /// It folds the power envelope of four frames on the frame period (averaging the four, which makes the dip stand out)
    /// and measures how deep the sharpest ~2 000-sample hollow is compared with the stretches right before and after it.
    /// Comparing with the immediate flanks, not with the whole frame, removes the receiver's slow power drift.
    ///
    /// It runs INSIDE the engine's own connection, on a non-consuming peek of the samples the engine reads anyway (see
    /// DabEngine.CheckForNullSymbolFirst). An earlier version opened a separate connection first; the engine that followed it
    /// then failed to lock a weak multiplex (6A) three times out of three, so the check must not touch the dongle or the
    /// hub in any other way than reading the same stream.
    ///
    /// Why it is safe as a NEGATIVE filter (a missed multiplex is worse than a slow scan): measured live on all 38 Band III
    /// channels, three passes each, really empty channels read 0.6-1.3 dB, the five decodable multiplexes 4.3-9.5 dB and the
    /// weakest real one ever seen (an occasionally-decodable multiplex) a steady ~2.5 dB. At an SNR of 0 dB the null would
    /// still be a 3 dB hollow. The threshold is 1.5 dB. A false "present" (interference, a strong neighbour's own null)
    /// only costs a normal full probe, and the sweep never applies this to a channel already in the saved station list.
    /// </summary>
    public static class DabChannelPrefilter
    {
        private const int FrameSamples = 196_608;      // transmission frame TF, mode I, at 2.048 MS/s
        private const int FoldFrames = 4;
        private const int SettleSamples = 300_000;     // ~0.15 s after the retune: tuner PLL / gain settling, ignored
        private const int BlockSamples = 128;          // envelope resolution
        private const int BlocksPerFrame = FrameSamples / BlockSamples; // 1536
        private const int NullBlocks = 16;             // hollow window: 2 048 samples of the ~2 656-sample null

        /// <summary>Samples that must be peeked (from the start of the stream) for <see cref="Analyze"/>.</summary>
        public const int RequiredSamples = SettleSamples + FrameSamples * FoldFrames;

        /// <summary>Hollow depth (dB) at or above which a channel is treated as "may carry DAB".</summary>
        public const double PresentThresholdDb = 1.5;

        /// <summary>Hollow depth in dB of the folded power envelope of the first <see cref="RequiredSamples"/> samples.</summary>
        public static double Analyze(Complex[] samples)
        {
            if (samples.Length < RequiredSamples) throw new ArgumentException("not enough samples");
            var count = FrameSamples * FoldFrames;

            // Remove the DC offset of the dongle (a constant spike would only add a floor under the dip).
            double meanI = 0, meanQ = 0;
            for (var i = 0; i < count; i++) { meanI += samples[SettleSamples + i].Real; meanQ += samples[SettleSamples + i].Imaginary; }
            meanI /= count; meanQ /= count;

            // Power per 128-sample block, folded onto one frame period.
            var folded = new double[BlocksPerFrame];
            for (var frame = 0; frame < FoldFrames; frame++)
            {
                for (var b = 0; b < BlocksPerFrame; b++)
                {
                    double sum = 0;
                    var start = SettleSamples + frame * FrameSamples + b * BlockSamples;
                    for (var k = 0; k < BlockSamples; k++)
                    {
                        var di = samples[start + k].Real - meanI;
                        var dq = samples[start + k].Imaginary - meanQ;
                        sum += di * di + dq * dq;
                    }
                    folded[b] += sum / BlockSamples;
                }
            }

            // Sharpest hollow of NullBlocks consecutive blocks (circular) against the NullBlocks blocks right before and
            // right after it; the null symbol has steep edges on both sides, slow power drift does not.
            var prefix = new double[BlocksPerFrame * 3 + 1]; // the folded frame repeated 3x so every window is contiguous
            for (var i = 0; i < prefix.Length - 1; i++) prefix[i + 1] = prefix[i] + folded[i % BlocksPerFrame];
            double Sum(int from) => prefix[from + NullBlocks] - prefix[from];

            double best = 0;
            for (var b = BlocksPerFrame; b < BlocksPerFrame * 2; b++)
            {
                var hollow = Sum(b) / NullBlocks;
                var flanks = (Sum(b - NullBlocks) + Sum(b + NullBlocks)) / (2.0 * NullBlocks);
                if (hollow <= 0 || flanks <= 0) continue;
                var depth = 10 * Math.Log10(flanks / hollow);
                if (depth > best) best = depth;
            }
            return best;
        }

        /// <summary>
        /// Where the null symbol sits, found the same way as <see cref="Analyze"/> (power folded over four frames) but with a window as long
        /// as the real null (2 656 samples) and 32-sample resolution. Works for a weak multiplex whose null is only a shallow hollow in a
        /// single frame (the classic "power falls below 40 % of the average" search needs a deep one).
        /// Returns the depth in dB and the index, within <paramref name="samples"/>, of the first sample AFTER a null (the start of the
        /// phase reference symbol).
        /// </summary>
        public static (double DepthDb, int NullEndIndex) Locate(Complex[] samples)
        {
            if (samples.Length < RequiredSamples) throw new ArgumentException("not enough samples");
            const int block = 32;
            const int blocksPerFrame = FrameSamples / block;      // 6144
            const int nullBlocks = 83;                            // 2 656 samples
            var count = FrameSamples * FoldFrames;

            double meanI = 0, meanQ = 0;
            for (var i = 0; i < count; i++) { meanI += samples[SettleSamples + i].Real; meanQ += samples[SettleSamples + i].Imaginary; }
            meanI /= count; meanQ /= count;

            var folded = new double[blocksPerFrame];
            for (var frame = 0; frame < FoldFrames; frame++)
                for (var b = 0; b < blocksPerFrame; b++)
                {
                    double sum = 0;
                    var start = SettleSamples + frame * FrameSamples + b * block;
                    for (var k = 0; k < block; k++)
                    {
                        var di = samples[start + k].Real - meanI; var dq = samples[start + k].Imaginary - meanQ;
                        sum += di * di + dq * dq;
                    }
                    folded[b] += sum / block;
                }

            var prefix = new double[blocksPerFrame * 3 + 1];
            for (var i = 0; i < prefix.Length - 1; i++) prefix[i + 1] = prefix[i] + folded[i % blocksPerFrame];
            double Sum(int from, int n) => prefix[from + n] - prefix[from];

            double best = 0; var bestBlock = 0;
            for (var b = blocksPerFrame; b < blocksPerFrame * 2; b++)
            {
                var hollow = Sum(b, nullBlocks) / nullBlocks;
                var flanks = (Sum(b - nullBlocks, nullBlocks) + Sum(b + nullBlocks, nullBlocks)) / (2.0 * nullBlocks);
                if (hollow <= 0 || flanks <= 0) continue;
                var depth = 10 * Math.Log10(flanks / hollow);
                if (depth > best) { best = depth; bestBlock = b - blocksPerFrame; }
            }
            // first occurrence after the settling period: null start = bestBlock * 32, its end 2 656 samples later
            return (best, SettleSamples + bestBlock * block + 2_656);
        }
    }
}
