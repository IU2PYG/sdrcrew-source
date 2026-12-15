using System;
using System.Collections.Generic;
using System.IO;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// DMSP (F16-F18) real-time data, 2252.5 MHz, BPSK 1.024 Msym/s. Frames are 150 bits (13-bit sync 0x159F, 137 payload bits, 2 zero bits) stored in 19 bytes.
    /// The OLS visible/infrared scanner: 15 words of 8 bits per frame, 490 frames per scan line, 7350 pixels per line.
    /// Each frame carries 15 "fine" pixels (top 6 bits of each word) and 3 "smooth" values (the low 2 bits of four words, each repeated 5 times).
    /// </summary>
    public static class DmspOls
    {
        public const int FrameBytes = 19, Width = 7350, FramesPerLine = 490, PixelsPerFrame = 15;

        public sealed record Result(int Lines, IReadOnlyList<string> Images);

        /// <summary>Which satellite: the data does not say. Offsets (infrared, visible) in pixels used for the reversed scan direction.</summary>
        public static (int Ir, int Vis) Offsets(int satellite) => satellite == 17 ? (9, -8) : (0, 14);

        /// <summary>Frame words 1..15 (8 bits each, starting at frame bit 14). Index 0 is unused.</summary>
        public static void Words(ReadOnlySpan<byte> frame, Span<byte> w)
        {
            for (var k = 1; k <= 15; k++)
            {
                var bit = 14 + 8 * (k - 1); var b = bit >> 3; var s = bit & 7;
                w[k] = (byte)((frame[b] << s | frame[b + 1] >> (8 - s)) & 0xFF);
            }
        }

        /// <summary>Is this frame the start of a scan line? Words 1..12 alternate 0x07 / 0xFB; more than 70 of the 96 bits must agree.</summary>
        public static bool IsLineStart(ReadOnlySpan<byte> w)
        {
            var ok = 0;
            for (var k = 1; k <= 12; k++)
            {
                var expect = (k & 1) == 1 ? 0x07 : 0xFB; // word index 1 is the first (even position 0)
                ok += 8 - System.Numerics.BitOperations.PopCount((uint)(w[k] ^ expect));
            }
            return ok > 70;
        }

        /// <summary>The fifteen pixels of a frame for both channels: (fine, smooth).</summary>
        public static void Pixels(ReadOnlySpan<byte> w, Span<byte> fine, Span<byte> smooth)
        {
            for (var i = 0; i < 15; i++) fine[i] = (byte)(w[i + 1] & 0xFC);
            for (var g = 0; g < 3; g++)
            {
                var b = 1 + g * 5;
                var v = (byte)(((w[b] & 3) << 6) | ((w[b + 1] & 3) << 4) | ((w[b + 2] & 3) << 2) | (w[b + 3] & 3));
                for (var i = 0; i < 5; i++) smooth[g * 5 + i] = v;
            }
        }

        /// <summary>A file of 19-byte DMSP RTD frames: every frame starts with the 13-bit sync (0xAC, then 0xF8..0xFF).</summary>
        public static bool Looks(string path)
        {
            try
            {
                var len = new FileInfo(path).Length; if (len < FrameBytes * 2000 || len % FrameBytes != 0) return false;
                using var fs = File.OpenRead(path); var b = new byte[FrameBytes * 200]; if (fs.Read(b, 0, b.Length) != b.Length) return false;
                for (var i = 0; i < 200; i++) if (b[i * FrameBytes] != 0xAC || (b[i * FrameBytes + 1] & 0xF8) != 0xF8) return false;
                return true;
            }
            catch { return false; }
        }

        /// <summary>Frames of filler that open every scan line before the picture starts (the line is 573-575 frames long: this part and then 491 of picture).</summary>
        public const int LeadFrames = 83;

        /// <summary>
        /// Decodes the frames of a pass. With <paramref name="byLinePosition"/> (the default) a frame is placed by its position in the scan line: the picture starts <see cref="LeadFrames"/> frames after
        /// the line marker, whatever the frames contain, so filler frames damaged by bit errors (or dark picture frames that look like filler) cannot move the pixels that follow them.
        /// With false every frame whose words 1 and 2 are zero is dropped without counting (the rule of other receivers); on a noisy pass that shifts the picture line by line:
        /// after about 3000 lines of the real F18 pass the picture is garbled with that rule and clean with this one.
        /// </summary>
        public static Result Decode(string frmFile, string outDir, int satellite = 18, int tagOverride = 1, Action<string>? log = null, bool byLinePosition = true)
        {
            Directory.CreateDirectory(outDir);
            var data = File.ReadAllBytes(frmFile); var n = data.Length / FrameBytes;
            var (offIr, offVis) = Offsets(satellite);
            var ir = new List<byte[]>(); var vis = new List<byte[]>();
            byte[]? curIr = null, curVis = null; var pos = 0; var reverse = false; var shift = 0; var lines = 0;
            Span<byte> w = stackalloc byte[16]; Span<byte> fine = stackalloc byte[15]; Span<byte> smooth = stackalloc byte[15];
            var lineStart = -1;
            for (var f = 0; f < n; f++)
            {
                var fr = new ReadOnlySpan<byte>(data, f * FrameBytes, FrameBytes);
                Words(fr, w);
                if (IsLineStart(w))
                {
                    curIr = new byte[Width]; curVis = new byte[Width]; ir.Add(curIr); vis.Add(curVis); lines++;
                    pos = 0; reverse = (w[15] & 4) != 0; shift = ((w[13] & 0xFC) | (w[14] >> 6)) / 10; lineStart = f;
                    continue;
                }
                if (curIr == null || curVis == null) continue;
                if (byLinePosition)
                {
                    var j = f - lineStart - 1;
                    if (j < LeadFrames) continue;
                    pos = j - LeadFrames;
                }
                else if (w[1] == 0 && w[2] == 0) continue;
                if (pos < FramesPerLine)
                {
                    Pixels(w, fine, smooth);
                    // tag true: visible = smooth, infrared = fine. Override 1 ("VIS/IR") forces false, 2 forces true, 0 reads the bit of the frame.
                    var tagBit = tagOverride == 0 ? (fr[1] & 4) != 0 : tagOverride == 2;
                    var visSrc = tagBit ? smooth : fine; var irSrc = tagBit ? fine : smooth;
                    for (var i = 0; i < PixelsPerFrame; i++)
                    {
                        if (!reverse)
                        {
                            var c = pos * 15 + i - shift;
                            if (c > 0 && c < Width) { curIr[c] = irSrc[i]; curVis[c] = visSrc[i]; }
                        }
                        else
                        {
                            var j = 14 - i;
                            var cIr = pos * 15 - i - shift + offIr; var cVis = pos * 15 - i - shift + offVis;
                            if (cIr > 0 && cIr < Width) curIr[Width - 1 - cIr] = irSrc[j];
                            if (cVis > 0 && cVis < Width) curVis[Width - 1 - cVis] = visSrc[j];
                        }
                    }
                }
                if (!byLinePosition) pos++;
            }
            var images = new List<string>();
            if (lines > 1)
            {
                // the newest line is incomplete
                var h = lines - 1;
                foreach (var (name, rows) in new[] { ("OLS-VIS", vis), ("OLS-IR", ir) })
                {
                    var px = new byte[Width * h];
                    for (var y = 0; y < h; y++) for (var x = 0; x < Width; x++) px[y * Width + x] = rows[y][x];
                    var path = Path.Combine(outDir, name + ".png"); PngWriter.Save(path, px, Width, h); images.Add(path);
                }
                log?.Invoke($"DMSP OLS: {h} lines x {Width}");
            }
            return new Result(Math.Max(0, lines - 1), images);
        }
    }
}
