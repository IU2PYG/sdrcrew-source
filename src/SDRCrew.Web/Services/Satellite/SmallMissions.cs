using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// The readers of SatDump's smaller missions, from files of CADUs (sync marker first): DSCOVR EPIC pictures, CryoSat SIRAL echoes, the Argos
    /// channel of SARAL and of the ANGELS nanosatellite, the cameras of UVSQsat-NG and of BlueWalker 3, the
    /// plasma wave receiver (WBD) of Cluster and the particle detectors (GGAK: SKL and SKIF) of Elektro-L. Layouts are those of SatDump (GPL-3); no
    /// public recording of these links is at hand, so they are tried only on frames built from those layouts.
    /// </summary>
    public static class SmallMissions
    {
        private static readonly int[] Sizes = { 224, 259, 1024, 1119, 1223, 1264, 1279 };

        /// <summary>The CADU length of a file that starts with three sync markers at one of the lengths of these missions, else 0.</summary>
        public static int CaduBytes(string path)
        {
            if (!File.Exists(path)) return 0;
            using var f = File.OpenRead(path);
            var b = new byte[3 * 1279];
            var n = f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false);
            bool Sync(int at) => at + 4 <= n && b[at] == 0x1A && b[at + 1] == 0xCF && b[at + 2] == 0xFC && b[at + 3] == 0x1D;
            return Sizes.FirstOrDefault(s => Sync(0) && Sync(s) && Sync(2 * s));
        }

        private static IEnumerable<byte[]> Frames(string path, int size)
        {
            using var f = new BufferedStream(File.OpenRead(path), 1 << 20);
            var b = new byte[size];
            while (f.ReadAtLeast(b, size, throwOnEndOfStream: false) == size)
                if (b[0] == 0x1A && b[1] == 0xCF && b[2] == 0xFC && b[3] == 0x1D) yield return (byte[])b.Clone();
        }

        /// <summary>The pictures and files of whatever of these missions the file holds; empty when it holds none.</summary>
        public static IReadOnlyList<string> Decode(string path, string outDir, Action<string>? log = null)
        {
            var files = new List<string>();
            switch (CaduBytes(path))
            {
                case 1119: StereoSecchi.Decode(Frames(path, 1119), outDir, files, log); break;
                case 224: Ggak(Frames(path, 224), outDir, files); break;
                case 259: Uvsq(Frames(path, 259), outDir, files); break;
                case 1024:
                    Angels(Frames(path, 1024), outDir, files);
                    Saral(Frames(path, 1024), outDir, files);
                    break;
                case 1223: BlueWalker(Frames(path, 1223), outDir, files); break;
                case 1264: Epic(Frames(path, 1264), outDir, files); break;
                case 1279:
                    Siral(Frames(path, 1279), outDir, files);
                    FalconTelemetry.Decode(Frames(path, 1279), outDir, files, log);
                    ClusterWbd(Frames(path, 1279), outDir, files);
                    break;
            }
            if (files.Count > 0) log?.Invoke($"Missioni minori: {files.Count} file");
            return files;
        }

        private static string Out(string dir, string name) { Directory.CreateDirectory(dir); return Path.Combine(dir, name); }

        /// <summary>DSCOVR: on virtual channel 2 the frames carry cpio-like records ("07070…") with a 12-bit JPEG of the EPIC camera at byte 140.</summary>
        private static void Epic(IEnumerable<byte[]> frames, string outDir, List<string> files)
        {
            const int At = 18, Length = 1080;
            var file = new List<byte>();
            void Close()
            {
                if (file.Count > 140 && file[0] == '0')
                {
                    var bytes = file.ToArray();
                    if (Jpeg12.Decode(bytes.AsSpan(140).ToArray()) is { } image)
                    {
                        var name = new string(bytes.Skip(126).Take(8).Select(c => char.IsLetterOrDigit((char)c) || c == '_' || c == '-' ? (char)c : '_').ToArray());
                        var shift = 16 - image.Precision;
                        var path = Out(outDir, $"epic_{files.Count + 1:000}_{name}.png");
                        PngWriter.Save16(path, image.Pixels.Select(v => (ushort)(v << shift)).ToArray(), image.Width, image.Height);
                        files.Add(path);
                    }
                }
                file.Clear();
            }
            foreach (var f in frames)
            {
                if ((f[5] & 0x3F) != 2) continue;
                if (f[At] == '0' && f[At + 1] == '7' && f[At + 2] == '0' && f[At + 3] == '7' && f[At + 4] == '0') Close();
                file.AddRange(new ArraySegment<byte>(f, At, Length));
            }
            Close();
        }

        /// <summary>CryoSat: APID 19 on virtual channel 4 holds 243 signed 8-bit samples of the radar; one line of power spectrum for each packet.</summary>
        private static void Siral(IEnumerable<byte[]> frames, string outDir, List<string> files)
        {
            const int DataAt = 14, DataLength = 1101, Bins = 243;
            var buffer = new List<byte>(); var open = false; var last = -1; var lines = new List<byte[]>();
            var cos = new double[Bins]; var sin = new double[Bins];
            for (var k = 0; k < Bins; k++) { cos[k] = Math.Cos(2 * Math.PI * k / Bins); sin[k] = Math.Sin(2 * Math.PI * k / Bins); }
            void Take()
            {
                var at = 0;
                while (buffer.Count - at >= 6)
                {
                    var n = 7 + ((buffer[at + 4] << 8) | buffer[at + 5]);
                    if (buffer.Count - at < n) break;
                    if ((((buffer[at] & 7) << 8) | buffer[at + 1]) == 19 && n >= 6 + 257) Line(at + 6 + 14);
                    at += n;
                }
                buffer.RemoveRange(0, at);
            }
            void Line(int from)
            {
                var row = new byte[Bins];
                for (var bin = 0; bin < Bins; bin++)
                {
                    double re = 0, im = 0;
                    for (var k = 0; k < Bins / 2; k++)
                    {
                        double i = (sbyte)buffer[from + 2 * k] / 127.0, q = (sbyte)buffer[from + 2 * k + 1] / 127.0;
                        var p = bin * k % Bins;
                        re += i * cos[p] + q * sin[p]; im += q * cos[p] - i * sin[p];
                    }
                    var db = 10 * Math.Log10(re * re + im * im + 1e-20);
                    row[(bin + Bins / 2) % Bins] = (byte)Math.Clamp(db + 100, 0, 255);
                }
                lines.Add(row);
            }
            foreach (var f in frames)
            {
                if (((f[5] >> 1) & 7) != 4) continue;
                if (last >= 0 && f[7] != ((last + 1) & 0xFF)) { buffer.Clear(); open = false; }
                last = f[7];
                var first = ((f[8] << 8) | f[9]) & 0x7FF;
                if (first == 0x7FE) continue;
                var zone = new ArraySegment<byte>(f, DataAt, DataLength);
                if (first < DataLength)
                {
                    if (open) { buffer.AddRange(zone.Slice(0, first)); Take(); }
                    buffer.Clear(); buffer.AddRange(zone.Slice(first)); open = true; Take();
                }
                else if (open) { buffer.AddRange(zone); Take(); }
            }
            if (lines.Count < 8) return;
            var picture = new byte[Bins * lines.Count];
            for (var y = 0; y < lines.Count; y++) lines[y].CopyTo(picture, y * Bins);
            var path = Out(outDir, "siral.png"); PngWriter.Save(path, picture, Bins, lines.Count, 1); files.Add(path);
        }

        /// <summary>
        /// Cluster: the packets of virtual channel 5 carry the minor frames of the wide band data receiver (sync FAF334, 1096 bytes); four of them make
        /// 4352 samples of 8 bits at 27443 Hz from one of the four antennas, saved as a sound file for each antenna.
        /// </summary>
        private static void ClusterWbd(IEnumerable<byte[]> frames, string outDir, List<string> files)
        {
            const int DataAt = 14, DataLength = 1101, Minor = 1096;
            var buffer = new List<byte>(); var open = false; var last = -1;
            var antennas = Enumerable.Range(0, 4).Select(_ => new MemoryStream()).ToArray();
            uint shift = 0; var bit = -1; var minor = new byte[Minor];
            var major = new List<byte>(); var antenna = 0; var locked = true;
            void Frame()
            {
                switch (minor[3] % 4)
                {
                    case 0: major.Clear(); break;
                    case 1: antenna = (minor[5] >> 4) & 3; locked = (minor[5] >> 7) == 0; break;
                    case 2: antenna = (minor[5] >> 4) & 3; break;
                }
                for (var k = 6; k < Minor; k++) if (k != 88 && k != 89) major.Add(minor[k]);
                if (minor[3] % 4 != 3 || major.Count != 4 * 1088) return;
                if (locked) foreach (var v in major) { var s = (short)((v - 127) * 255); antennas[antenna].WriteByte((byte)s); antennas[antenna].WriteByte((byte)(s >> 8)); }
                major.Clear();
            }
            void Bits(byte value)
            {
                for (var k = 7; k >= 0; k--)
                {
                    var b = (value >> k) & 1;
                    shift = ((shift << 1) | (uint)b) & 0xFFFFFF;
                    if (bit >= 0)
                    {
                        minor[bit >> 3] = (byte)(minor[bit >> 3] << 1 | b);
                        if (++bit == Minor * 8) { Frame(); bit = -1; }
                    }
                    else if (shift == 0xFAF334) { minor[0] = 0xFA; minor[1] = 0xF3; minor[2] = 0x34; bit = 24; }
                }
            }
            void Take()
            {
                var at = 0;
                while (buffer.Count - at >= 6)
                {
                    var n = 7 + ((buffer[at + 4] << 8) | buffer[at + 5]);
                    if (buffer.Count - at < n) break;
                    if ((((buffer[at] & 7) << 8) | buffer[at + 1]) != 2047) for (var k = at + 6; k < at + n; k++) Bits(buffer[k]);
                    at += n;
                }
                buffer.RemoveRange(0, at);
            }
            foreach (var f in frames)
            {
                if (((f[5] >> 1) & 7) != 5) continue;
                if (last >= 0 && f[7] != ((last + 1) & 0xFF)) { buffer.Clear(); open = false; }
                last = f[7];
                var first = ((f[8] << 8) | f[9]) & 0x7FF;
                if (first == 0x7FE) continue;
                var zone = new ArraySegment<byte>(f, DataAt - 4, DataLength);
                if (first < DataLength)
                {
                    if (open) { buffer.AddRange(zone.Slice(0, first)); Take(); }
                    buffer.Clear(); buffer.AddRange(zone.Slice(first)); open = true; Take();
                }
                else if (open) { buffer.AddRange(zone); Take(); }
            }
            var names = new[] { "Ez", "Bx", "By", "Ey" };
            for (var a = 0; a < 4; a++)
            {
                if (antennas[a].Length == 0) continue;
                var path = Out(outDir, $"cluster_wbd_{names[a]}.wav"); Wav(path, antennas[a].ToArray(), 27443); files.Add(path);
            }
        }

        private static void Wav(string path, byte[] pcm, int rate)
        {
            using var w = new BinaryWriter(File.Create(path));
            w.Write("RIFF"u8); w.Write(36 + pcm.Length); w.Write("WAVEfmt "u8);
            w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write("data"u8); w.Write(pcm.Length); w.Write(pcm);
        }

        /// <summary>
        /// Elektro-L GGAK: frames of 224 bytes (type, two counters, Moscow time, 209 bytes of data, sum of the bytes). Type 48 is the SKL detector,
        /// type 32 the SKIF spectrometer; both are written as tables (CSV) with SatDump's conversion of the counts.
        /// </summary>
        private static void Ggak(IEnumerable<byte[]> frames, string outDir, List<string> files)
        {
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            var skl = new System.Text.StringBuilder(); var skif = new System.Text.StringBuilder();
            foreach (var f in frames)
            {
                var sum = 0; for (var i = 0; i < 222; i++) sum += f[i];
                if ((sum & 0xFFFF) != (f[222] << 8 | f[223]) || (f[4] != 48 && f[4] != 32)) continue;
                var seconds = (uint)(f[9] << 24 | f[10] << 16 | f[11] << 8 | f[12]);
                var time = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seconds - 3 * 3600.0);
                const int Data = 13;
                if (f[4] == 48)
                    for (var r = 0; r < 14; r++)
                    {
                        var at = Data + r * 14 + 3;
                        skl.Append(time.ToString("yyyy-MM-dd HH:mm:ss", culture));
                        for (var c = 0; c < 11; c++)
                        {
                            if (c == 10) skl.Append(',');       // channel 11 of the documents does not exist
                            var v = c is 0 or 9 ? Math.Exp((f[at + c] - 67) / 29.02) * 1000 : f[at + c] * 10.0;
                            skl.Append(',').Append(v.ToString("0.###", culture));
                        }
                        skl.Append('\n');
                    }
                else
                    for (var r = 0; r < 13; r++)
                    {
                        var at = Data + r * 15 + 3;
                        for (var k = 0; k < 10; k++)
                        {
                            var (channel, value) = SkifValue(f[at], k + 1, f[at + 2 + k]);
                            skif.Append(time.AddSeconds(r).ToString("yyyy-MM-dd HH:mm:ss", culture)).Append(',').Append(channel).Append(',').Append(value.ToString("0.###", culture)).Append('\n');
                        }
                    }
            }
            if (skl.Length > 0)
            {
                var path = Out(outDir, "ggak_skl.csv");
                File.WriteAllText(path, "utc," + string.Join(',', Enumerable.Range(1, 12).Select(c => "ch" + c)) + "\n" + skl); files.Add(path);
            }
            if (skif.Length > 0) { var path = Out(outDir, "ggak_skif.csv"); File.WriteAllText(path, "utc,channel,value\n" + skif); files.Add(path); }
        }

        // Which bytes of which record type (the first byte) belong to which SKIF channel, as SatDump's table: "positions: record types".
        private static readonly (string Name, string Where, double Scale)[] Skif = BuildSkif();

        private static (string, string, double)[] BuildSkif()
        {
            const string main = "10 133 137 2 6 130 134 138 3 7 131 135 1 4 8 132 136 193 5 9", odd = "2 4 6 8 10 131 133 135 137 193", low = "1 3 5 7 9 130 132 134 136 138";
            var list = new List<(string, string, double)>
            {
                ("SKIF_1", "3:" + main, 1), ("SKIF_2", "4:" + main, 1), ("SKIF_3", "5:" + main, 1), ("SKIF_3", "9:130 134 138 3 7 132 136 1 5 9", 0.5),
                ("E1", "10:" + odd, 1), ("E2", "1:1 3 130 131 133", 1), ("E3", "1:2 132 193", 1), ("E4", "6:" + low, 1), ("E5", "6:" + odd, 1),
                ("E6", "1:5 135", 1), ("E7", "1:6 136", 1), ("E8", "1:7 137", 1), ("E9", "1:8 138", 1), ("E10", "1:9 10", 1),
                ("P1", "10:3 5 7 9 130 132 134 136 138", 1), ("P2", "1:4 134", 1), ("P3", "9:" + odd, 1), ("P4", "8:" + low, 1),
                ("P5", "8:10 133 137 2 6 131 135 193 4 8", 1), ("P6", "7:10 133 137 2 6 131 135 4 8 193", 0.5), ("P6", "7:130 134 138 3 7 1 132 136 5 9", 1),
                ("P7", "2:1 132 135 193 4 130 133 136 2 5 131 134 137 3 6", 1), ("P8", "2:7", 1), ("P9", "2:8 138", 1), ("P10", "2:9 10", 1),
            };
            return list.ToArray();
        }

        public static (string Channel, double Value) SkifValue(int type, int position, byte raw)
        {
            string name = "?"; double scale = 1;
            foreach (var (n, where, s) in Skif)
            {
                var colon = where.IndexOf(':');
                if (int.Parse(where.AsSpan(0, colon)) != position || !(" " + where[(colon + 1)..] + " ").Contains(" " + type + " ")) continue;
                name = n; scale = s; break;
            }
            double v = name switch
            {
                "E1" or "E2" => raw * 17710.0, "E3" => raw * 12710.0, "E4" or "E5" => raw * 3710.0, "E6" => raw * 2710.0, "E7" => raw * 1310.0,
                "E8" => raw * 910.0, "E9" => raw * 610.0, "E10" => raw * 220.0, "P1" or "P2" => raw * 187710.0, "P3" or "P4" => raw * 107710.0,
                "P5" => Math.Exp((raw + 180) / 14.5), "P6" => Math.Exp((raw + 180) / 17.5) * scale, "P7" => Math.Exp((raw + 200) / 22.0),
                "P8" => Math.Exp((raw + 215) / 25.0), "P9" => Math.Exp((raw + 200) / 25.0), "P10" => Math.Exp((raw + 160) / 23.0),
                _ => Math.Exp((raw + 230.1144214) / 28.68) * scale,
            };
            return (name, v);
        }

        /// <summary>ANGELS: frames of virtual channel 1 and type 17 carry, in five pieces (byte 32 numbers them), one 4096-point spectrum of the Argos band.</summary>
        private static void Angels(IEnumerable<byte[]> frames, string outDir, List<string> files)
        {
            const int Width = 4096;
            var lines = new List<byte[]>(); var line = new byte[Width]; var seen = 0;
            foreach (var f in frames)
            {
                if (f[15] != 17 || (f[5] & 0x3F) != 1) continue;
                int count = f[32];
                if (count is < 1 or > 5) continue;
                Array.Copy(f, 52, line, (count - 1) * 841, count == 5 ? 728 : 842);
                seen |= 1 << (count - 1);
                if (count != 5) continue;
                if (seen == 31) { lines.Add(line); line = new byte[Width]; }
                seen = 0;
            }
            if (lines.Count < 8) return;
            var picture = new byte[Width * lines.Count];
            for (var y = 0; y < lines.Count; y++) lines[y].CopyTo(picture, y * Width);
            var path = Out(outDir, "argos_fft.png"); PngWriter.Save(path, picture, Width, lines.Count, 1); files.Add(path);
        }

        /// <summary>SARAL: the Argos data are the packets of APID 36 on virtual channel 1, saved as they are (header and 876 bytes).</summary>
        private static void Saral(IEnumerable<byte[]> frames, string outDir, List<string> files)
        {
            const int DataAt = 14, DataLength = 882;
            var buffer = new List<byte>(); var open = false; var last = -1; var data = new MemoryStream(); var packets = 0;
            void Take()
            {
                var at = 0;
                while (buffer.Count - at >= 6)
                {
                    var n = 7 + ((buffer[at + 4] << 8) | buffer[at + 5]);
                    if (buffer.Count - at < n) break;
                    if ((((buffer[at] & 7) << 8) | buffer[at + 1]) == 36 && n >= 882) { for (var k = 0; k < 882; k++) data.WriteByte(buffer[at + k]); packets++; }
                    at += n;
                }
                buffer.RemoveRange(0, at);
            }
            foreach (var f in frames)
            {
                if ((f[5] & 0x3F) != 1) continue;
                var counter = (f[6] << 16) | (f[7] << 8) | f[8];
                if (last >= 0 && counter != ((last + 1) & 0xFFFFFF)) { buffer.Clear(); open = false; }
                last = counter;
                var first = ((f[12] << 8) | f[13]) & 0x7FF;
                if (first == 0x7FE) continue;
                var zone = new ArraySegment<byte>(f, DataAt, DataLength);
                if (first < DataLength)
                {
                    if (open) { buffer.AddRange(zone.Slice(0, first)); Take(); }
                    buffer.Clear(); buffer.AddRange(zone.Slice(first)); open = true; Take();
                }
                else if (open) { buffer.AddRange(zone); Take(); }
            }
            if (packets < 5) return;
            var path = Out(outDir, "argos.ccsds"); File.WriteAllBytes(path, data.ToArray()); files.Add(path);
        }

        /// <summary>UVSQsat-NG: channel 202 (byte 15) sends a JPEG in 180-byte pieces, channel 210 a raw 16-bit picture of 1023 x 1083 in 188-byte pieces.</summary>
        private static void Uvsq(IEnumerable<byte[]> frames, string outDir, List<string> files)
        {
            var jpeg = new SortedDictionary<int, SortedDictionary<int, byte[]>>(); var raw = new SortedDictionary<int, SortedDictionary<int, byte[]>>();
            foreach (var f in frames)
            {
                int channel = f[15];
                if (channel != 202 && channel != 210) continue;
                int id = f[33] << 8 | f[34], count = (f[35] << 8 | f[36]) - (channel == 202 ? 3 : 0), chunk = channel == 202 ? 180 : 188;
                if (count < 0) continue;
                var set = channel == 202 ? jpeg : raw;
                if (!set.TryGetValue(id, out var pieces)) set[id] = pieces = new();
                pieces[count] = f.AsSpan(37, chunk).ToArray();
            }
            foreach (var (id, pieces) in jpeg)
            {
                var bytes = new byte[(pieces.Keys.Max() + 1) * 180];
                foreach (var (k, piece) in pieces) piece.CopyTo(bytes, k * 180);
                var path = Out(outDir, $"uvsq_{id}.jpg"); File.WriteAllBytes(path, bytes); files.Add(path);
            }
            const int Width = 1023, Height = 1083;
            foreach (var (id, pieces) in raw)
            {
                var bytes = new byte[Math.Max(Width * Height * 2 + 14, (pieces.Keys.Max() + 1) * 188)];
                foreach (var (k, piece) in pieces) piece.CopyTo(bytes, k * 188);
                var pixels = new ushort[Width * Height];
                for (var i = 0; i < pixels.Length; i++) pixels[i] = (ushort)(bytes[14 + 2 * i] | bytes[15 + 2 * i] << 8);
                var path = Out(outDir, $"uvsq_raw_{id}.png"); PngWriter.Save16(path, pixels, Width, Height); files.Add(path);
            }
        }

        /// <summary>BlueWalker 3: frames of type 217 carry packets of 198-byte payloads (bytes 19-20 say where one ends); joined, they are a series of JPEG files.</summary>
        private static void BlueWalker(IEnumerable<byte[]> frames, string outDir, List<string> files)
        {
            const int Payload = 198;
            var packet = new List<byte>(); var stream = new List<byte>();
            foreach (var f in frames)
            {
                if (f[5] != 217) continue;
                var end = f[20] << 8 | f[19];
                if (end == Payload) packet.AddRange(new ArraySegment<byte>(f, 21, Payload));
                else if (end < Payload)
                {
                    packet.AddRange(new ArraySegment<byte>(f, 21, end));
                    if (packet.Count > 8) stream.AddRange(packet.Skip(8));
                    packet.Clear();
                    packet.AddRange(new ArraySegment<byte>(f, 21 + end, Payload - end));
                }
            }
            var all = stream.ToArray(); var starts = new List<int>();
            for (var i = 0; i + 3 < all.Length; i++)
                if (all[i] == 0xFF && all[i + 1] == 0xD8 && all[i + 2] == 0xFF && all[i + 3] == 0xE0) starts.Add(i);
            for (var k = 0; k < starts.Count; k++)
            {
                var to = k + 1 < starts.Count ? starts[k + 1] : all.Length;
                var path = Out(outDir, $"bluewalker3_{k + 1:000}.jpg"); File.WriteAllBytes(path, all.AsSpan(starts[k], to - starts[k]).ToArray()); files.Add(path);
            }
        }
    }
}
