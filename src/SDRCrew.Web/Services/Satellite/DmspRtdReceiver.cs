using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// DMSP real-time data (RTD) from a baseband recording: plain BPSK at 1.024 Msym/s (no coding, no scrambling, no differential coding),
    /// frames of 150 bits that begin with the 13-bit marker 0x159F. The output is the same frame file that <see cref="DmspOls"/> reads
    /// (150 bits in 19 bytes per frame; the last six bits right-aligned in the last byte).
    /// The carrier and timing come from <see cref="BpskIq"/>; the polarity is decided by which of the two readings gives frames.
    /// </summary>
    public static class DmspRtdReceiver
    {
        public const double Baud = 1.024e6;
        /// <summary>Roll-off of the transmit pulse (the matched filter of the receiver).</summary>
        public static double RrcAlpha = 0.6;
        /// <summary>Loop gains tuned on the weak part of a real pass (narrow loops: about 20% more error-free frames at low signal, no change at high signal).</summary>
        public static double Kp = 0.003, Ki = 0.000005, CostasAlpha = 0.007, CostasBeta = 0.00002;
        private const int FrameBits = 150, SyncBits = 13;
        private const uint Sync = 0x159F;

        public sealed record Result(long Frames, double Seconds, string? FrmPath);

        /// <summary>Frames found in one run of hard bits. A marker counts when it matches within one bit and belongs to a run of at least three markers one frame apart.</summary>
        public static List<byte[]> Deframe(ReadOnlySpan<byte> bits, out int firstBit)
        {
            var n = bits.Length; var hit = new bool[n]; uint w = 0; firstBit = -1;
            for (var i = 0; i < n; i++)
            {
                w = ((w << 1) | bits[i]) & 0x1FFF;
                if (i >= SyncBits - 1 && BitOperations.PopCount(w ^ Sync) <= 1) hit[i - SyncBits + 1] = true;
            }
            // a marker counts when it belongs to a run of at least three markers exactly one frame apart: a lone pair of look-alikes inside the data must not count
            var fwd = new int[n]; var bwd = new int[n];
            for (var p = 0; p < n; p++) if (hit[p]) fwd[p] = 1 + (p >= FrameBits ? fwd[p - FrameBits] : 0);
            for (var p = n - 1; p >= 0; p--) if (hit[p]) bwd[p] = 1 + (p + FrameBits < n ? bwd[p + FrameBits] : 0);
            var frames = new List<byte[]>();
            for (var p = 0; p + FrameBits <= n; p++)
            {
                if (!hit[p] || fwd[p] + bwd[p] - 1 < 3) continue;
                var f = new byte[19];
                for (var k = 0; k < FrameBits; k++) if (bits[p + k] != 0) f[k >> 3] |= (byte)(0x80 >> (k & 7));
                f[18] >>= 2; // the last six bits sit right-aligned in the last byte, as in the frame files made by other receivers
                f[0] = 0xAC; f[1] = (byte)((f[1] & 0x07) | 0xF8); // the marker is stored as transmitted (a one-bit error in it is corrected)
                frames.Add(f); if (firstBit < 0) firstBit = p;
            }
            return frames;
        }

        /// <summary>Frames of a piece of soft symbols, trying both polarities.</summary>
        /// <summary>Does the file start with a RIFF/WAVE header?</summary>
        public static bool HasWavHeader(string path)
        {
            try { using var f = File.OpenRead(path); var b = new byte[4]; return f.Read(b, 0, 4) == 4 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F'; } catch { return false; }
        }

        public static List<byte[]> FramesFromSoft(float[] soft)
        {
            var b = new byte[soft.Length]; for (var i = 0; i < b.Length; i++) b[i] = (byte)(soft[i] > 0 ? 1 : 0);
            var a = Deframe(b, out _);
            for (var i = 0; i < b.Length; i++) b[i] ^= 1;
            var c = Deframe(b, out _);
            return a.Count >= c.Count ? a : c;
        }

        /// <summary>Recording of I/Q pairs (<paramref name="format"/> cu8, cs8, cs16 or cf32; a WAV header of 44 bytes is skipped when <paramref name="wavHeader"/> is true) to a frame file.</summary>
        public static Result DecodeFile(Stream input, double fs, string outFrm, bool wavHeader = true, string format = "cs16", double segSec = 0.5, double maxSec = 0, Action<string>? progress = null)
        {
            if (wavHeader) { var hdr = new byte[44]; input.ReadExactly(hdr, 0, 44); }
            var segN = (int)(segSec * fs); long frames = 0; double done = 0;
            using var o = File.Create(outFrm);
            while (maxSec <= 0 || done < maxSec)
            {
                if (!SbandReceiver.ReadSamples(input, format, segN, out var re, out var im, out var n) || n < fs * 0.05) break;
                var carrier = BpskIq.FindCarrier(re, im, fs, n / 8, Math.Min(1 << 20, n / 2));
                var soft = BpskIq.Demodulate(re, im, fs, Baud, carrier, kp: Kp, ki: Ki, rrcAlpha: RrcAlpha, costasAlpha: CostasAlpha, costasBeta: CostasBeta);
                foreach (var f in FramesFromSoft(soft)) { o.Write(f, 0, f.Length); frames++; }
                done += n / fs; progress?.Invoke($"{done:0} s, {frames} frame");
            }
            return new Result(frames, done, outFrm);
        }
    }
}
