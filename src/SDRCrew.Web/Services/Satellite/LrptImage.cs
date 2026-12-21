using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// From the corrected transfer frames of Meteor-M LRPT to pictures: reassembles the CCSDS source packets (virtual channel 5), decodes the
    /// JPEG-like 8x8 blocks of each image segment (standard luminance Huffman and quantisation tables, quality factor per segment) and lays the
    /// 8 x 112 pixel segments into one picture per channel. Layout facts were worked out from a real pass and public descriptions of the format.
    /// </summary>
    public sealed class LrptImage
    {
        public const int Width = 1568, SegWidth = 112, MaxStrips = 4000;
        private const double StripMs = 1231.5;

        private readonly byte[] _buf = new byte[8192 * 4]; private int _bufLen;
        private int _lastCounter = -1;
        public int Packets, PacketsLost, Segments, BadSegments;
        private long _ms0 = -1;
        private readonly Dictionary<int, SortedDictionary<int, byte[]>> _strips = new();
        private readonly Dictionary<int, Dictionary<int, bool[]>> _present = new();             // apid -> strip -> which of the 14 segments arrived     // apid -> strip index -> 8 rows x 1568
        public IReadOnlyCollection<int> Apids => _strips.Keys;
        /// <summary>Moscow time of day (milliseconds) of the first strip of eight lines; -1 before the first segment.</summary>
        public long FirstStripMs => _ms0;
        public const double StripMilliseconds = StripMs;
        public int StripCount(int apid) => _strips.TryGetValue(apid, out var d) ? d.Count : 0;

        // ------------------------------------------------------------------ frames and packets
        public void PushFrame(byte[] frame)
        {
            if (frame.Length < 12) return;
            var vcid = frame[1] & 0x3F; if (vcid != 5) return;
            var counter = (frame[2] << 16) | (frame[3] << 8) | frame[4];
            if (_lastCounter >= 0 && counter != ((_lastCounter + 1) & 0xFFFFFF)) { _bufLen = 0; _lost = true; }
            _lastCounter = counter;
            var ptr = ((frame[8] & 0x07) << 8) | frame[9];            // first header pointer
            var zone = frame.AsSpan(10);
            if (ptr != 0x7FF && ptr >= zone.Length) { _bufLen = 0; _lost = false; return; }          // damaged header
            if (_lost)
            {
                // a gap: drop the packet that was being built; resume at the first packet that starts in this frame
                _lost = false; PacketsLost++;
                if (ptr == 0x7FF) return;
                Append(zone.Slice(ptr)); Drain(); return;
            }
            if (ptr == 0x7FF) { Append(zone); Drain(); return; }
            if (_bufLen > 0) { Append(zone.Slice(0, Math.Min(ptr, zone.Length))); Drain(); _bufLen = 0; }
            Append(zone.Slice(Math.Min(ptr, zone.Length))); Drain();
        }
        private bool _lost;
        private void Append(ReadOnlySpan<byte> d) { if (_bufLen + d.Length > _buf.Length) { _bufLen = 0; return; } d.CopyTo(_buf.AsSpan(_bufLen)); _bufLen += d.Length; }
        private void Drain()
        {
            var pos = 0;
            while (_bufLen - pos >= 6)
            {
                var len = ((_buf[pos + 4] << 8) | _buf[pos + 5]) + 1;
                if (_bufLen - pos < 6 + len) break;
                OnPacket(_buf.AsSpan(pos, 6 + len)); pos += 6 + len;
            }
            if (pos > 0) { Buffer.BlockCopy(_buf, pos, _buf, 0, _bufLen - pos); _bufLen -= pos; }
        }

        private void OnPacket(ReadOnlySpan<byte> p)
        {
            Packets++;
            var apid = ((p[0] & 0x07) << 8) | p[1];
            if (apid < 64 || apid > 69 || p.Length < 6 + 14 + 2) return;
            var d = p.Slice(6);
            long ms = ((long)d[2] << 24) | ((long)d[3] << 16) | ((long)d[4] << 8) | d[5];
            var mcu = d[8]; var q = d[13];
            if (mcu % 14 != 0 || mcu > 182 || q < 1 || q > 100) { BadSegments++; return; }
            var px = DecodeSegment(d.Slice(14), q);
            if (px == null) { BadSegments++; return; }
            Segments++;
            if (_ms0 < 0) _ms0 = ms;
            var strip = (int)Math.Round((ms - _ms0) / StripMs);
            if (strip < 0)
            {
                // an earlier strip than the first seen: shift the reference back
                var shift = -strip; _ms0 -= (long)Math.Round(shift * StripMs);
                foreach (var dict in _strips.Values) { var items = dict.ToList(); dict.Clear(); foreach (var kv in items) dict[kv.Key + shift] = kv.Value; }
                foreach (var dict in _present.Values) { var items = dict.ToList(); dict.Clear(); foreach (var kv in items) dict[kv.Key + shift] = kv.Value; }
                strip = 0;
            }
            if (strip > MaxStrips) return;
            if (!_strips.TryGetValue(apid, out var sd)) _strips[apid] = sd = new SortedDictionary<int, byte[]>();
            if (!sd.TryGetValue(strip, out var img)) sd[strip] = img = new byte[8 * Width];
            if (!_present.TryGetValue(apid, out var pd)) _present[apid] = pd = new Dictionary<int, bool[]>();
            if (!pd.TryGetValue(strip, out var pr)) pd[strip] = pr = new bool[14];
            pr[mcu / 14] = true;
            var x0 = (mcu / 14) * SegWidth;
            for (var r = 0; r < 8; r++) Buffer.BlockCopy(px, r * SegWidth, img, r * Width + x0, SegWidth);
        }

        // ------------------------------------------------------------------ JPEG-like blocks
        private static readonly byte[] DcBits = { 0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0 };
        private static readonly byte[] AcBits = { 0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7d };
        private static readonly byte[] AcVals = Convert.FromHexString("01020300041105122131410613516107227114328191a1082342b1c11552d1f02433627282090a161718191a25262728292a3435363738393a434445464748494a535455565758595a636465666768696a737475767778797a838485868788898a92939495969798999aa2a3a4a5a6a7a8a9aab2b3b4b5b6b7b8b9bac2c3c4c5c6c7c8c9cad2d3d4d5d6d7d8d9dae1e2e3e4e5e6e7e8e9eaf1f2f3f4f5f6f7f8f9fa");
        private static readonly int[] QStd = {
            16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
            18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92, 49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99 };
        private static readonly int[] Zig = {
            0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
            35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63 };
        private static readonly Dictionary<int, byte> Dc = Build(DcBits, Enumerable.Range(0, 12).Select(i => (byte)i).ToArray());
        private static readonly Dictionary<int, byte> Ac = Build(AcBits, AcVals);
        private static readonly double[,] Cos = MakeCos();

        private static Dictionary<int, byte> Build(byte[] bits, byte[] vals)
        {
            var t = new Dictionary<int, byte>(); var code = 0; var k = 0;
            for (var l = 1; l <= 16; l++) { for (var i = 0; i < bits[l - 1]; i++) t[(l << 16) | code++] = vals[k++]; code <<= 1; }
            return t;
        }
        private static double[,] MakeCos()
        {
            var c = new double[8, 8];
            for (var x = 0; x < 8; x++) for (var u = 0; u < 8; u++) c[x, u] = (u == 0 ? Math.Sqrt(0.125) : 0.5) * Math.Cos((2 * x + 1) * u * Math.PI / 16);
            return c;
        }

        /// <summary>Decodes 14 blocks into 8 rows of 112 pixels, or null when the bits do not fit.</summary>
        public static byte[]? DecodeSegment(ReadOnlySpan<byte> span, int quality)
        {
            var data = span.ToArray();
            var sf = quality < 50 ? 5000.0 / quality : 200.0 - 2 * quality;
            var qt = new int[64]; for (var i = 0; i < 64; i++) qt[i] = (int)Math.Clamp(Math.Floor((QStd[i] * sf + 50) / 100), 1, 255);
            var bitPos = 0; var totalBits = data.Length * 8;
            int Bit() { var b = (data[bitPos >> 3] >> (7 - (bitPos & 7))) & 1; bitPos++; return b; }
            int Sym(Dictionary<int, byte> t)
            {
                var code = 0;
                for (var l = 1; l <= 16; l++)
                {
                    if (bitPos >= totalBits) return -1;
                    code = (code << 1) | Bit();
                    if (t.TryGetValue((l << 16) | code, out var v)) return v;
                }
                return -1;
            }
            int Read(int n)
            {
                if (n == 0) return 0; if (bitPos + n > totalBits) return int.MinValue;
                var v = 0; for (var i = 0; i < n; i++) v = (v << 1) | Bit();
                return v >= (1 << (n - 1)) ? v : v - (1 << n) + 1;
            }
            var px = new byte[8 * SegWidth]; var pred = 0; var coef = new double[64]; var tmp = new double[64];
            for (var b = 0; b < 14; b++)
            {
                Array.Clear(coef);
                var s = Sym(Dc); if (s < 0 || s > 11) return null;
                var diff = Read(s); if (diff == int.MinValue) return null;
                pred += diff; coef[0] = pred * qt[0];
                var k = 1;
                while (k < 64)
                {
                    var rs = Sym(Ac); if (rs < 0) return null;
                    if (rs == 0) break;
                    if (rs == 0xF0) { k += 16; continue; }
                    k += rs >> 4; var size = rs & 15; var v = Read(size); if (v == int.MinValue || k > 63) return null;
                    coef[Zig[k]] = v * qt[Zig[k]]; k++;
                }
                // inverse DCT
                for (var y = 0; y < 8; y++) for (var u = 0; u < 8; u++) { double a = 0; for (var v2 = 0; v2 < 8; v2++) a += coef[v2 * 8 + u] * Cos[y, v2]; tmp[y * 8 + u] = a; }
                for (var y = 0; y < 8; y++)
                    for (var x = 0; x < 8; x++)
                    {
                        double a = 0; for (var u = 0; u < 8; u++) a += tmp[y * 8 + u] * Cos[x, u];
                        px[y * SegWidth + b * 8 + x] = (byte)Math.Clamp((int)Math.Round(a + 128), 0, 255);
                    }
            }
            return px;
        }

        // ------------------------------------------------------------------ output
        /// <summary>The picture of one channel. Gaps up to <paramref name="maxGap"/> rows (lost frames) are filled by interpolating between the nearest good rows of the same column.</summary>
        public (byte[] pixels, int height)? Channel(int apid, int maxGap = 48)
        {
            if (!_strips.TryGetValue(apid, out var sd) || sd.Count == 0) return null;
            var maxStrip = sd.Keys.Max(); var h = (maxStrip + 1) * 8; var o = new byte[Width * h];
            var have = new bool[Width * h];
            _present.TryGetValue(apid, out var pd);
            foreach (var kv in sd)
            {
                Buffer.BlockCopy(kv.Value, 0, o, kv.Key * 8 * Width, 8 * Width);
                var pr = pd != null && pd.TryGetValue(kv.Key, out var b) ? b : null;
                for (var seg = 0; seg < 14; seg++)
                    if (pr == null || pr[seg])
                        for (var r = 0; r < 8; r++) Array.Fill(have, true, (kv.Key * 8 + r) * Width + seg * SegWidth, SegWidth);
            }
            if (maxGap > 0)
                for (var x = 0; x < Width; x++)
                {
                    var y = 0;
                    while (y < h)
                    {
                        if (have[y * Width + x]) { y++; continue; }
                        var y0 = y; while (y < h && !have[y * Width + x]) y++;
                        // gap is y0..y-1; needs a good row on both sides and a short gap
                        if (y0 > 0 && y < h && y - y0 <= maxGap)
                        {
                            float a = o[(y0 - 1) * Width + x], bb = o[y * Width + x]; var span = y - y0 + 1;
                            for (var r = y0; r < y; r++) o[r * Width + x] = (byte)Math.Round(a + (bb - a) * (r - y0 + 1) / span);
                        }
                    }
                }
            return (o, h);
        }

        public List<string> Save(string folder, string prefix)
        {
            Directory.CreateDirectory(folder); var files = new List<string>();
            foreach (var apid in _strips.Keys.OrderBy(a => a))
            {
                var c = Channel(apid); if (c == null) continue;
                var path = Path.Combine(folder, $"{prefix}_apid{apid}.png"); PngWriter.Save(path, c.Value.pixels, Width, c.Value.height, 1); files.Add(path);
                // the LRPT pixels are the top eight of the instrument's ten bits
                if (apid is >= 64 and <= 66)
                    GeoRef.MsuMrLight(apid - 63, Width, c.Value.height, 0, 1020, System.Text.RegularExpressions.Regex.IsMatch(prefix, "M2[-_ ]?3"))
                        .Save(folder, $"{prefix}_apid{apid}");
            }
            // colour composites from the visible / near-infrared channels (APID 64..69 = ch1..ch6): the same picture size for every channel is the shortest one
            try
            {
                var chans = new Dictionary<string, byte[]>(); var rows = int.MaxValue; var tmp = new Dictionary<string, (byte[] pixels, int height)>();
                foreach (var apid in _strips.Keys.Where(a => a >= 64 && a <= 69)) { var c = Channel(apid); if (c == null) continue; tmp["ch" + (apid - 63)] = c.Value; rows = Math.Min(rows, c.Value.height); }
                if (rows != int.MaxValue && rows > 8)
                {
                    foreach (var kv in tmp) { var px = new byte[Width * rows]; Buffer.BlockCopy(kv.Value.pixels, 0, px, 0, px.Length); chans[kv.Key] = px; }
                    foreach (var preset in ColorComposites.MsuMr.Concat(SatDumpComposites.MsuMr))
                    {
                        var rgb = ColorComposites.Build(preset, chans, Width, rows); if (rgb == null) continue;
                        var path = Path.Combine(folder, $"{prefix}_rgb_{preset.Id}.png"); PngWriter.Save(path, rgb, Width, rows, 3); files.Add(path);
                    }
                }
            }
            catch { /* the single-channel pictures are the main result */ }
            return files;
        }
    }
}
