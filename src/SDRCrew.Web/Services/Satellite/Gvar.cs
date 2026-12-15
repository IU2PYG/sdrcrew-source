using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// GOES GVAR (1685.7 MHz, BPSK 2.11 Mbaud; today the EWS-G satellites): NRZ-S, frames of 32786 bytes found by a pseudo-noise sync word, and the imager blocks
    /// 1-10 of every line (blocks 1-2 four infrared channels, blocks 3-10 eight visible lines). Follows SatDump's <c>goes_gvar_decoder</c> and
    /// <c>goes_gvar_image_decoder</c> (GPL-3).
    /// </summary>
    public static class Gvar
    {
        public const int FrameBytes = 32786, FrameBits = FrameBytes * 8;
        public const ulong Sync = 0b0001101111100111110100000001111110111111100000001111111111111110;
        private const int IrWidth = 5236, VisWidth = 20944, Lines = 1354;

        public static byte[] RandomTable()
        {
            var table = new byte[FrameBytes]; var reg = 0b101001110110101; var v = 0;
            for (var i = 0; i < FrameBits; i++)
            {
                var bit = ((reg >> 14) ^ (reg >> 7)) & 1; reg = ((reg << 1) | bit) & 0x7FFF;
                if (i < 10032) continue;
                v = (v << 1 | bit) & 0xFF;
                if ((i - 10032) % 8 == 7) table[(i - 10032) / 8] = (byte)v;
            }
            return table;
        }

        /// <summary>XORs the sequence on everything after the 8 sync bytes (the odd bytes are also inverted); doing it twice gives the input back.</summary>
        public static void Derandomize(byte[] frame, byte[] table)
        {
            for (var k = 0; k < FrameBytes - 8; k++) frame[8 + k] ^= (byte)((k & 1) != 0 ? table[k] ^ 0xFF : table[k]);
        }

        /// <summary>The frames of one piece of soft symbols. A frame ends early when the next sync word arrives; the rest is zero.</summary>
        public static List<CcsdsFrameDecoder.Frame> Decode(float[] soft)
        {
            var bits = new byte[soft.Length]; var last = 0;
            for (var i = 0; i < soft.Length; i++) { var b = soft[i] > 0 ? 1 : 0; bits[i] = (byte)(1 ^ b ^ last); last = b; }
            var starts = new List<int>(); ulong shifter = 0;
            for (var i = 0; i < bits.Length; i++)
            {
                shifter = shifter << 1 | bits[i];
                if (i >= 63 && System.Numerics.BitOperations.PopCount(shifter ^ Sync) < 10 && (starts.Count == 0 || i - 63 - starts[^1] > 10000)) starts.Add(i - 63);
            }
            var o = new List<CcsdsFrameDecoder.Frame>(); var table = RandomTable();
            for (var s = 0; s < starts.Count; s++)
            {
                var from = starts[s]; var end = s + 1 < starts.Count ? starts[s + 1] : int.MaxValue;
                if (end == int.MaxValue && from + FrameBits > bits.Length) break;                  // cut by the end of the piece: the next one has it
                var n = Math.Min(Math.Min(FrameBits, end - from), bits.Length - from);
                var frame = new byte[FrameBytes];
                for (var k = 0; k < n; k++) frame[k >> 3] |= (byte)(bits[from + k] << (7 - (k & 7)));
                for (var k = 0; k < 8; k++) frame[k] = (byte)(Sync >> (56 - 8 * k));
                Derandomize(frame, table);
                o.Add(new CcsdsFrameDecoder.Frame(frame, true, 0));
            }
            return o;
        }

        /// <summary>The 30-byte block header, sent three times: every bit by majority.</summary>
        private static byte[] Header(byte[] f)
        {
            var h = new byte[30];
            for (var i = 0; i < 30; i++)
            {
                int a = f[8 + i], b = f[38 + i], c = f[68 + i];
                if (i == 0) { a &= 0x0F; b &= 0x0F; c &= 0x0F; }
                h[i] = (byte)(a & b | a & c | b & c);
            }
            return h;
        }

        private static void Words(byte[] d, int at, int[] to, int count)
        {
            for (var i = 0; i + 3 < count; i += 4, at += 5)
            {
                to[i] = d[at] << 2 | d[at + 1] >> 6; to[i + 1] = (d[at + 1] & 63) << 4 | d[at + 2] >> 4;
                to[i + 2] = (d[at + 2] & 15) << 6 | d[at + 3] >> 2; to[i + 3] = (d[at + 3] & 3) << 8 | d[at + 4];
            }
        }

        private sealed class Disk
        {
            public readonly byte[][] Ir = Enumerable.Range(0, 4).Select(_ => new byte[IrWidth * Lines * 2]).ToArray();
            public byte[] Vis = Array.Empty<byte>(); public readonly bool[] GotA = new bool[Lines * 2], GotB = new bool[Lines * 2], GotVis = new bool[Lines * 8]; public int Top = -1, Bottom = int.MaxValue, Blocks;
            public void Touch(int counter)
            {
                Top = Math.Max(Top, counter); Bottom = Math.Min(Bottom, counter); Blocks++;
                var need = (counter + 1) * 8 * (VisWidth / 2); if (Vis.Length < need) Array.Resize(ref Vis, Math.Min(Math.Max(need, Vis.Length * 2), Lines * 8 * (VisWidth / 2)));
            }
        }

        /// <summary>A file of frames to pictures: the four infrared channels and the visible one (visible at half width, one line in two averaged).</summary>
        public static List<string> Images(string framesFile, string outDir, Action<string>? log = null)
        {
            var files = new List<string>(); var disk = new Disk(); var number = 0; var seriesSinceStart = 0;
            var series = new List<(int Id, int Counter, byte[] Data)>(); var widths = new Dictionary<int, int>();
            var words = new int[5252 * 4]; var vis = new int[VisWidth + 16];

            void Save()
            {
                if (disk.Blocks > 100)
                {
                    Directory.CreateDirectory(outDir); number++;
                    var from = disk.Bottom; var rows = disk.Top - from + 1;
                    for (var c = 0; c < 4; c++) Fill(disk.Ir[c], IrWidth, c < 2 ? disk.GotA : disk.GotB, from * 2, rows * 2);
                    Fill(disk.Vis, VisWidth / 2, disk.GotVis, from * 8, rows * 8);
                    for (var c = 0; c < 4; c++)
                    {
                        var path = Path.Combine(outDir, $"gvar{number}_ir{c + 1}.png"); var (px, h) = Stretch(disk.Ir[c], IrWidth, from * 2, rows * 2); PngWriter.Save(path, px, IrWidth, h); files.Add(path);
                    }
                    var (v, vh) = Stretch(disk.Vis, VisWidth / 2, from * 8, rows * 8); var visible = Path.Combine(outDir, $"gvar{number}_vis.png");
                    PngWriter.Save(visible, v, VisWidth / 2, vh); files.Add(visible);
                    log?.Invoke($"GVAR: immagine {number}, righe {from}-{disk.Top}");
                }
                disk = new Disk();
            }

            void Process()
            {
                var counter = 0; for (var bit = 0; bit < 11; bit++) if (series.Count(s => (s.Counter & (1 << bit)) != 0) >= series.Count / 2 + 1) counter |= 1 << bit;
                if (counter == 1 || (seriesSinceStart > 2 && counter == 2)) { seriesSinceStart = 0; Save(); } else seriesSinceStart++;
                for (var i = 0; i < series.Count; i++)
                {
                    var (id, _, d) = series[i];
                    if (i > 1 && i < series.Count - 1 && series[i + 1].Id - series[i - 1].Id == 2) id = series[i - 1].Id + 1;
                    if (id < 1 || id > 10 || counter >= Lines) continue;
                    disk.Touch(counter);
                    if (id >= 3)
                    {
                        // 10-bit pixels from 6 bits after byte 116; the first one is not shown
                        for (var p = 0; p < VisWidth + 1; p++)
                        {
                            var bit = 116 * 8 + 6 + p * 10; var v = 0; for (var k = 0; k < 10; k++, bit++) v = v << 1 | (d[bit >> 3] >> (7 - (bit & 7)) & 1);
                            vis[p] = v >> 2;
                        }
                        var at = (counter * 8 + id - 3) * (VisWidth / 2);
                        disk.GotVis[counter * 8 + id - 3] = true;
                        for (var x = 0; x < VisWidth / 2; x++) disk.Vis[at + x] = (byte)((vis[2 * x + 1] + vis[2 * x + 2]) / 2);
                    }
                    else
                    {
                        Words(d, 8 + 90, words, 16);
                        var count = (words[11] << 10 | words[12]) & 0x1FFF; widths[count] = widths.GetValueOrDefault(count) + 1;
                        var width = widths.MaxBy(p => p.Value).Key; if (width > 6565) width = 6530;
                        if (width < 1000) continue;                  
                        Words(d, 8 + 90, words, words.Length);
                        var a = id == 1 ? 0 : 2;
                        var got = id == 1 ? disk.GotA : disk.GotB; got[counter * 2] = got[counter * 2 + 1] = true;
                        for (var x = 0; x < IrWidth; x++)
                        {
                            byte Px(int line) { var at = 16 + width * line + x; return x < width && at < words.Length ? (byte)(words[at] >> 2) : (byte)0; }
                            disk.Ir[a][counter * 2 * IrWidth + x] = Px(0); disk.Ir[a][(counter * 2 + 1) * IrWidth + x] = Px(1);
                            var second = Px(2); disk.Ir[a + 1][counter * 2 * IrWidth + x] = second;
                            // the last line of the fourth channel is incomplete (block 1), or that channel is sent once only (block 2)
                            disk.Ir[a + 1][(counter * 2 + 1) * IrWidth + x] = id == 1 && x < 5146 ? Px(3) : second;
                        }
                    }
                }
                series.Clear();
            }

            using (var f = File.OpenRead(framesFile))
            {
                var d = new byte[FrameBytes];
                while (f.ReadAtLeast(d, FrameBytes, false) == FrameBytes)
                {
                    var h = Header(d);
                    if (System.Numerics.BitOperations.PopCount((uint)(h[24] << 24 | h[25] << 16 | h[26] << 8 | h[27])) > 5) continue;      // junk
                    if (series.Count > 9 || (series.Count > 0 && series[^1].Id == 10)) Process();
                    if (h[0] >= 1 && h[0] <= 10)
                    {
                        Words(d, 8 + 90, words, 16);
                        series.Add((h[0], (words[5] << 10 | words[6]) & 0x7FF, (byte[])d.Clone()));
                    }
                }
            }
            if (series.Count > 0) Process();
            Save();
            return files;
        }

        /// <summary>A missing row is the average of the nearest rows received above and below.</summary>
        private static void Fill(byte[] px, int width, bool[] got, int first, int rows)
        {
            for (var y = first; y < first + rows; y++)
            {
                if (got[y]) continue;
                var up = y - 1; while (up >= first && !got[up]) up--;
                var down = y + 1; while (down < first + rows && !got[down]) down++;
                if (up < first && down >= first + rows) return;
                if (up < first) up = down; if (down >= first + rows) down = up;
                for (var x = 0; x < width; x++) px[y * width + x] = (byte)((px[up * width + x] + px[down * width + x]) / 2);
            }
        }

        /// <summary>Takes <paramref name="rows"/> rows starting at <paramref name="first"/> and stretches them 1.75 times in height (the pixels are not square).</summary>
        private static (byte[] Pixels, int Height) Stretch(byte[] src, int width, int first, int rows)
        {
            var h = (int)(rows * 1.75); var o = new byte[width * h];
            for (var y = 0; y < h; y++)
            {
                var t = y / 1.75; var y0 = (int)t; var a = t - y0; var y1 = Math.Min(rows - 1, y0 + 1);
                for (var x = 0; x < width; x++) o[y * width + x] = (byte)((1 - a) * src[(first + y0) * width + x] + a * src[(first + y1) * width + x]);
            }
            return (o, h);
        }
    }
}
