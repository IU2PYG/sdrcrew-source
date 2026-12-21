using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// The space weather beacon of the STEREO probes (CADUs of 1119 bytes, virtual channel 7): the S/WAVES radio spectrogram and the SECCHI camera
    /// pictures, after SatDump (GPL-3). The HI2 camera uses the Rice scheme of SOHO (NRL, M. R. Grunes and K. Hoppel), decoded here; the other
    /// cameras send ICER blocks, for which SatDump itself calls an external program: they are saved as they are (.icer), with their header data.
    /// Tried only on frames built from this layout.
    /// </summary>
    public static class StereoSecchi
    {
        private sealed class Assembler
        {
            private readonly List<byte> _wip = new();
            private string _name = ""; private double _time; private int _wheel;

            public string Name => _name; public double Time => _time; public int Wheel => _wheel;

            public void Push(ReadOnlySpan<byte> payload, Action<Assembler, byte[]> image)
            {
                var pointer = payload[6] << 8 | payload[7];
                if (pointer >= 258 && pointer != 0x7FF) return;
                if (pointer == 0x7FF) { if (_wip.Count < 1 << 20) _wip.AddRange(payload.Slice(8, 258).ToArray()); return; }
                _wip.AddRange(payload.Slice(8, pointer).ToArray());
                Block(image);
                _wip.Clear();
                _wip.AddRange(payload.Slice(8 + pointer, 258 - pointer).ToArray());
                while (Block(image)) { }
            }

            private bool Block(Action<Assembler, byte[]> image)
            {
                if (_wip.Count < 6) return false;
                int count = (_wip[0] & 7) << 8 | _wip[1], type = _wip[2] >> 6, length = (_wip[4] << 8 | _wip[5]) + 1;
                if (count == 0x7FF || _wip.Count - 6 < length) return false;
                var data = _wip.GetRange(6, length).ToArray();
                _wip.RemoveRange(0, 6 + length);
                if (type == 1 && data.Length >= 80)
                {
                    _name = new string(Encoding.ASCII.GetString(data, 0, 13).TakeWhile(c => c != '\0').Where(c => char.IsLetterOrDigit(c) || c is '.' or '_').ToArray());
                    _wheel = data[20];
                    _time = BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(72)) - 378691200;
                }
                else if (type == 0)
                {
                    image(this, data);
                    _name = ""; _time = 0; _wheel = 0;
                }
                return true;
            }
        }

        public static void Decode(IEnumerable<byte[]> frames, string outDir, List<string> files, Action<string>? log = null)
        {
            var cameras = new[] { new Assembler(), new Assembler(), new Assembler(), new Assembler() };
            var names = new[] { "cor2", "hi1", "hi2", "euvi" };
            var waves = new List<byte>(); var number = 0; var icer = 0;
            var list = new StringBuilder();
            foreach (var f in frames)
            {
                if ((f[5] & 0x3F) != 7) continue;
                for (var i = 0; i < 4; i++)
                {
                    var at = 25 + i * 272;
                    var apid = (f[at] & 7) << 8 | f[at + 1];
                    var payload = f.AsSpan(at + 6, 266);
                    if (apid == 1393) waves.AddRange(payload.Slice(20, 162).ToArray());
                    else if (apid is >= 1137 and <= 1140)
                    {
                        var camera = apid - 1137;
                        cameras[camera].Push(payload, (a, data) =>
                        {
                            var name = camera == 3 ? a.Wheel switch { 10 => "euvi_195", 4 => "euvi_304", _ => "euvi" } : names[camera];
                            var time = a.Time > 0 && a.Time < 4e9 ? DateTimeOffset.FromUnixTimeSeconds((long)a.Time).UtcDateTime.ToString("yyyy-MM-dd_HH-mm-ss") : "";
                            name = $"{name}_{(time.Length > 0 ? time : (++number).ToString("000"))}";
                            Directory.CreateDirectory(outDir);
                            string path;
                            if (camera == 2 && Rice(data) is { } picture && picture.Width == 256 && picture.Height == 256)
                            {
                                path = Path.Combine(outDir, name + ".png");
                                PngWriter.Save16(path, picture.Pixels, picture.Width, picture.Height);
                            }
                            else { path = Path.Combine(outDir, name + ".icer"); File.WriteAllBytes(path, data); icer++; }
                            files.Add(path);
                            list.Append(Path.GetFileName(path)).Append(',').Append(a.Name).Append(',').Append(time).Append('\n');
                        });
                    }
                }
            }
            if (waves.Count >= 162 * 8)
            {
                Directory.CreateDirectory(outDir);
                var path = Path.Combine(outDir, "s_waves.png");
                PngWriter.Save(path, waves.ToArray(), 162, waves.Count / 162, 1); files.Add(path);
            }
            if (list.Length > 0) { var path = Path.Combine(outDir, "secchi.csv"); File.WriteAllText(path, "file,onboard_name,utc\n" + list); files.Add(path); }
            if (icer > 0) log?.Invoke($"STEREO: {icer} blocchi immagine ICER salvati senza decodificarli");
        }

        /// <summary>A picture of the SOHO LASCO/EIT Rice scheme: packets of 16-bit words, one for the image header and one for each 64 x 64 block.</summary>
        public static (ushort[] Pixels, int Width, int Height)? Rice(byte[] data)
        {
            if (data.Length < 4) return null;
            int First(bool swapped) => (swapped ? data[1] << 8 | data[0] : data[0] << 8 | data[1]) >> 5;
            var swap = First(false) is not (2045 or 2047) && First(true) is 2045 or 2047;
            var bytes = (byte[])data.Clone();
            if (swap) for (var i = 0; i + 1 < bytes.Length; i += 2) (bytes[i], bytes[i + 1]) = (bytes[i + 1], bytes[i]);

            var at = 0; var bit = 0; var end = 0; long sum = 0; var over = false;
            int Read(int n)
            {
                uint v = 0;
                sum += n;
                for (var k = 0; k < n; k++)
                {
                    if (at >= end) { over = true; return 0; }
                    v = v << 1 | (uint)((bytes[at] >> (7 - bit)) & 1);
                    if (++bit == 8) { bit = 0; at++; }
                }
                sum += v;
                return (int)v;
            }
            static int Need(long v) { var n = 0; while (v > 0) { v >>= 1; n++; } return n; }

            ushort[]? image = null; int width = 0, height = 0, method = 0, min = 0, max = 0, signed = 0, shift = 0, root = 0, bits = 0, across = 1;
            var block = new long[4096]; var predict = new int[4096]; var adapt = new int[16];
            var start = 0; var good = 0;
            while (start + 4 <= bytes.Length)
            {
                at = start; bit = 0; end = start + 4; over = false;
                var number = Read(11);
                var words = Read(14);
                end = start + words * 2;
                if (words < 2 || end > bytes.Length) { start += 2; continue; }
                sum = 11 + number + 14;                  // the checksum counts the block number and the field widths, not the length
                var ok = true;
                if (number == 2045 && image == null)
                {
                    method = Read(3);
                    int c1 = Read(6), c2 = Read(6), r1 = Read(6), r2 = Read(6);
                    max = Read(16); min = Read(Need(max)); signed = Read(1); shift = Read(4); root = Read(1);
                    across = c2 - c1 + 1; width = across * 64; height = (r2 - r1 + 1) * 64; bits = Need(max - min);
                    for (var k = 0; k < 12; k++) Read(Need(1 << k));
                    ok = method is 0 or 1 && min <= max && width is > 0 and <= 2048 && height is > 0 and <= 2048;
                    if (ok) image = new ushort[width * height];
                }
                else if (number < 34 * 34 && image != null)
                {
                    if (method == 0) for (var i = 0; i < 4096; i++) block[i] = Read(16);
                    else
                    {
                        var top = (Read(bits) + min) & 0xFFFF;
                        var topBits = Need(top);
                        var first = (Read(topBits) + min) & 0xFFFF;
                        predict[0] = first; block[0] = first;
                        var low = Read(4);
                        var size = Read(3);
                        for (var i = 0; i < 16; i++) adapt[i] = Read(size) + low;
                        for (var i = 1; i < 4096 && ok && !over; i++)
                        {
                            int y = i >> 6, x = i - (y << 6), total = 0, n = 0;
                            if (y > 0)
                            {
                                if (x > 0) { total += predict[i - 65]; n++; }
                                total += predict[i - 64]; n++;
                                if (x < 63) { total += predict[i - 63]; n++; }
                            }
                            if (x > 0) { total += predict[i - 1]; n++; }
                            predict[i] = (total + (n >> 1)) / n;
                            var a = adapt[(x >> 4) + ((y >> 4) << 2)];
                            int value;
                            if (a == 15) value = (Read(topBits) + min) & 0xFFFF;
                            else if (a > 0)
                            {
                                int high = 0, last = 0, limit = (top >> a) - 1;
                                while (!over && (last = Read(1)) == 0 && high < (limit & 0xFFFF)) high++;
                                if (last == 0) high++;
                                var difference = (long)(((high << a) | Read(a)) & 0xFFFF);
                                long theta = Math.Min(top - predict[i], predict[i]);
                                if (difference <= theta + theta) difference = (difference & 1) != 0 ? -(difference + 1) / 2 : difference / 2;
                                else { difference -= theta; if (theta != predict[i]) difference = -difference; }
                                value = (int)(predict[i] + difference);
                            }
                            else value = predict[i];
                            if (value > top || value < 0) { ok = false; break; }
                            predict[i] = value; block[i] = value;
                        }
                    }
                }
                else { start = end; continue; }

                var expected = (int)(15 & (sum + (sum >> 4) + (sum >> 8) + (sum >> 12)));
                if (!ok || over || Read(4) != expected) { start += 2; continue; }
                if (number < 34 * 34)
                {
                    int bx = number % across, by = number / across;
                    if (bx < width / 64 && by < height / 64)
                    {
                        for (var i = 0; i < 4096; i++)
                        {
                            var v = block[i];
                            if (v < min || v > max) v = Math.Clamp(v, min, max);
                            if (root != 0) v = v * v + v;
                            if (shift != 0) v = (v << shift) + (1 << (shift - 1));
                            if (signed != 0) v -= 32768;
                            image![by * 64 * width + bx * 64 + (i >> 6) * width + (i & 63)] = (ushort)v;
                        }
                        good++;
                    }
                }
                start = end;
            }
            return image != null && good > 0 ? (image, width, height) : null;
        }
    }
}
