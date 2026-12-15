using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Drm
{
    /// <summary>One AAC audio frame of a DRM audio super frame with the 8-bit CRC that was sent for it (ES 201 980 5.4, Table 10).</summary>
    internal sealed class DrmAacFrame { public byte[] Data = Array.Empty<byte>(); public byte Crc; }

    /// <summary>
    /// DRM AAC audio super frame: a header of (n-1) 12-bit frame borders (plus 4 padding bits when n = 10), n CRC bytes, then the n audio frames laid end to end;
    /// the last four bytes carry the text message when the SDC says so. With unequal error protection the first bytes of every frame sit in the higher protected part A
    /// (each followed by its CRC byte) and the rest of the frames in part B (see the overload with <c>lengthPartA</c>).
    /// </summary>
    internal static class DrmAacSuperframe
    {
        /// <summary>Frames per super frame for robustness modes A-D: 5 at an AAC sampling rate of 12 kHz, 10 at 24 kHz.</summary>
        public static int FramesPerSuperframe(int aacRateHz) => aacRateHz switch { 12000 => 5, 24000 => 10, _ => 0 };

        /// <summary>Splits a super frame with equal error protection (all bytes in part B); null if the borders are not increasing or exceed the payload.</summary>
        public static List<DrmAacFrame>? Split(byte[] sf, int numFrames, bool textFlag)
        {
            if (numFrames <= 0) return null;
            var len = sf.Length - (textFlag ? 4 : 0); var headerBytes = HeaderBytes(numFrames);
            var payloadStart = headerBytes + numFrames; var payloadLen = len - payloadStart;
            if (payloadLen <= 0) return null;
            var lengths = FrameLengths(sf, numFrames, payloadLen); if (lengths == null) return null;
            var frames = new List<DrmAacFrame>(); var start = 0;
            for (var f = 0; f < numFrames; f++)
            {
                var d = new byte[lengths[f]]; Array.Copy(sf, payloadStart + start, d, 0, d.Length);
                frames.Add(new DrmAacFrame { Data = d, Crc = sf[headerBytes + f] }); start += d.Length;
            }
            return frames;
        }

        /// <summary>
        /// Splits a super frame whose stream has <paramref name="lengthPartA"/> bytes in the higher protected part A (the SDC's data length of part A for this stream). Part A holds the header,
        /// then for every frame its first (lengthPartA - header - n) / n bytes followed by its CRC byte; part B holds the remaining bytes of the frames, one after the other
        /// (the layout used by Dream and by the broadcast encoders). With <paramref name="lengthPartA"/> = 0 this is the plain <see cref="Split(byte[], int, bool)"/>.
        /// </summary>
        public static List<DrmAacFrame>? Split(byte[] sf, int numFrames, bool textFlag, int lengthPartA)
        {
            if (lengthPartA <= 0) return Split(sf, numFrames, textFlag);
            if (numFrames <= 0) return null;
            var len = sf.Length - (textFlag ? 4 : 0); var headerBytes = HeaderBytes(numFrames); var payloadLen = len - headerBytes - numFrames;
            if (payloadLen <= 0 || lengthPartA > len) return null;
            var lengths = FrameLengths(sf, numFrames, payloadLen); if (lengths == null) return null;
            var higher = (lengthPartA - headerBytes - numFrames) / numFrames; if (higher < 0) return null;
            var frames = new List<DrmAacFrame>(); var pos = headerBytes;
            for (var f = 0; f < numFrames; f++)
            {
                if (lengths[f] < higher) return null;
                var d = new byte[lengths[f]]; Array.Copy(sf, pos, d, 0, higher); pos += higher;
                frames.Add(new DrmAacFrame { Data = d, Crc = sf[pos++] });
            }
            for (var f = 0; f < numFrames; f++)
            {
                var d = frames[f].Data; var rest = d.Length - higher; Array.Copy(sf, pos, d, higher, rest); pos += rest;
            }
            return frames;
        }

        private static int HeaderBytes(int numFrames) => ((numFrames - 1) * 12 + (numFrames == 10 ? 4 : 0) + 7) / 8;

        /// <summary>The frame lengths from the 12-bit borders of the header (only the 12 low bits are sent; borders always increase, so the missing high bits are restored); null when they are inconsistent.</summary>
        private static int[]? FrameLengths(byte[] sf, int numFrames, int payloadLen)
        {
            var borders = new int[numFrames - 1]; var prev = 0; var mask = 0;
            for (var i = 0; i < borders.Length; i++)
            {
                var v = 0; for (var k = 0; k < 12; k++) { var p = i * 12 + k; v = v << 1 | (sf[p >> 3] >> (7 - (p & 7)) & 1); }
                v |= mask; while (v < prev) { mask += 4096; v += 4096; }
                borders[i] = v; prev = v;
            }
            var lengths = new int[numFrames]; var start = 0;
            for (var f = 0; f < numFrames; f++)
            {
                var end = f < numFrames - 1 ? borders[f] : payloadLen;
                if (end < start || end > payloadLen) return null;
                lengths[f] = end - start; start = end;
            }
            return lengths;
        }

        /// <summary>The four text-message bytes at the end of the super frame (empty when there is none).</summary>
        public static byte[] TextBytes(byte[] sf, bool textFlag) => textFlag && sf.Length >= 4 ? sf[^4..] : Array.Empty<byte>();
    }
}
