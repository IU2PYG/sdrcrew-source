using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// GOES-R GRB (GOES Rebroadcast): a file of 2048-byte frames (sync marker 1ACFFC1D first) carrying the ABI imager, the SUVI solar imager and the GLM lightning mapper on virtual
    /// channels 5 (right-hand polarisation) and 6 (left-hand). The packets are rebuilt from the frames, joined into payloads that carry a CRC, and each payload is an ABI or SUVI
    /// image block (JPEG 2000 or raw 16-bit), a GLM list of flashes, groups or events, or an XML description. Ported from SatDump's <c>goes_support</c> plugin
    /// (<c>grb</c>; GPL-3, credited in the program). Images are raw counts. A scan is saved when the next one begins, so the last scan of a file is not.
    /// </summary>
    public static class GoesGrb
    {
        private const int FrameBytes = 2048, ZoneBytes = 2034, ZoneAt = 12;
        private static readonly uint[] Crc32Table = Enumerable.Range(0, 256).Select(i => { var c = (uint)i; for (var j = 0; j < 8; j++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; return c; }).ToArray();
        private static uint Crc32(byte[] b, int from, int count) { var c = 0xFFFFFFFFu; for (var i = 0; i < count; i++) c = Crc32Table[(c ^ b[from + i]) & 0xFF] ^ (c >> 8); return c ^ 0xFFFFFFFFu; }

        private static bool IsSync(byte[] b, int o) => b[o] == 0x1A && b[o + 1] == 0xCF && b[o + 2] == 0xFC && b[o + 3] == 0x1D;

        /// <summary>True for a file of 2048-byte frames: among the first 40 positions at least 8 start with the sync marker on virtual channel 5, 6 or the fill channel 63 and have none half a frame on.</summary>
        public static bool Looks(string path)
        {
            try
            {
                using var f = File.OpenRead(path); if (f.Length < FrameBytes * 64L) return false;
                var b = new byte[FrameBytes * 40]; if (f.Read(b, 0, b.Length) != b.Length) return false;
                var good = 0;
                for (var i = 0; i < 40; i++) { var o = i * FrameBytes; if (!IsSync(b, o) || (i < 39 && IsSync(b, o + 1024))) continue; var vc = b[o + 5] & 0x3F; if (vc == 5 || vc == 6 || vc == 63) good++; }
                return good >= 8;
            }
            catch { return false; }
        }

        /// <summary>The 2048-byte frames of a file, kept only where the sync marker is where it should be.</summary>
        public static IEnumerable<byte[]> Frames(string path)
        {
            using var f = new BufferedStream(File.OpenRead(path), 1 << 22); var b = new byte[FrameBytes];
            while (f.ReadAtLeast(b, FrameBytes, throwOnEndOfStream: false) == FrameBytes) { if (IsSync(b, 0)) yield return (byte[])b.Clone(); }
        }

        /// <summary>Packets of one virtual channel, rebuilt from the frames: the packet zone is 2034 bytes from byte 12 and the first header pointer (bytes 10-11) closes the packet in progress.</summary>
        private sealed class Demux
        {
            private readonly List<byte> _buf = new(); private int _last = -1; private readonly List<byte[]> _done = new();
            public List<byte[]> Work(byte[] f)
            {
                _done.Clear();
                var count = (f[6] << 16) | (f[7] << 8) | f[8];
                if (_last >= 0 && count != ((_last + 1) & 0xFFFFFF)) _buf.Clear();
                _last = count;
                var first = ((f[10] & 7) << 8) | f[11];
                if (first == 2046) return _done;                                   // idle zone
                if (first < 2047 && first >= ZoneBytes) return _done;
                if (first < 2047)
                {
                    if (_buf.Count > 0) { for (var i = 0; i < first; i++) _buf.Add(f[ZoneAt + i]); Take(); }
                    _buf.Clear(); for (var i = first; i < ZoneBytes; i++) _buf.Add(f[ZoneAt + i]); Take();
                }
                else if (_buf.Count > 0) { for (var i = 0; i < ZoneBytes; i++) _buf.Add(f[ZoneAt + i]); Take(); }
                return _done;
            }
            private void Take()
            {
                var at = 0;
                while (_buf.Count - at >= 6)
                {
                    var n = 7 + ((_buf[at + 4] << 8) | _buf[at + 5]); if (_buf.Count - at < n) break;
                    _done.Add(_buf.GetRange(at, n).ToArray()); at += n;
                }
                _buf.RemoveRange(0, at);
            }
        }

        private sealed class Payload { public int Apid; public int Variant; public readonly List<byte> Data = new(); public bool InProgress, Valid = true; }

        /// <summary>Joins the packets of each APID into payloads: first/unsegmented packets (flags 1 and 3) begin one, the last (flag 2) ends it, and every packet ends with a CRC-32 of the packet before it.</summary>
        private sealed class Assembler
        {
            private readonly Dictionary<int, Payload> _cur = new(); public Action<Payload>? Process; public int BadCrc;
            private static bool CrcOk(byte[] pkt) { if (pkt.Length < 6 + 8 + 4) return false; var n = pkt.Length - 4; var sent = ((uint)pkt[n] << 24) | ((uint)pkt[n + 1] << 16) | ((uint)pkt[n + 2] << 8) | pkt[n + 3]; return Crc32(pkt, 0, n) == sent; }
            public void Work(byte[] pkt)
            {
                var apid = ((pkt[0] & 7) << 8) | pkt[1]; if (apid == 2047) return;
                if (pkt.Length < 6 + 8 + 4) return;
                var flag = pkt[2] >> 6;
                if (!_cur.TryGetValue(apid, out var cur)) _cur[apid] = cur = new Payload();
                if (flag == 1 || flag == 3)
                {
                    if (cur.InProgress && cur.Valid) Process?.Invoke(cur);
                    cur = new Payload(); _cur[apid] = cur;
                    if (!CrcOk(pkt)) { BadCrc++; return; }
                    cur.Apid = apid; cur.Variant = ((pkt[6 + 6] & 7) << 2) | (pkt[6 + 7] >> 6);
                    for (var i = 6 + 8; i < pkt.Length - 4; i++) cur.Data.Add(pkt[i]);
                    cur.InProgress = true;
                }
                else
                {
                    if (!CrcOk(pkt)) { BadCrc++; cur.InProgress = false; cur.Valid = false; return; }
                    if (cur.InProgress && cur.Apid == apid) for (var i = 6 + 8; i < pkt.Length - 4; i++) cur.Data.Add(pkt[i]);
                    if (flag == 2 && cur.InProgress) { if (cur.Valid) Process?.Invoke(cur); cur.InProgress = false; }
                }
            }
        }

        // ---------------------------------------------------------------- products
        private enum Zone { FullDisk, Conus, Meso1, Meso2 }
        private static string ZoneName(Zone z) => z switch { Zone.FullDisk => "FULLDISK", Zone.Conus => "CONUS", Zone.Meso1 => "MESO1", _ => "MESO2" };
        // size of a scan in 1 km pixels... (full disk 10848, CONUS 5000x3000, mesoscale 1000x1000) and, per channel, the pixel size in km and the bits per sample
        private static (int W, int H) ScanSize(Zone z) => z switch { Zone.FullDisk => (10848, 10848), Zone.Conus => (5000, 3000), _ => (1000, 1000) };
        private static readonly (double Res, int Bits)[] Channels = { (1.0, 10), (0.5, 12), (1.0, 10), (2.0, 11), (1.0, 10), (2.0, 10), (2.0, 14), (2.0, 12), (2.0, 11), (2.0, 12), (2.0, 12), (2.0, 11), (2.0, 12), (2.0, 12), (2.0, 12), (2.0, 10) };
        // image APIDs: mode 6 full disk 0x90, CONUS 0xB0, meso 0xD0 and 0xF0; mode 3 the same from 0x110 to 0x170; mode 4 full disk 0x190 and CONUS 0x1A0. Metadata is 0x10 below each.
        private static readonly (int Base, Zone Z)[] ImageBases = { (0x90, Zone.FullDisk), (0xB0, Zone.Conus), (0xD0, Zone.Meso1), (0xF0, Zone.Meso2), (0x110, Zone.FullDisk), (0x130, Zone.Conus), (0x150, Zone.Meso1), (0x170, Zone.Meso2), (0x190, Zone.FullDisk), (0x1A0, Zone.Conus) };
        private static readonly string[] SuviChannels = { "Fe094", "Fe132", "Fe171", "Fe195", "Fe284", "Fe304" };

        private static bool AbiImage(int apid, out Zone z, out int ch) { foreach (var (b, zz) in ImageBases) if (apid >= b && apid < b + 16) { z = zz; ch = apid - b + 1; return true; } z = default; ch = 0; return false; }
        private static bool AbiMeta(int apid, out Zone z, out int ch) { foreach (var (b, zz) in ImageBases) if (apid >= b - 0x10 && apid < b) { z = zz; ch = apid - (b - 0x10) + 1; return true; } z = default; ch = 0; return false; }

        // J2000 epoch (2000-01-01 12:00 UTC) plus seconds and, as SatDump reads it, the microsecond field divided by 1000
        private static double UtcTime(byte[] d, int at) => (4383 + 6574) * 86400.0 + 12 * 3600 + (double)(uint)((d[at] << 24) | (d[at + 1] << 16) | (d[at + 2] << 8) | d[at + 3]) + (double)(uint)((d[at + 4] << 24) | (d[at + 5] << 16) | (d[at + 6] << 8) | d[at + 7]) / 1000.0f;
        private static string Stamp(double t) => DateTimeOffset.FromUnixTimeSeconds((long)t).UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        private static uint U32(byte[] d, int o) => ((uint)d[o] << 24) | ((uint)d[o + 1] << 16) | ((uint)d[o + 2] << 8) | d[o + 3];

        /// <summary>One scan being filled block by block; written when the next one starts. Very large scans are kept at half size in each direction.</summary>
        private sealed class Scan
        {
            private readonly int _w, _h, _f; private readonly ushort[] _px; private readonly int _shift; public double Time = -1; public bool Has;
            public Scan(int w, int h, int shift) { _f = (long)w * h > 130_000_000L ? 2 : 1; _w = w / _f; _h = h / _f; _px = new ushort[_w * _h]; _shift = shift; }
            public int Width => _w; public int Height => _h; public int Factor => _f; public ushort[] Pixels => _px;
            public void Put(Jpeg2000.Image img, int x0, int y0)
            {
                if (img.Components < 1) return; var d = img.Data[0];
                for (var y = 0; y < img.Height; y++)
                {
                    var yy = y0 + y; if (yy % _f != 0) continue; yy /= _f; if (yy < 0 || yy >= _h) continue;
                    for (var x = 0; x < img.Width; x++)
                    {
                        var xx = x0 + x; if (xx % _f != 0) continue; xx /= _f; if (xx < 0 || xx >= _w) continue;
                        var v = d[y * img.Width + x]; if (v < 0) v = 0; _px[yy * _w + xx] = (ushort)(v << _shift);
                    }
                }
            }
        }

        /// <summary>
        /// SatDump's "ABI False Color" (the colour tables of the WxStar project): the visible channel 2, through its curve, and the infrared channel 13
        /// choose a colour in a 256 x 256 table; black where channel 2 is saturated (no data). The picture has the size of channel 13.
        /// </summary>
        public static byte[] FalseColor(ushort[] visible, int vw, int vh, ushort[] infrared, int w, int h)
        {
            using var s = typeof(GoesGrb).Assembly.GetManifestResourceStream("SDRCrew.Web.Services.Satellite.Data.abi_false_color.bin.gz")!;
            using var zip = new System.IO.Compression.GZipStream(s, System.IO.Compression.CompressionMode.Decompress);
            var table = new byte[256 + 256 * 256 * 3]; zip.ReadExactly(table);
            var rgb = new byte[w * h * 3];
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                {
                    var v = visible[(int)((long)y * vh / h) * vw + (int)((long)x * vw / w)];
                    if (v == ushort.MaxValue) continue;
                    var at = 256 + (table[v >> 8] * 256 + (infrared[y * w + x] >> 8)) * 3;
                    Array.Copy(table, at, rgb, (y * w + x) * 3, 3);
                }
            return rgb;
        }

        public sealed record Result(int Packets, int Payloads, int BadCrc, IReadOnlyList<string> Files);

        /// <summary>Decodes a file of GRB frames into pictures, GLM lists and XML descriptions under <paramref name="outDir"/>.</summary>
        public static Result Decode(string path, string outDir, Action<string>? log = null)
        {
            Directory.CreateDirectory(outDir);
            var files = new List<string>(); var packets = 0; var payloads = 0;
            var abi = new Dictionary<(Zone, int), Scan>(); var suvi = new Dictionary<int, Scan>();
            // for the composites of the same time and zone: channels 1, 3 and 5 (RGB) and channels 2 and 13 (false colour)
            var comp = new Dictionary<Zone, (double Time, Dictionary<int, (ushort[] Px, int W, int H)> Ch)>();
            void SavePng(string file, ushort[] px, int w, int h, int ch = 1) { Directory.CreateDirectory(Path.GetDirectoryName(file)!); PngWriter.Save16(file, px, w, h, ch); files.Add(file); }
            void FlushComposite(Zone z)
            {
                if (!comp.TryGetValue(z, out var c) || c.Time < 0) return;
                if (c.Ch.TryGetValue(1, out var b) && c.Ch.TryGetValue(3, out var g) && c.Ch.TryGetValue(5, out var r) && b.W == g.W && g.W == r.W && b.H == g.H && g.H == r.H)
                {
                    var rgb = new ushort[b.W * b.H * 3];
                    for (var i = 0; i < b.W * b.H; i++) { rgb[3 * i] = r.Px[i]; rgb[3 * i + 1] = g.Px[i]; rgb[3 * i + 2] = b.Px[i]; }
                    var st = Stamp(c.Time); SavePng(Path.Combine(outDir, "ABI", ZoneName(z), st, $"ABI_{ZoneName(z)}_RGB135_{st}.png"), rgb, b.W, b.H, 3);
                }
                if (c.Ch.TryGetValue(2, out var vis) && c.Ch.TryGetValue(13, out var ir))
                {
                    var st = Stamp(c.Time); var file = Path.Combine(outDir, "ABI", ZoneName(z), st, $"ABI_{ZoneName(z)}_FalseColor_{st}.png");
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!); PngWriter.Save(file, FalseColor(vis.Px, vis.W, vis.H, ir.Px, ir.W, ir.H), ir.W, ir.H, 3); files.Add(file);
                }
                comp.Remove(z);
            }
            void SaveAbi(Zone z, int ch, Scan s)
            {
                var st = Stamp(s.Time); SavePng(Path.Combine(outDir, "ABI", ZoneName(z), st, $"ABI_{ZoneName(z)}_{ch}_{st}.png"), s.Pixels, s.Width, s.Height);
                if (ch is 2 or 13 || (ch is 1 or 3 or 5 && s.Factor == 1))
                {
                    if (comp.TryGetValue(z, out var c) && c.Time != s.Time) { FlushComposite(z); c = default; }
                    if (!comp.TryGetValue(z, out c)) { c = (s.Time, new Dictionary<int, (ushort[], int, int)>()); comp[z] = c; }
                    c.Ch[ch] = ((ushort[])s.Pixels.Clone(), s.Width, s.Height);
                }
            }
            void WriteText(string file, byte[] d, int from) { Directory.CreateDirectory(Path.GetDirectoryName(file)!); using var o = File.Create(file); o.Write(d, from, d.Length - from); files.Add(file); }

            Jpeg2000.Image? Block(byte[] d, out int x0, out int y0, out double time)
            {
                x0 = (int)U32(d, 14); y0 = (int)U32(d, 18) + (int)(((uint)d[11] << 16) | ((uint)d[12] << 8) | d[13]); time = UtcTime(d, 1);
                var codec = d[0]; var width = (int)U32(d, 26); var height = (int)U32(d, 22) - (int)(((uint)d[11] << 16) | ((uint)d[12] << 8) | d[13]);
                if (width <= 0 || height <= 0) return null;
                if (codec == 0)
                {
                    if (d.Length < 34 + width * height * 2) return null;
                    var img = new Jpeg2000.Image { Width = width, Height = height, Components = 1, BitDepth = 16, Data = new[] { new int[width * height] } };
                    for (var i = 0; i < width * height; i++) img.Data[0][i] = d[34 + 2 * i] | (d[35 + 2 * i] << 8);   // little endian, as SatDump reads it
                    return img;
                }
                if (codec == 1)
                {
                    var size = (int)Math.Min(U32(d, 30), (uint)(d.Length - 34)); var j = new byte[size]; Array.Copy(d, 34, j, 0, size);
                    try { return Jpeg2000.Decode(j); } catch { return null; }
                }
                return null;
            }

            void Process(Payload p)
            {
                payloads++; var d = p.Data.ToArray();
                try
                {
                    if (p.Apid == 0x580 && p.Variant == 0 && d.Length > 21) { WriteText(Path.Combine(outDir, "Information", Stamp(UtcTime(d, 1)) + ".xml"), d, 21); return; }
                    if (p.Apid is >= 0x300 and <= 0x303 && p.Variant == 0 && d.Length > 21)
                    {
                        var st = Stamp(UtcTime(d, 1));
                        if (p.Apid == 0x300) { WriteText(Path.Combine(outDir, "GLM", "Meta", st + ".xml"), d, 21); return; }
                        var kind = p.Apid == 0x301 ? "Event" : p.Apid == 0x302 ? "Flash" : "Group";
                        var json = GlmJson(d, 21, p.Apid);
                        var file = Path.Combine(outDir, "GLM", kind, st + ".json"); Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, json, new UTF8Encoding(false)); files.Add(file); return;
                    }
                    if (p.Variant is 2 or 3 && d.Length > 34)
                    {
                        if (AbiImage(p.Apid, out var z, out var ch) && ch <= 16)
                        {
                            var img = Block(d, out var x0, out var y0, out var t); if (img == null) return;
                            var key = (z, ch);
                            if (!abi.TryGetValue(key, out var s)) { var (sw, sh) = ScanSize(z); abi[key] = s = new Scan((int)(sw / Channels[ch - 1].Res), (int)(sh / Channels[ch - 1].Res), 16 - Channels[ch - 1].Bits); }
                            if (s.Time != t) { if (s.Has) SaveAbi(z, ch, s); Array.Clear(s.Pixels); s.Time = t; s.Has = true; }
                            s.Put(img, x0, y0); return;
                        }
                        if (p.Apid >= 0x486 && p.Apid <= 0x48B)
                        {
                            var img = Block(d, out var x0, out var y0, out var t); if (img == null) return;
                            if (!suvi.TryGetValue(p.Apid, out var s)) suvi[p.Apid] = s = new Scan(1280, 1280, 0);
                            if (s.Time != t) { if (s.Has) { var ss = Stamp(s.Time); var cn = SuviChannels[p.Apid - 0x486]; SavePng(Path.Combine(outDir, "SUVI", cn, $"SUVI_{cn}_{ss}.png"), s.Pixels, s.Width, s.Height); } Array.Clear(s.Pixels); s.Time = t; s.Has = true; }
                            s.Put(img, x0, y0); return;
                        }
                    }
                    if (p.Variant == 0 && d.Length > 21)
                    {
                        if (AbiMeta(p.Apid, out var z, out var ch) && ch <= 16) { var st = Stamp(UtcTime(d, 1)); WriteText(Path.Combine(outDir, "ABI", ZoneName(z), st, $"ABI_{ZoneName(z)}_{ch}_{st}.xml"), d, 21); }
                        else if (p.Apid >= 0x480 && p.Apid <= 0x485) { var cn = SuviChannels[p.Apid - 0x480]; var st = Stamp(UtcTime(d, 1)); WriteText(Path.Combine(outDir, "SUVI", cn, $"SUVI_{cn}_{st}.xml"), d, 21); }
                    }
                }
                catch (Exception ex) { log?.Invoke("GRB: " + ex.Message); }
            }

            var rhcp = new Demux(); var lhcp = new Demux(); var ar = new Assembler { Process = Process }; var al = new Assembler { Process = Process };
            foreach (var f in Frames(path))
            {
                var vc = f[5] & 0x3F;
                if (vc == 5) foreach (var pk in rhcp.Work(f)) { packets++; ar.Work(pk); }
                else if (vc == 6) foreach (var pk in lhcp.Work(f)) { packets++; al.Work(pk); }
            }
            foreach (var z in comp.Keys.ToList()) FlushComposite(z);
            return new Result(packets, payloads, ar.BadCrc + al.BadCrc, files);
        }

        private static string GlmJson(byte[] d, int at, int apid)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                var n = (long)BitConverter.ToUInt64(d, at);
                if (apid == 0x302)
                {
                    w.WriteNumber("number_of_flashes", (ulong)n); w.WriteStartArray("flashes");
                    for (var i = at + 8; (i - at - 8) < n * 24 && i + 24 <= d.Length; i += 24)
                    {
                        w.WriteStartObject(); w.WriteNumber("flash_id", BitConverter.ToUInt16(d, i)); w.WriteNumber("flash_time_offset_of_first_event", BitConverter.ToUInt16(d, i + 2)); w.WriteNumber("flash_time_offset_of_last_event", BitConverter.ToUInt16(d, i + 4));
                        w.WriteNumber("flash_frame_time_offset_of_first_event", BitConverter.ToUInt16(d, i + 6)); w.WriteNumber("flash_frame_time_offset_of_last_event", BitConverter.ToUInt16(d, i + 8));
                        w.WriteNumber("flash_lat", (double)BitConverter.ToSingle(d, i + 10)); w.WriteNumber("flash_lon", (double)BitConverter.ToSingle(d, i + 14));
                        w.WriteNumber("flash_area", BitConverter.ToUInt16(d, i + 18)); w.WriteNumber("flash_energy", BitConverter.ToUInt16(d, i + 20)); w.WriteNumber("flash_quality_flag", BitConverter.ToUInt16(d, i + 22)); w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
                else if (apid == 0x303)
                {
                    w.WriteNumber("number_of_groups", (ulong)n); w.WriteStartArray("flashes");
                    for (var i = at + 8; (i - at - 8) < n * 24 && i + 24 <= d.Length; i += 24)
                    {
                        w.WriteStartObject(); w.WriteNumber("group_id", BitConverter.ToUInt32(d, i)); w.WriteNumber("group_time_offset", BitConverter.ToUInt16(d, i + 4)); w.WriteNumber("group_frame_time_offset", BitConverter.ToUInt16(d, i + 6));
                        w.WriteNumber("group_lat", (double)BitConverter.ToSingle(d, i + 8)); w.WriteNumber("group_lon", (double)BitConverter.ToSingle(d, i + 12));
                        w.WriteNumber("group_area", BitConverter.ToUInt16(d, i + 16)); w.WriteNumber("group_energy", BitConverter.ToUInt16(d, i + 18)); w.WriteNumber("group_parent_flash_id", BitConverter.ToUInt16(d, i + 20)); w.WriteNumber("group_quality_flag", BitConverter.ToUInt16(d, i + 22)); w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
                else
                {
                    w.WriteNumber("number_of_events", (ulong)n); w.WriteStartArray("flashes");
                    for (var i = at + 8; (i - at - 8) < n * 16 && i + 16 <= d.Length; i += 16)
                    {
                        w.WriteStartObject(); w.WriteNumber("event_id", BitConverter.ToUInt32(d, i)); w.WriteNumber("event_time_offset", BitConverter.ToUInt16(d, i + 4)); w.WriteNumber("event_lat", BitConverter.ToUInt16(d, i + 6));
                        w.WriteNumber("event_lon", BitConverter.ToUInt16(d, i + 8)); w.WriteNumber("event_energy", BitConverter.ToUInt16(d, i + 10)); w.WriteNumber("event_parent_group_id", BitConverter.ToUInt32(d, i + 12)); w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }
    }
}
