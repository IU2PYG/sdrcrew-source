using System;
using System.Collections.Generic;
using System.Linq;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// "CCSDS concatenated" telemetry (BY70-1, KS-1Q...): soft symbols (optionally differentially precoded) -> convolutional code rate 1/2 K=7 -> sync marker
    /// 1ACFFC1D -> CCSDS pseudo-random sequence -> shortened Reed-Solomon (255,223) in either basis. The pairing of the symbols, their order and polarity
    /// are not known to the receiver, so all the eight cases are tried on the stream and the one that yields frames wins (as in the LRPT receiver).
    /// </summary>
    public sealed class CcsdsConcatDecoder
    {
        /// <summary>Differential decoding of the soft symbols before the convolutional decoder (rare).</summary>
        public bool Differential;
        /// <summary>NRZ-M (differential) decoding of the bits after the Viterbi decoder, as in LRPT.</summary>
        public bool PostDifferential;
        public bool DualBasis;
        /// <summary>Data bytes in a frame; the codeword on the air is this plus 32 parity bytes.</summary>
        public int FrameSize = 223;
        /// <summary>No Reed-Solomon: the frame is the FrameSize bytes after the marker (LilacSat-1 / BY02 style); the marker must then match almost exactly.</summary>
        public bool NoRs;
        /// <summary>Interleaving depth of the Reed-Solomon code words (1 = a single, possibly shortened one; 4 = the 1020 bytes of GOES HRIT / LRPT, data = 4 x 223).</summary>
        public int Depth = 1;
        /// <summary>The cases (see <see cref="Decode"/>: bit 0 = pair offset, 1 = swap, 2 = invert first, 3 = invert second) to try; all 16 when null.</summary>
        public int[]? Cases;
        /// <summary>Convolutional code punctured to rate 3/4 (FengYun-3 AHRPT): per three input bits the transmitted coded bits are X1 Y1 Y2 X3. The cases then also carry the puncturing phase (bit 4 = start two soft values later), the inversion of the second code branch (bit 5) and the exchange of the two branches (bit 6).</summary>
        public bool Rate34;
        /// <summary>Sync marker searched in the decoded bits (the CCSDS one unless the mission has its own, as CloudSat and Coriolis do).</summary>
        public uint Asm = Ccsds.Asm;
        /// <summary>Remove the CCSDS pseudo-random sequence from the frame body (false for the few missions that do not use it).</summary>
        public bool Derandomize = true;
        private static readonly Ccsds.ReedSolomon Rs = new();
        public sealed record Result(byte[] Data, int Corrected, int Case, long BitPosition);

        /// <summary>
        /// Frames from a stream with no convolutional code (soft symbols straight from the demodulator, one per bit for BPSK or two per symbol, I then Q, for QPSK).
        /// The cases tried are the QPSK phase ambiguities (swap, invert I, invert Q: bits 0-2); a BPSK stream has only the polarity, which the marker search covers.
        /// </summary>
        public List<Result> DecodeUncoded(IReadOnlyList<float> soft, bool qpsk)
        {
            var best = new List<Result>(); var bestCase = -1;
            foreach (var c in Cases ?? (qpsk ? Enumerable.Range(0, 8).ToArray() : new[] { 0 }))
            {
                byte[] bits;
                if (qpsk)
                {
                    var swap = (c & 1) != 0; var flipA = (c & 2) != 0; var flipB = (c & 4) != 0; var n = soft.Count / 2 * 2; bits = new byte[n];
                    for (var i = 0; i < n; i += 2)
                    {
                        float a = soft[i], b = soft[i + 1]; if (swap) (a, b) = (b, a); if (flipA) a = -a; if (flipB) b = -b;
                        bits[i] = (byte)(a > 0 ? 1 : 0); bits[i + 1] = (byte)(b > 0 ? 1 : 0);
                    }
                }
                else { bits = new byte[soft.Count]; for (var i = 0; i < bits.Length; i++) bits[i] = (byte)(soft[i] > 0 ? 1 : 0); }
                if (PostDifferential) for (var i = bits.Length - 1; i > 0; i--) bits[i] ^= bits[i - 1];
                var found = Frames(bits, c);
                if (found.Count > best.Count) { best = found; bestCase = c; }
            }
            return best;
        }

        public List<Result> Decode(IReadOnlyList<float> soft)
        {
            var s = new float[soft.Count];
            for (var i = 0; i < s.Length; i++) s[i] = soft[i];
            if (Differential) { var d = new float[s.Length]; for (var i = 1; i < s.Length; i++) d[i] = s[i] * s[i - 1]; s = d; }
            var best = new List<Result>(); var bestCase = -1;
            foreach (var c in Cases ?? Enumerable.Range(0, Rate34 ? 128 : 16).ToArray())
            {
                var off = c & 1; var swap = (c & 2) != 0; var flipA = (c & 4) != 0; var flipB = (c & 8) != 0;
                var n = (s.Length - off) / 2 * 2; if (n < 400) continue;
                var v = new float[n];
                for (var i = 0; i < n; i += 2)
                {
                    float a = s[off + i], b = s[off + i + 1];
                    if (swap) (a, b) = (b, a);
                    if (flipA) a = -a; if (flipB) b = -b;
                    v[i] = a; v[i + 1] = b;
                }
                if (Rate34) v = Depuncture34(v, (c & 16) != 0 ? 2 : 0, (c & 32) != 0, (c & 64) != 0);
                var bits = Ccsds.Conv.Decode(v);
                if (PostDifferential) for (var i = bits.Length - 1; i > 0; i--) bits[i] ^= bits[i - 1];
                var found = Frames(bits, c);
                if (found.Count > best.Count) { best = found; bestCase = c; }
            }
            return best;
        }

        /// <summary>Soft values in transmission order (X1 Y1 Y2 X3 per three input bits) to the full-rate pair stream with erasures (0) where the code was punctured.</summary>
        private static float[] Depuncture34(float[] v, int start, bool invertY, bool swapXY)
        {
            var blocks = (v.Length - start) / 4; var o = new float[blocks * 6];
            for (var k = 0; k < blocks; k++)
            {
                float x1 = v[start + 4 * k], y1 = v[start + 4 * k + 1], y2 = v[start + 4 * k + 2], x3 = v[start + 4 * k + 3];
                if (invertY) { y1 = -y1; y2 = -y2; }
                if (swapXY) { o[6 * k] = y1; o[6 * k + 1] = x1; o[6 * k + 2] = y2; o[6 * k + 3] = 0; o[6 * k + 4] = 0; o[6 * k + 5] = x3; }
                else { o[6 * k] = x1; o[6 * k + 1] = y1; o[6 * k + 2] = 0; o[6 * k + 3] = y2; o[6 * k + 4] = x3; o[6 * k + 5] = 0; }
            }
            return o;
        }

        private List<Result> Frames(byte[] bits, int c)
        {
            var o = new List<Result>(); var cwBytes = Depth > 1 ? 255 * Depth : NoRs ? FrameSize : FrameSize + 32; var need = 32 + cwBytes * 8;
            for (var inv = 0; inv < 2; inv++)
            {
                var i = 0;
                while (i + need <= bits.Length)
                {
                    uint w = 0; for (var k = 0; k < 32; k++) w = (w << 1) | (uint)(bits[i + k] ^ inv);
                    if (System.Numerics.BitOperations.PopCount(w ^ Asm) > (NoRs ? 1 : 3)) { i++; continue; }
                    var body = new byte[cwBytes];
                    for (var b = 0; b < cwBytes; b++) { byte x = 0; for (var k = 0; k < 8; k++) x = (byte)((x << 1) | (bits[i + 32 + b * 8 + k] ^ inv)); body[b] = x; }
                    if (Derandomize) Ccsds.Randomize(body);
                    if (NoRs) { o.Add(new Result(body, 0, c, i)); i += need; continue; }
                    if (Depth > 1)
                    {
                        var blk = (byte[])body.Clone(); var okc = Rs.DecodeInterleaved(blk, Depth, DualBasis, out var errs);
                        if (okc == Depth) { var data4 = new byte[223 * Depth]; for (var q = 0; q < 223 * Depth; q++) data4[q] = blk[q]; o.Add(new Result(data4, errs, c, i)); i += need; continue; }
                        i++; continue;
                    }
                    var full = new byte[255]; Array.Copy(body, 0, full, 255 - cwBytes, cwBytes);
                    byte[] work = DualBasis ? Rs.ToConventional(full) : full;
                    var n = Rs.Decode(work);
                    var okPad = n >= 0; if (okPad) for (var p = 0; p < 255 - cwBytes; p++) if (work[p] != 0) okPad = false;
                    if (okPad)
                    {
                        var data = new byte[FrameSize]; Array.Copy(work, 255 - cwBytes, data, 0, FrameSize);
                        o.Add(new Result(data, n, c, i)); i += need; continue;
                    }
                    i++;
                }
            }
            return o;
        }
    }
}
