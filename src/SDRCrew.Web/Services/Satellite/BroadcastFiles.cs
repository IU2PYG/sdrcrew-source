using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// The files that GEONETCast (EUMETCast) and HimawariCast broadcast inside a DVB-S2 transport stream: the Fazzt protocol on PID 4201 (GeoNetCast)
    /// or 1001 (HimawariCast), as read by SatDump (GPL-3). HimawariCast files are bzip2-compressed; its HRIT segments are also put together into
    /// pictures. Encrypted services stay encrypted: files are saved as they are sent. Tried only on streams built from that layout.
    /// </summary>
    public static class BroadcastFiles
    {
        private const int GeoPid = 4201, HimawariPid = 1001, MaxBytes = 200_000_000;

        /// <summary>A transport stream (188-byte packets) that carries one of the two broadcasts.</summary>
        public static bool Looks(string path) => Pid(path) != 0;

        private static int Pid(string path)
        {
            if (!File.Exists(path)) return 0;
            using var f = File.OpenRead(path);
            var b = new byte[188 * 20000];
            var n = f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) / 188;
            if (n < 3 || b[0] != 0x47 || b[188] != 0x47 || b[376] != 0x47) return 0;
            for (var k = 0; k < n; k++)
            {
                var pid = (b[k * 188 + 1] & 0x1F) << 8 | b[k * 188 + 2];
                if (b[k * 188] == 0x47 && pid is GeoPid or HimawariPid) return pid;
            }
            return 0;
        }

        private sealed class Pending
        {
            public string Name = ""; public byte[] Data = Array.Empty<byte>(); public int Size; public bool[] Parts = Array.Empty<bool>();
        }

        public static List<string> Process(string path, string outDir, Action<string>? log = null)
        {
            var files = new List<string>();
            var pid = Pid(path);
            if (pid == 0) return files;
            var himawari = pid == HimawariPid;
            var payload = himawari ? 1411 : 1408;
            var pending = new Dictionary<uint, Pending>();
            var hrit = new List<string>();
            var incomplete = 0;

            void Packet(List<byte> section)
            {
                if (section.Count < 56) return;
                var p = section.Skip(40).ToArray();
                int type = p[1], length = p[3] << 8 | p[2];
                var id = (uint)(p[7] << 24 | p[6] << 16 | p[5] << 8 | p[4]);
                if (length > p.Length) return;
                if (type == 3 && p.Length >= 85)
                {
                    Array.Resize(ref p, 1431);
                    string Text(int at) => at < p.Length ? Encoding.Latin1.GetString(p, at, Math.Max(0, (Array.IndexOf(p, (byte)0, at) is var z && z >= 0 ? z : p.Length) - at)) : "";
                    var name = Text(84);
                    var sizeAt = 84 + name.Length + 56;
                    if (sizeAt + 4 > p.Length || name.Length <= 4) return;
                    var parts = p[73] << 8 | p[72];
                    var size = (long)(uint)(p[sizeAt] | p[sizeAt + 1] << 8 | p[sizeAt + 2] << 16 | p[sizeAt + 3] << 24);
                    if (size <= 0 || size > MaxBytes || (long)parts * payload < size || (long)parts * payload > MaxBytes + payload) return;
                    if (!pending.ContainsKey(id)) pending[id] = new Pending { Name = name, Size = (int)size, Data = new byte[parts * payload], Parts = new bool[parts] };
                }
                else if (type == 1 && pending.TryGetValue(id, out var file))
                {
                    var part = p[9] << 8 | p[8];
                    if (part >= file.Parts.Length || p.Length <= 16) return;
                    Array.Copy(p, 16, file.Data, part * payload, Math.Min(payload, p.Length - 16));
                    file.Parts[part] = true;
                }
                else if (type == 0xFF && pending.Remove(id, out var done)) Finish(done);
            }

            void Finish(Pending file)
            {
                var data = file.Data.AsSpan(0, file.Size).ToArray();
                var complete = file.Parts.All(x => x);
                if (!complete) incomplete++;
                var name = file.Name;
                string folder;
                if (himawari)
                {
                    var at = data.AsSpan().IndexOf("BZh"u8);
                    if (at < 0) return;
                    try { data = Bzip2Reader.Decompress(data, at); }
                    catch (Exception e) when (e is InvalidDataException or IndexOutOfRangeException or ArgumentException) { return; }
                    name = name[..^4];
                    var image = name.Contains("IMG_");
                    if (image) name += ".hrit";
                    folder = image ? "IMAGES" : "ADD";
                }
                else
                {
                    if (name.Length > 45) name = name[..^45];
                    folder = complete ? "COMPLETE" : "INCOMPLETE";
                }
                name = string.Concat(name.Split(Path.GetInvalidFileNameChars()));
                if (name.Trim('.', ' ').Length == 0) return;
                var dir = Path.Combine(outDir, folder);
                Directory.CreateDirectory(dir);
                var to = Path.Combine(dir, name);
                File.WriteAllBytes(to, data);
                files.Add(to);
                if (to.EndsWith(".hrit", StringComparison.Ordinal)) hrit.Add(to);
            }

            var current = new List<byte>(); var open = false;
            using (var f = new BufferedStream(File.OpenRead(path), 1 << 20))
            {
                var t = new byte[188];
                while (f.ReadAtLeast(t, 188, throwOnEndOfStream: false) == 188)
                {
                    if (t[0] != 0x47 || ((t[1] & 0x1F) << 8 | t[2]) != pid) continue;
                    var control = (t[3] >> 4) & 3;
                    if (control == 2) continue;
                    var offset = control == 3 ? t[4] + 1 : 0;
                    if (offset > 184) continue;
                    if ((t[1] & 0x40) != 0)
                    {
                        int pointer = t[4 + offset];
                        if (offset + pointer > 183) continue;
                        if (open) { current.AddRange(new ArraySegment<byte>(t, 5 + offset, pointer)); Packet(current); }
                        current.Clear();
                        current.AddRange(new ArraySegment<byte>(t, 5 + offset + pointer, 183 - offset - pointer));
                        open = true;
                    }
                    else if (open && current.Count < 8192) current.AddRange(new ArraySegment<byte>(t, 4 + offset, 184 - offset));
                }
            }
            if (open) Packet(current);
            Pictures(hrit, Path.Combine(outDir, "IMAGES"), files);
            log?.Invoke($"{(himawari ? "HimawariCast" : "GeoNetCast")}: {files.Count} file" + (incomplete > 0 ? $" ({incomplete} incompleti)" : ""));
            return files;
        }

        /// <summary>HRIT image segments (names ending in _001, _002 …) put one under the other, with the calibration table of their header.</summary>
        private static void Pictures(List<string> segments, string outDir, List<string> files)
        {
            foreach (var group in segments.GroupBy(s => { var n = Path.GetFileNameWithoutExtension(s); var u = n.LastIndexOf('_'); return u > 0 ? n[..u] : n; }))
            {
                var parts = new List<(HritAssembler.LritFile File, int Columns, int Lines, int Bits)>();
                foreach (var path in group.OrderBy(x => x, StringComparer.Ordinal))
                {
                    var file = HritAssembler.FromBytes(File.ReadAllBytes(path));
                    if (file.ImageStructure is { } s && s.Compression == 0 && s.Bits is 8 or 16 && s.Columns > 0 && file.Data.Length >= s.Columns * s.Lines * (s.Bits / 8))
                        parts.Add((file, s.Columns, s.Lines, s.Bits));
                }
                if (parts.Count == 0 || parts.Any(p => p.Columns != parts[0].Columns || p.Bits != parts[0].Bits)) continue;
                int width = parts[0].Columns, height = parts.Sum(p => p.Lines), bits = parts[0].Bits;
                var counts = new int[width * height];
                var at = 0;
                foreach (var p in parts)
                {
                    var d = p.File.Data;
                    for (var k = 0; k < width * p.Lines; k++) counts[at++] = bits == 8 ? d[k] : d[2 * k] << 8 | d[2 * k + 1];
                }
                var max = Math.Max(255, counts.Max());
                var full = bits == 8 ? 255 : max < 1024 ? 1023 : max < 4096 ? 4095 : 65535;
                var png = Path.Combine(outDir, group.Key + ".png");
                PngWriter.Save16(png, counts.Select(v => (ushort)((long)v * 65535 / full)).ToArray(), width, height);
                files.Add(png);
                if (parts[0].File.Headers.TryGetValue(3, out var text) && XritCalibration.Parse(Encoding.Latin1.GetString(text)) is { } table)
                    table.Save(outDir, group.Key, counts, width, height, full, files);
            }
        }
    }
}
