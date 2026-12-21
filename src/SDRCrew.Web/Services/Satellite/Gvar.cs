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
            public readonly ushort[][] Counts = Enumerable.Range(0, 4).Select(_ => new ushort[IrWidth * Lines * 2]).ToArray();   // the same pixels in 10 bits, for the temperatures
            public byte[] Vis = Array.Empty<byte>(); public readonly bool[] GotA = new bool[Lines * 2], GotB = new bool[Lines * 2], GotVis = new bool[Lines * 8]; public int Top = -1, Bottom = int.MaxValue, Blocks;
            public void Touch(int counter)
            {
                Top = Math.Max(Top, counter); Bottom = Math.Min(Bottom, counter); Blocks++;
                var need = (counter + 1) * 8 * (VisWidth / 2); if (Vis.Length < need) Array.Resize(ref Vis, Math.Min(Math.Max(need, Vis.Length * 2), Lines * 8 * (VisWidth / 2)));
            }
        }

        /// <summary>
        /// The sounder (19 channels): block 11 with data type 35 carries, for 4 lines and 11 columns at a time, one 16-bit count for each channel;
        /// the positions are in the block. A new picture starts when a flagged block moves to another first column (as SatDump).
        /// </summary>
        public sealed class Sounder
        {
            public const int Width = 1758, Height = 1577, Channels = 19;
            private ushort[][]? _pixels;
            private int _last, _number;

            public void Push(byte[] frame, string outDir, List<string> files)
            {
                int Word(int at) => frame[at] << 8 | frame[at + 1];
                var header = 8 + 30 * 3;
                if (frame[header + 2] != 35) return;
                if (frame[header + 3] != 0)
                {
                    if (Word(6120) != _last) Save(outDir, files);
                    _last = Word(6120);
                }
                _pixels ??= Enumerable.Range(0, Channels).Select(_ => new ushort[Width * Height]).ToArray();
                for (var y = 0; y < 4; y++)
                {
                    var row = Word(6112 + y * 2);
                    if (row == 0 || row >= Height) continue;
                    for (var x = 0; x < 11; x++)
                    {
                        var column = Word(6120 + x * 2);
                        if (column == 0 || column >= Width) continue;
                        for (var c = 0; c < Channels; c++)
                            _pixels[c][(row - 1) * Width + column - 1] = (ushort)Word(6466 + (c * 44 + y * 11 + x) * 2);
                    }
                }
            }

            public void Save(string outDir, List<string> files)
            {
                if (_pixels == null || _pixels[0].Count(v => v != 0) < 1000) { _pixels = null; return; }
                Directory.CreateDirectory(outDir); _number++;
                for (var c = 0; c < Channels; c++)
                {
                    var path = Path.Combine(outDir, $"gvar_sounder{_number}_{c + 1:00}.png");
                    PngWriter.Save16(path, _pixels[c], Width, Height); files.Add(path);
                }
                _pixels = null;
            }
        }

        /// <summary>A file of frames to pictures: the four infrared channels and the visible one (visible at half width, one line in two averaged).</summary>
        public static List<string> Images(string framesFile, string outDir, Action<string>? log = null)
        {
            var files = new List<string>(); var disk = new Disk(); var number = 0; var seriesSinceStart = 0;
            var series = new List<(int Id, int Counter, byte[] Data)>(); var widths = new Dictionary<int, int>();
            var satellites = new Dictionary<int, int>(); var sounder = new Sounder();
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
                    var satellite = satellites.Count == 0 ? 0 : satellites.MaxBy(p => p.Value).Key;
                    var table = TemperatureTable(satellite);
                    if (table != null)
                        for (var c = 0; c < 4; c++)
                        {
                            var h = (int)(rows * 2 * 1.75); var kelvin = new double[IrWidth * h];
                            for (var y = 0; y < h; y++)
                            {
                                var line = from * 2 + Math.Min(rows * 2 - 1, (int)(y / 1.75));
                                for (var x = 0; x < IrWidth; x++)
                                {
                                    var t = table[c * 1024 + disk.Counts[c][line * IrWidth + x]];
                                    kelvin[y * IrWidth + x] = t > 0 ? t : double.NaN;
                                }
                            }
                            ProductOutput.Temperature(outDir, $"gvar{number}_ir{c + 1}", kelvin, IrWidth, h, files);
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
                        satellites[words[0]] = satellites.GetValueOrDefault(words[0]) + 1;
                        var width = widths.MaxBy(p => p.Value).Key; if (width > 6565) width = 6530;
                        if (width < 1000) continue;                  
                        Words(d, 8 + 90, words, words.Length);
                        var a = id == 1 ? 0 : 2;
                        var got = id == 1 ? disk.GotA : disk.GotB; got[counter * 2] = got[counter * 2 + 1] = true;
                        for (var x = 0; x < IrWidth; x++)
                        {
                            byte Px(int line) { var at = 16 + width * line + x; return x < width && at < words.Length ? (byte)(words[at] >> 2) : (byte)0; }
                            ushort Raw(int line) { var at = 16 + width * line + x; return x < width && at < words.Length ? (ushort)(words[at] & 1023) : (ushort)0; }
                            disk.Counts[a][counter * 2 * IrWidth + x] = Raw(0); disk.Counts[a][(counter * 2 + 1) * IrWidth + x] = Raw(1);
                            disk.Counts[a + 1][counter * 2 * IrWidth + x] = Raw(2); disk.Counts[a + 1][(counter * 2 + 1) * IrWidth + x] = Raw(id == 1 && x < 5146 ? 3 : 2);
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
                    if (h[0] == 11) sounder.Push(d, outDir, files);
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
            sounder.Save(outDir, files);
            return files;
        }

        /// <summary>
        /// Brightness temperature (K) of each 10-bit count of the four infrared channels, 4 x 1024 values, for the imagers of GOES-13, 14 and 15
        /// (the first detector of the manufacturer's tables, as SatDump uses them); null for other satellites.
        /// </summary>
        public static float[]? TemperatureTable(int satellite)
        {
            if (satellite is < 13 or > 15) return null;
            using var s = typeof(Gvar).Assembly.GetManifestResourceStream("SDRCrew.Web.Services.Satellite.Data.gvar_temperatures.bin.gz");
            if (s == null) return null;
            using var zip = new System.IO.Compression.GZipStream(s, System.IO.Compression.CompressionMode.Decompress);
            var all = new MemoryStream(); zip.CopyTo(all);
            var table = new float[4 * 1024];
            Buffer.BlockCopy(all.ToArray(), (satellite - 13) * table.Length * 4, table, 0, table.Length * 4);
            return table;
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
