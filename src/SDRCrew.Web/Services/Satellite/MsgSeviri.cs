using System;
using System.Collections.Generic;
using System.IO;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Meteosat Second Generation (Meteosat-8/9/10/11) SEVIRI raw downlink (1686.83 MHz, QPSK 3.75 Msym/s) from a file of CCSDS frames (CADU of 1279 bytes: ASM, 6 header bytes, 1109-byte
    /// M_PDU zone, 160 Reed-Solomon bytes). Virtual channel 0 carries space packets on APID 2046, about 14392 bytes each; the sequence count modulo 16 says what a packet holds:
    /// 0..10 three lines of channels 1..11 (3834 pixels), 11..14 two lines and 15 one line of the HRV (5751 pixels). Pixels are 10-bit words, four in five bytes, from byte 8 of the payload.
    /// One cycle of 16 packets is one scanner rotation (about 0.6 s). The picture builds up line by line, south to north, and comes out mirrored in both directions.
    /// </summary>
    public static class MsgSeviri
    {
        public const int FrameBytes = 1279, ZoneOffset = 10, ZoneBytes = 1109, NormalWidth = 3834, HrvWidth = 5751, Channels = 11;
        public static readonly string[] ChannelNames = { "VIS006", "VIS008", "IR_016", "IR_039", "WV_062", "WV_073", "IR_087", "IR_097", "IR_108", "IR_120", "IR_134" };

        public sealed record Result(int Frames, int Packets, int FirstRotation, int Rotations, int Lost, int Scid, IReadOnlyList<string> Images);

        /// <summary>Is this a file of MSG raw frames: 1279-byte frames with the sync marker and a Meteosat spacecraft id (321..324)?</summary>
        public static bool Looks(string path)
        {
            try
            {
                var len = new FileInfo(path).Length; if (len < FrameBytes * 100 || len % FrameBytes != 0) return false;
                using var fs = File.OpenRead(path); var b = new byte[FrameBytes * 20]; if (fs.Read(b, 0, b.Length) != b.Length) return false;
                for (var i = 0; i < 20; i++)
                {
                    var o = i * FrameBytes; if (b[o] != 0x1A || b[o + 1] != 0xCF || b[o + 2] != 0xFC || b[o + 3] != 0x1D) return false;
                    var scid = ((b[o + 4] & 0x3F) << 4) | (b[o + 5] >> 4); if (scid < 321 || scid > 324) return false;
                }
                return true;
            }
            catch { return false; }
        }

        /// <summary>The space packets of virtual channel 0 in order: (sequence count, payload).</summary>
        public static IEnumerable<(int Seq, byte[] Payload)> Packets(string path, Action<int, int>? counters = null)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
            var frame = new byte[FrameBytes]; var cur = new List<byte>(15000); var need = -1; var lastVc = -1; var frames = 0; var lostFrames = 0;
            IEnumerable<(int, byte[])> Take(bool final)
            {
                var o = new List<(int, byte[])>();
                while (true)
                {
                    if (need < 0)
                    {
                        if (cur.Count < 6) break;
                        need = ((cur[4] << 8) | cur[5]) + 1 + 6;
                    }
                    if (cur.Count < need) break;
                    var apid = ((cur[0] & 7) << 8) | cur[1]; var seq = ((cur[2] & 0x3F) << 8) | cur[3];
                    if (apid == 2046) o.Add((seq, cur.GetRange(6, need - 6).ToArray()));
                    cur.RemoveRange(0, need); need = -1;
                }
                return o;
            }
            while (fs.Read(frame, 0, FrameBytes) == FrameBytes)
            {
                frames++;
                if (frame[0] != 0x1A || frame[1] != 0xCF || frame[2] != 0xFC || frame[3] != 0x1D) continue;
                var vc = (frame[5] >> 1) & 7; if (vc != 0) continue;
                var vcCount = frame[7];
                if (lastVc >= 0 && vcCount != ((lastVc + 1) & 0xFF)) { cur.Clear(); need = -1; lostFrames++; }   // a frame is missing: the packet in progress is damaged
                lastVc = vcCount;
                var ptr = ((frame[8] << 8) | frame[9]) & 0x7FF;
                if (ptr == 2046) continue;                                      // idle frame
                if (ptr == 2047) { cur.AddRange(new ArraySegment<byte>(frame, ZoneOffset, ZoneBytes)); foreach (var p in Take(false)) yield return p; continue; }
                if (ptr >= ZoneBytes) continue;
                // the first part finishes the packet in progress, then packets start at the pointer
                if (cur.Count > 0) { cur.AddRange(new ArraySegment<byte>(frame, ZoneOffset, ptr)); foreach (var p in Take(false)) yield return p; }
                cur.Clear(); need = -1;
                cur.AddRange(new ArraySegment<byte>(frame, ZoneOffset + ptr, ZoneBytes - ptr));
                foreach (var p in Take(false)) yield return p;
            }
            counters?.Invoke(frames, lostFrames);
        }

        /// <summary>Ten-bit words, four in five bytes (most significant bits first), starting at <paramref name="offset"/>.</summary>
        public static void Unpack10(byte[] src, int offset, int pixels, ushort[] dst, int dstOffset)
        {
            for (var i = 0; i + 3 < pixels + 3 && i < pixels; i += 4)
            {
                var o = offset + i / 4 * 5; if (o + 4 >= src.Length) break;
                var a = src[o]; var b = src[o + 1]; var c = src[o + 2]; var d = src[o + 3]; var e = src[o + 4];
                dst[dstOffset + i] = (ushort)((a << 2) | (b >> 6));
                if (i + 1 < pixels) dst[dstOffset + i + 1] = (ushort)(((b & 0x3F) << 4) | (c >> 4));
                if (i + 2 < pixels) dst[dstOffset + i + 2] = (ushort)(((c & 0x0F) << 6) | (d >> 2));
                if (i + 3 < pixels) dst[dstOffset + i + 3] = (ushort)(((d & 0x03) << 8) | e);
            }
        }

        /// <summary>Pictures of <paramref name="rotations"/> scanner rotations starting at <paramref name="firstRotation"/> (counted from the first packet of the file).</summary>
        public static Result Decode(string path, string outDir, int firstRotation = 0, int rotations = 1500, bool hrv = true, Action<string>? log = null)
        {
            Directory.CreateDirectory(outDir);
            var h = rotations * 3; var hh = rotations * 9;
            var img = new ushort[Channels][]; for (var c = 0; c < Channels; c++) img[c] = new ushort[(long)NormalWidth * h];
            var hrvImg = hrv ? new ushort[(long)HrvWidth * hh] : null;
            int packets = 0, lost = 0, frames = 0, lostFrames = 0, scid = 0, seen = 0; long unwrapped = -1; var lastSeq = -1; long firstUn = -1; var got = new bool[rotations]; var run = new ushort[11502];
            using (var fs = File.OpenRead(path)) { var hd = new byte[6]; fs.Read(hd, 0, 6); scid = ((hd[4] & 0x3F) << 4) | (hd[5] >> 4); }
            foreach (var (seq, pl) in Packets(path, (f, l) => { frames = f; lostFrames = l; }))
            {
                packets++;
                if (lastSeq < 0) unwrapped = seq; else { var d = (seq - lastSeq) & 0x3FFF; if (d > 8000) d -= 0x4000; if (d != 1) lost += Math.Abs(d - 1); unwrapped += d; }
                lastSeq = seq; if (firstUn < 0) firstUn = unwrapped;
                var rel = unwrapped - firstUn + (firstUn % 16);      // chunk = sequence count modulo 16, rotation = the group of 16
                var rot = (int)(rel / 16) - firstRotation; var chunk = (int)(rel % 16);
                if (rot < 0 || rot >= rotations || pl.Length < 8 + 14000) continue;
                got[rot] = true; seen++;
                // the lines of a packet follow each other bit by bit (3834 pixels = 4792.5 bytes: the second line starts in the middle of a byte), so the whole packet is unpacked as one run
                Unpack10(pl, 8, 11502, run, 0);
                if (chunk <= 10)
                {
                    var swap = chunk is 3 or 4 or 8 or 9 or 10;          // the detectors of these channels sit in the other order on the focal plane
                    for (var j = 0; j < 3; j++) Array.Copy(run, j * NormalWidth, img[chunk], (long)(rot * 3 + (swap ? 2 - j : j)) * NormalWidth, NormalWidth);
                }
                else if (hrvImg != null)
                {
                    var lines = chunk == 15 ? 1 : 2; var first = chunk == 15 ? 8 : (chunk - 11) * 2;
                    for (var j = 0; j < lines; j++) Array.Copy(run, j * HrvWidth, hrvImg, (long)(rot * 9 + first + j) * HrvWidth, HrvWidth);
                }
            }
            var done = 0; for (var r = 0; r < rotations; r++) if (got[r]) done = r + 1;
            var images = new List<string>();
            if (done > 0)
            {
                var grey = new byte[Channels][];
                for (var c = 0; c < Channels; c++) { images.Add(Save(img[c], NormalWidth, done * 3, Path.Combine(outDir, $"msg_ch{c + 1:00}_{ChannelNames[c]}.png"), invert: c >= 3, out grey[c])); }
                // colour composites from the three solar channels: 321 (1.6 / 0.8 / 0.6 um: snow and ice stand out) and 221 (vegetation)
                var named = new Dictionary<string, byte[]> { ["ch1"] = grey[0], ["ch2"] = grey[1], ["ch3"] = grey[2] };
                foreach (var pr in new[] { new ColorComposites.Preset("321", "321", "ch3", "ch2", "ch1"), new ColorComposites.Preset("221", "221", "ch2", "ch2", "ch1") })
                {
                    var rgb = ColorComposites.Build(pr, named, NormalWidth, done * 3); if (rgb == null) continue;
                    var cp = Path.Combine(outDir, $"msg_rgb_{pr.Id}.png"); PngWriter.Save(cp, rgb, NormalWidth, done * 3, 3); images.Add(cp);
                }
                if (hrvImg != null) images.Add(Save(hrvImg, HrvWidth, done * 9, Path.Combine(outDir, "msg_hrv.png"), invert: false, out _));
            }
            log?.Invoke($"MSG SEVIRI: {frames} frame, {packets} pacchetti, {lost} pacchetti persi, {done} rotazioni, Meteosat SCID {scid}");
            return new Result(frames, packets, firstRotation, done, lost, scid, images);
        }

        // 10-bit -> 8-bit between the 0.5 % and 99.8 % points of the lit pixels, mirrored left-right and top-bottom (the scanner turns the picture round), IR channels inverted (cold = white)
        private static string Save(ushort[] px, int w, int h, string path, bool invert, out byte[] plain)
        {
            var hist = new long[1024]; long n = 0; var total = (long)w * h;
            for (long i = 0; i < total; i += 7) { var v = px[i]; if (v > 0) { hist[v]++; n++; } }
            int lo = 0, hi = 1023; long acc = 0;
            for (var v = 0; v < 1024; v++) { acc += hist[v]; if (acc >= n * 0.005) { lo = v; break; } }
            acc = 0; for (var v = 0; v < 1024; v++) { acc += hist[v]; if (acc >= n * 0.998) { hi = v; break; } }
            if (hi <= lo) hi = lo + 1;
            var o = new byte[total]; plain = new byte[total];
            for (var y = 0; y < h; y++)
            {
                var dy = h - 1 - y;
                for (var x = 0; x < w; x++)
                {
                    var v = (px[(long)y * w + x] - lo) * 255.0 / (hi - lo); var b = (byte)Math.Clamp((int)Math.Round(v), 0, 255);
                    plain[(long)dy * w + (w - 1 - x)] = b; o[(long)dy * w + (w - 1 - x)] = invert ? (byte)(255 - b) : b;
                }
            }
            PngWriter.Save(path, o, w, h, 1); return path;
        }
    }
}
