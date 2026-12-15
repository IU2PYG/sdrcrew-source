using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// JPEG 2000 (ITU-T T.800 / ISO 15444-1) decoder written from the standard, for the compressed imagery of GOES-R HRIT and similar broadcasts. Handles raw
    /// codestreams and the JP2 file wrapper, tiles and tile-parts, all five progression orders, several quality layers, precincts, SOP/EPH markers, the reversible
    /// 5/3 and irreversible 9/7 wavelets with scalar quantisation, the component transforms, and the usual code-block styles (reset, vertically causal, segmentation symbols,
    /// termination on each pass, selective bypass). Not handled: packed packet headers (PPM/PPT), region of interest, sub-sampled components.
    /// </summary>
    public sealed class Jpeg2000
    {
        public sealed class Image
        {
            public int Width, Height, Components, BitDepth; public bool Signed;
            public int[][] Data = Array.Empty<int[]>();
        }

        // ---------------------------------------------------------------- parameters
        private sealed class CompInfo { public int Depth; public bool Signed; public int Xr = 1, Yr = 1; }
        private sealed class Coding
        {
            public int Levels, Cbw, Cbh, Style, Transform; public int[] Ppx = Array.Empty<int>(), Ppy = Array.Empty<int>();
            public bool Precincts;
            public Coding Clone() => (Coding)MemberwiseClone();
        }
        private sealed class Quant { public int Style, Guard; public int[] Exp = Array.Empty<int>(), Man = Array.Empty<int>(); }
        private int _x1, _y1, _x0, _y0, _tw, _th, _tx0, _ty0, _comps; private CompInfo[] _ci = Array.Empty<CompInfo>();
        private int _progression, _layers, _mct; private bool _sop, _eph;
        private Coding _cod = new(); private Coding?[] _coc = Array.Empty<Coding?>(); private Quant _qcd = new(); private Quant?[] _qcc = Array.Empty<Quant?>();

        private sealed class TileData { public int Index; public List<byte[]> Parts = new(); public Coding Cod = new(); public Coding?[] Coc = Array.Empty<Coding?>(); public Quant Qcd = new(); public Quant?[] Qcc = Array.Empty<Quant?>(); public int Progression, Layers, Mct; public bool Sop, Eph; }

        public static Image Decode(byte[] data)
        {
            var d = new Jpeg2000(); return d.Run(data);
        }

        private Image Run(byte[] b)
        {
            var pos = 0;
            // JP2 wrapper: find the contiguous codestream box 'jp2c'
            if (b.Length > 12 && b[4] == 'j' && b[5] == 'P')
            {
                var p = 0;
                while (p + 8 <= b.Length)
                {
                    long len = (b[p] << 24) | (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3]; var type = System.Text.Encoding.ASCII.GetString(b, p + 4, 4); var hdr = 8;
                    if (len == 1) { len = 0; for (var k = 0; k < 8; k++) len = (len << 8) | b[p + 8 + k]; hdr = 16; } else if (len == 0) len = b.Length - p;
                    if (type == "jp2c") { pos = p + hdr; break; }
                    p += (int)len; if (len < 8) break;
                }
            }
            if (b[pos] != 0xFF || b[pos + 1] != 0x4F) throw new InvalidDataException("not a JPEG 2000 codestream");
            pos += 2;
            var tiles = new Dictionary<int, TileData>(); TileData? cur = null; var inTile = false;
            Func<int, int> u16 = o => (b[o] << 8) | b[o + 1];
            while (pos + 2 <= b.Length)
            {
                var m = u16(pos); pos += 2;
                if (m == 0xFFD9) break;
                if (m == 0xFF93)                                  // SOD: the tile-part data follow until the tile-part ends
                {
                    var end = _curPartEnd > 0 && _curPartEnd <= b.Length ? _curPartEnd : b.Length;
                    // Psot = 0 means "to the end of the codestream" (before EOC)
                    if (end == b.Length && b.Length >= 2 && b[b.Length - 2] == 0xFF && b[b.Length - 1] == 0xD9) end -= 2;
                    var part = new byte[end - pos]; Array.Copy(b, pos, part, 0, part.Length); cur!.Parts.Add(part); pos = end; inTile = false; continue;
                }
                var len = u16(pos); var seg = pos + 2; var segEnd = pos + len;
                switch (m)
                {
                    case 0xFF51:                                  // SIZ
                        _x1 = (int)U32(b, seg + 2); _y1 = (int)U32(b, seg + 6); _x0 = (int)U32(b, seg + 10); _y0 = (int)U32(b, seg + 14);
                        _tw = (int)U32(b, seg + 18); _th = (int)U32(b, seg + 22); _tx0 = (int)U32(b, seg + 26); _ty0 = (int)U32(b, seg + 30);
                        _comps = u16(seg + 34); _ci = new CompInfo[_comps];
                        for (var c = 0; c < _comps; c++) { var s = b[seg + 36 + 3 * c]; _ci[c] = new CompInfo { Signed = (s & 0x80) != 0, Depth = (s & 0x7F) + 1, Xr = b[seg + 37 + 3 * c], Yr = b[seg + 38 + 3 * c] }; }
                        _coc = new Coding?[_comps]; _qcc = new Quant?[_comps]; break;
                    case 0xFF52:                                  // COD
                        {
                            var c = ParseCod(b, seg, out var scod, out var prog, out var layers, out var mct);
                            if (inTile) { cur!.Cod = c; cur.Progression = prog; cur.Layers = layers; cur.Mct = mct; cur.Sop = (scod & 2) != 0; cur.Eph = (scod & 4) != 0; }
                            else { _cod = c; _progression = prog; _layers = layers; _mct = mct; _sop = (scod & 2) != 0; _eph = (scod & 4) != 0; }
                            break;
                        }
                    case 0xFF53:                                  // COC
                        {
                            var comp = _comps < 257 ? b[seg] : u16(seg); var o = seg + (_comps < 257 ? 1 : 2); var scoc = b[o++];
                            var c = new Coding { Levels = b[o], Cbw = (b[o + 1] & 0xF) + 2, Cbh = (b[o + 2] & 0xF) + 2, Style = b[o + 3], Transform = b[o + 4], Precincts = (scoc & 1) != 0 };
                            o += 5; ReadPrecincts(b, o, c);
                            if (inTile) cur!.Coc[comp] = c; else _coc[comp] = c; break;
                        }
                    case 0xFF5C:                                  // QCD
                        { var q = ParseQuant(b, seg, segEnd); if (inTile) cur!.Qcd = q; else _qcd = q; break; }
                    case 0xFF5D:                                  // QCC
                        { var comp = _comps < 257 ? b[seg] : u16(seg); var q = ParseQuant(b, seg + (_comps < 257 ? 1 : 2), segEnd); if (inTile) cur!.Qcc[comp] = q; else _qcc[comp] = q; break; }
                    case 0xFF90:                                  // SOT
                        {
                            var idx = u16(seg); var psot = (int)U32(b, seg + 2);
                            _curPartEnd = psot == 0 ? 0 : pos - 2 + psot;
                            if (!tiles.TryGetValue(idx, out cur)) { cur = new TileData { Index = idx, Cod = _cod, Coc = (Coding?[])_coc.Clone(), Qcd = _qcd, Qcc = (Quant?[])_qcc.Clone(), Progression = _progression, Layers = _layers, Mct = _mct, Sop = _sop, Eph = _eph }; tiles[idx] = cur; }
                            inTile = true; break;
                        }
                }
                pos = segEnd;
            }
            var img = new Image { Width = _x1 - _x0, Height = _y1 - _y0, Components = _comps, BitDepth = _ci[0].Depth, Signed = _ci[0].Signed };
            img.Data = new int[_comps][]; for (var c = 0; c < _comps; c++) img.Data[c] = new int[img.Width * img.Height];
            foreach (var t in tiles.Values.OrderBy(t => t.Index)) DecodeTile(t, img);
            return img;
        }
        private int _curPartEnd;
        private static long U32(byte[] b, int o) => ((long)b[o] << 24) | ((long)b[o + 1] << 16) | ((long)b[o + 2] << 8) | b[o + 3];

        private static Coding ParseCod(byte[] b, int seg, out int scod, out int prog, out int layers, out int mct)
        {
            scod = b[seg]; prog = b[seg + 1]; layers = (b[seg + 2] << 8) | b[seg + 3]; mct = b[seg + 4];
            var c = new Coding { Levels = b[seg + 5], Cbw = (b[seg + 6] & 0xF) + 2, Cbh = (b[seg + 7] & 0xF) + 2, Style = b[seg + 8], Transform = b[seg + 9], Precincts = (scod & 1) != 0 };
            ReadPrecincts(b, seg + 10, c); return c;
        }
        private static void ReadPrecincts(byte[] b, int o, Coding c)
        {
            c.Ppx = new int[c.Levels + 1]; c.Ppy = new int[c.Levels + 1];
            for (var r = 0; r <= c.Levels; r++) { if (c.Precincts) { c.Ppx[r] = b[o + r] & 0xF; c.Ppy[r] = b[o + r] >> 4; } else { c.Ppx[r] = 15; c.Ppy[r] = 15; } }
        }
        private static Quant ParseQuant(byte[] b, int seg, int end)
        {
            var q = new Quant { Style = b[seg] & 0x1F, Guard = b[seg] >> 5 }; var o = seg + 1;
            var exp = new List<int>(); var man = new List<int>();
            if (q.Style == 0) { while (o < end) { exp.Add(b[o] >> 3); man.Add(0); o++; } }
            else { while (o + 1 < end) { var v = (b[o] << 8) | b[o + 1]; exp.Add(v >> 11); man.Add(v & 0x7FF); o += 2; } }
            q.Exp = exp.ToArray(); q.Man = man.ToArray(); return q;
        }

        // ---------------------------------------------------------------- structures of a tile
        private sealed class CodeBlock
        {
            public int X0, Y0, X1, Y1; public bool Included; public int ZeroBp, Lblock = 3, Passes; public List<Seg> Segs = new();
            public sealed class Seg { public int Id, Passes; public List<byte> Data = new(); }
        }
        private sealed class TagTree
        {
            private readonly int[] _w, _h, _off; private readonly int[] _val, _low; private readonly bool[] _known; private readonly int _levels;
            public TagTree(int w, int h)
            {
                var ws = new List<int>(); var hs = new List<int>(); int cw = Math.Max(1, w), ch = Math.Max(1, h);
                while (true) { ws.Add(cw); hs.Add(ch); if (cw == 1 && ch == 1) break; cw = (cw + 1) / 2; ch = (ch + 1) / 2; }
                _levels = ws.Count; _w = ws.ToArray(); _h = hs.ToArray(); _off = new int[_levels]; var tot = 0;
                for (var i = 0; i < _levels; i++) { _off[i] = tot; tot += _w[i] * _h[i]; }
                _val = new int[tot]; _low = new int[tot]; _known = new bool[tot];
            }
            /// <summary>Decodes the tag-tree value of leaf (x, y) up to <paramref name="threshold"/> and returns true when value &lt; threshold.</summary>
            public bool Decode(BitReader br, int x, int y, int threshold, out int value)
            {
                var low = 0;
                for (var lv = _levels - 1; lv >= 0; lv--)
                {
                    var idx = _off[lv] + (y >> lv) * _w[lv] + (x >> lv);
                    if (_low[idx] < low) _low[idx] = low; else low = _low[idx];
                    while (!_known[idx] && low < threshold)
                    {
                        if (br.Bit() == 1) { _known[idx] = true; _val[idx] = low; } else low++;
                    }
                    _low[idx] = low;
                    if (!_known[idx]) { value = low; return false; }
                    low = _val[idx];
                }
                value = low; return low < threshold;
            }
        }
        private sealed class BitReader
        {
            private readonly byte[] _d; public int Pos; private int _buf, _cnt; private bool _ff;
            public BitReader(byte[] d, int pos) { _d = d; Pos = pos; }
            public int Bit()
            {
                if (_cnt == 0)
                {
                    var b = Pos < _d.Length ? _d[Pos++] : 0xFF; var prevFf = _ff;
                    _buf = b; _cnt = prevFf ? 7 : 8; _ff = b == 0xFF;
                }
                _cnt--; return (_buf >> _cnt) & 1;
            }
            public int Bits(int n) { var v = 0; for (var i = 0; i < n; i++) v = (v << 1) | Bit(); return v; }
            /// <summary>End of a packet header: skip to the next byte, and past a stuffed byte after 0xFF.</summary>
            public void Align() { _cnt = 0; if (_ff) { Pos++; } _ff = false; }
        }
        private sealed class Band
        {
            public int Orient, X0, Y0, X1, Y1, Exp, Man; public float Step = 1; public int Mb; public int[] Ci = Array.Empty<int>(); public float[] Coef = Array.Empty<float>();
        }
        private sealed class PrecinctBand
        {
            public Band B = null!; public int Cbx0, Cby0, Nw, Nh; public CodeBlock[] Blocks = Array.Empty<CodeBlock>(); public TagTree Incl = null!, Zbp = null!;
        }
        private sealed class Precinct { public PrecinctBand[] Bands = Array.Empty<PrecinctBand>(); }
        private sealed class Res
        {
            public int X0, Y0, X1, Y1, Pw, Ph, Ppx, Ppy; public Band[] Bands = Array.Empty<Band>(); public Precinct[] Precs = Array.Empty<Precinct>();
        }
        private sealed class TileComp
        {
            public int X0, Y0, X1, Y1; public Coding Cod = null!; public Quant Q = null!; public Res[] Res = Array.Empty<Res>();
        }

        private static int CeilDiv(int a, int b) => (a + b - 1) / b;
        private static int CeilShift(int a, int s) => (int)(((long)a + (1L << s) - 1) >> s);

        private void DecodeTile(TileData t, Image img)
        {
            var ntx = CeilDiv(_x1 - _tx0, _tw); var ti = t.Index; var tp = ti % ntx; var tq = ti / ntx;
            var tx0 = Math.Max(_tx0 + tp * _tw, _x0); var ty0 = Math.Max(_ty0 + tq * _th, _y0);
            var tx1 = Math.Min(_tx0 + (tp + 1) * _tw, _x1); var ty1 = Math.Min(_ty0 + (tq + 1) * _th, _y1);
            var comps = new TileComp[_comps];
            for (var c = 0; c < _comps; c++)
            {
                var cod = t.Coc[c] ?? t.Cod; var q = t.Qcc[c] ?? t.Qcd;
                var tc = new TileComp { Cod = cod, Q = q, X0 = CeilDiv(tx0, _ci[c].Xr), Y0 = CeilDiv(ty0, _ci[c].Yr), X1 = CeilDiv(tx1, _ci[c].Xr), Y1 = CeilDiv(ty1, _ci[c].Yr) };
                BuildComponent(tc, _ci[c]); comps[c] = tc;
            }
            // concatenate the tile-parts and read the packets in the progression order
            var body = t.Parts.SelectMany(p => p).ToArray();
            ReadPackets(t, comps, body);
            // decode every code-block, dequantise, inverse wavelet
            var planes = new float[_comps][]; var widths = new int[_comps]; var heights = new int[_comps];
            for (var c = 0; c < _comps; c++)
            {
                var tc = comps[c];
                foreach (var r in tc.Res) foreach (var p in r.Precs) foreach (var pb in p.Bands) foreach (var cb in pb.Blocks) if (cb.Included) DecodeBlock(cb, pb.B, tc.Cod);
                planes[c] = InverseDwt(tc, out widths[c], out heights[c]);
            }
            // component transform
            if (t.Mct != 0 && _comps >= 3 && widths[0] == widths[1] && widths[0] == widths[2] && heights[0] == heights[1])
            {
                var n = planes[0].Length; var rev = comps[0].Cod.Transform == 1;
                for (var i = 0; i < n; i++)
                {
                    float y0 = planes[0][i], y1 = planes[1][i], y2 = planes[2][i];
                    if (rev) { var g = y0 - MathF.Floor((y2 + y1) / 4); var r = y2 + g; var bl = y1 + g; planes[0][i] = r; planes[1][i] = g; planes[2][i] = bl; }
                    else { planes[0][i] = y0 + 1.402f * y2; planes[1][i] = y0 - 0.34413f * y1 - 0.71414f * y2; planes[2][i] = y0 + 1.772f * y1; }
                }
            }
            for (var c = 0; c < _comps; c++)
            {
                var tc = comps[c]; var shift = _ci[c].Signed ? 0 : 1 << (_ci[c].Depth - 1); var max = _ci[c].Signed ? (1 << (_ci[c].Depth - 1)) - 1 : (1 << _ci[c].Depth) - 1; var min = _ci[c].Signed ? -(1 << (_ci[c].Depth - 1)) : 0;
                var w = widths[c]; var h = heights[c];
                for (var y = 0; y < h; y++) for (var x = 0; x < w; x++)
                {
                    var ox = tc.X0 * _ci[c].Xr + x - _x0; var oy = tc.Y0 * _ci[c].Yr + y - _y0; if (ox < 0 || oy < 0 || ox >= img.Width || oy >= img.Height) continue;
                    var v = (int)MathF.Round(planes[c][y * w + x]) + shift; img.Data[c][oy * img.Width + ox] = Math.Clamp(v, min, max);
                }
            }
        }

        private void BuildComponent(TileComp tc, CompInfo ci)
        {
            var nl = tc.Cod.Levels; tc.Res = new Res[nl + 1];
            for (var r = 0; r <= nl; r++)
            {
                var res = new Res { X0 = CeilShift(tc.X0, nl - r), Y0 = CeilShift(tc.Y0, nl - r), X1 = CeilShift(tc.X1, nl - r), Y1 = CeilShift(tc.Y1, nl - r) };
                res.Ppx = tc.Cod.Ppx[r]; res.Ppy = tc.Cod.Ppy[r];
                res.Pw = res.X1 > res.X0 ? CeilShift(res.X1, res.Ppx) - (res.X0 >> res.Ppx) : 0; res.Ph = res.Y1 > res.Y0 ? CeilShift(res.Y1, res.Ppy) - (res.Y0 >> res.Ppy) : 0;
                var orients = r == 0 ? new[] { 0 } : new[] { 1, 2, 3 };
                res.Bands = new Band[orients.Length];
                for (var bi = 0; bi < orients.Length; bi++)
                {
                    var o = orients[bi]; var n = r == 0 ? nl : nl - r + 1; var xob = (o & 1) != 0 ? 1 : 0; var yob = (o & 2) != 0 ? 1 : 0;
                    var band = new Band { Orient = o };
                    if (r == 0) { band.X0 = res.X0; band.Y0 = res.Y0; band.X1 = res.X1; band.Y1 = res.Y1; }
                    else
                    {
                        long half = 1L << (n - 1);
                        band.X0 = (int)((tc.X0 - half * xob + (1L << n) - 1) >> n); band.X1 = (int)((tc.X1 - half * xob + (1L << n) - 1) >> n);
                        band.Y0 = (int)((tc.Y0 - half * yob + (1L << n) - 1) >> n); band.Y1 = (int)((tc.Y1 - half * yob + (1L << n) - 1) >> n);
                    }
                    // quantisation parameters of this band
                    var bandIndex = r == 0 ? 0 : 3 * (r - 1) + bi + 1; var q = tc.Q;
                    int exp, man;
                    if (q.Style == 1) { exp = q.Exp[0] - (r == 0 ? 0 : r - 1); man = q.Man[0]; if (r > 0) exp = q.Exp[0] - (r - 1); }
                    else { var ii = Math.Min(bandIndex, q.Exp.Length - 1); exp = q.Exp[ii]; man = q.Man[ii]; }
                    band.Exp = exp; band.Man = man; band.Mb = q.Guard + exp - 1;
                    if (tc.Cod.Transform == 0 || q.Style != 0)
                    {
                        var gain = o == 0 ? 0 : o == 3 ? 2 : 1; var rb = ci.Depth + gain;
                        band.Step = (float)(Math.Pow(2, rb - exp) * (1 + man / 2048.0));
                    }
                    band.Coef = new float[Math.Max(0, band.X1 - band.X0) * Math.Max(0, band.Y1 - band.Y0)];
                    res.Bands[bi] = band;
                }
                res.Precs = new Precinct[res.Pw * res.Ph];
                for (var p = 0; p < res.Precs.Length; p++)
                {
                    var prec = new Precinct { Bands = new PrecinctBand[res.Bands.Length] };
                    var px = p % res.Pw; var py = p / res.Pw;
                    // precinct window in the coordinates of this resolution level, then of each band
                    var rx0 = ((res.X0 >> res.Ppx) + px) << res.Ppx; var ry0 = ((res.Y0 >> res.Ppy) + py) << res.Ppy; var rx1 = rx0 + (1 << res.Ppx); var ry1 = ry0 + (1 << res.Ppy);
                    for (var bi = 0; bi < res.Bands.Length; bi++)
                    {
                        var band = res.Bands[bi]; int bx0, by0, bx1, by1, xcb, ycb;
                        if (r == 0) { bx0 = rx0; by0 = ry0; bx1 = rx1; by1 = ry1; xcb = Math.Min(tc.Cod.Cbw, res.Ppx); ycb = Math.Min(tc.Cod.Cbh, res.Ppy); }
                        else { bx0 = rx0 >> 1; by0 = ry0 >> 1; bx1 = rx1 >> 1; by1 = ry1 >> 1; xcb = Math.Min(tc.Cod.Cbw, res.Ppx - 1); ycb = Math.Min(tc.Cod.Cbh, res.Ppy - 1); }
                        var x0 = Math.Max(bx0, band.X0); var y0 = Math.Max(by0, band.Y0); var x1 = Math.Min(bx1, band.X1); var y1 = Math.Min(by1, band.Y1);
                        var pb = new PrecinctBand { B = band };
                        if (x1 > x0 && y1 > y0)
                        {
                            pb.Cbx0 = x0 >> xcb; pb.Cby0 = y0 >> ycb; pb.Nw = CeilShift(x1, xcb) - pb.Cbx0; pb.Nh = CeilShift(y1, ycb) - pb.Cby0;
                            pb.Blocks = new CodeBlock[pb.Nw * pb.Nh];
                            for (var j = 0; j < pb.Nh; j++) for (var i = 0; i < pb.Nw; i++)
                            {
                                var cx0 = (pb.Cbx0 + i) << xcb; var cy0 = (pb.Cby0 + j) << ycb;
                                pb.Blocks[j * pb.Nw + i] = new CodeBlock { X0 = Math.Max(cx0, x0), Y0 = Math.Max(cy0, y0), X1 = Math.Min(cx0 + (1 << xcb), x1), Y1 = Math.Min(cy0 + (1 << ycb), y1) };
                            }
                            pb.Incl = new TagTree(pb.Nw, pb.Nh); pb.Zbp = new TagTree(pb.Nw, pb.Nh);
                        }
                        prec.Bands[bi] = pb;
                    }
                    res.Precs[p] = prec;
                }
                tc.Res[r] = res;
            }
        }

        // ---------------------------------------------------------------- tier 2: packets
        private void ReadPackets(TileData t, TileComp[] comps, byte[] data)
        {
            var order = PacketOrder(t, comps); var pos = 0;
            foreach (var (l, r, c, p) in order)
            {
                if (pos >= data.Length) break;
                var tc = comps[c]; if (r >= tc.Res.Length) continue; var res = tc.Res[r]; if (p >= res.Precs.Length) continue;
                var prec = res.Precs[p];
                if (t.Sop && pos + 6 <= data.Length && data[pos] == 0xFF && data[pos + 1] == 0x91) pos += 6;
                var br = new BitReader(data, pos); var included = new List<(PrecinctBand pb, CodeBlock cb, int seg, int passes, int len)>();
                if (br.Bit() == 1)
                {
                    foreach (var pb in prec.Bands)
                    {
                        if (pb.Blocks.Length == 0) continue;
                        for (var j = 0; j < pb.Nh; j++) for (var i = 0; i < pb.Nw; i++)
                        {
                            var cb = pb.Blocks[j * pb.Nw + i]; bool inc;
                            if (!cb.Included) { inc = pb.Incl.Decode(br, i, j, l + 1, out _); }
                            else inc = br.Bit() == 1;
                            if (!inc) continue;
                            if (!cb.Included)
                            {
                                cb.Included = true; var zb = 0; while (!pb.Zbp.Decode(br, i, j, zb + 1, out _)) zb++; cb.ZeroBp = zb;
                            }
                            // number of coding passes
                            int np;
                            if (br.Bit() == 0) np = 1; else if (br.Bit() == 0) np = 2;
                            else { var v = br.Bits(2); if (v < 3) np = 3 + v; else { v = br.Bits(5); if (v < 31) np = 6 + v; else np = 37 + br.Bits(7); } }
                            while (br.Bit() == 1) cb.Lblock++;
                            // codeword segments: one, or one per pass (termall) / per bypass boundary
                            var segs = SegmentPasses(cb.Passes, np, tc.Cod.Style);
                            foreach (var (segId, sp) in segs)
                            {
                                var bits = cb.Lblock + (int)Math.Floor(Math.Log2(sp)); var len = br.Bits(bits);
                                included.Add((pb, cb, segId, sp, len));
                            }
                            cb.Passes += np;
                        }
                    }
                }
                br.Align(); pos = br.Pos;
                if (t.Eph && pos + 2 <= data.Length && data[pos] == 0xFF && data[pos + 1] == 0x92) pos += 2;
                // body: the segment bytes, in the same order
                foreach (var (pb, cb, segId, sp, len0) in included)
                {
                    var len = len0; if (pos + len > data.Length) len = Math.Max(0, data.Length - pos);
                    var seg = cb.Segs.Count > 0 && cb.Segs[^1].Id == segId ? cb.Segs[^1] : null;
                    if (seg == null) { seg = new CodeBlock.Seg { Id = segId }; cb.Segs.Add(seg); }
                    seg.Passes += sp; for (var q = 0; q < len; q++) seg.Data.Add(data[pos + q]); pos += len;
                }
            }
        }

        /// <summary>Codeword segment id of coding pass <paramref name="k"/>: one segment for everything, one per pass (termination on each pass), or the bypass layout.</summary>
        private static int SegId(int k, int style)
        {
            if ((style & 0x04) != 0) return k;
            if ((style & 0x01) != 0) { if (k < 10) return 0; var j = k - 10; return 1 + 2 * (j / 3) + (j % 3 == 2 ? 1 : 0); }
            return 0;
        }

        /// <summary>The passes of one packet contribution split at segment boundaries: (segment id, passes in that part).</summary>
        private static List<(int id, int passes)> SegmentPasses(int already, int np, int style)
        {
            var o = new List<(int, int)>();
            for (var k = already; k < already + np; k++)
            {
                var id = SegId(k, style);
                if (o.Count > 0 && o[^1].Item1 == id) o[^1] = (id, o[^1].Item2 + 1); else o.Add((id, 1));
            }
            return o;
        }

        private List<(int l, int r, int c, int p)> PacketOrder(TileData t, TileComp[] comps)
        {
            var list = new List<(int l, int r, int c, int p, long k1, long k2, long k3)>(); var maxRes = comps.Max(c => c.Res.Length);
            var tx0 = comps.Min(c => c.X0 * _ci[Array.IndexOf(comps, c)].Xr); var ty0 = comps.Min(c => c.Y0 * _ci[Array.IndexOf(comps, c)].Yr);
            for (var c = 0; c < comps.Length; c++)
                for (var r = 0; r < comps[c].Res.Length; r++)
                {
                    var res = comps[c].Res[r]; var nl = comps[c].Cod.Levels;
                    for (var p = 0; p < res.Precs.Length; p++)
                    {
                        var px = p % res.Pw; var py = p / res.Pw;
                        var gx = ((res.X0 >> res.Ppx) + px); var gy = ((res.Y0 >> res.Ppy) + py);
                        long x = px == 0 ? tx0 : ((long)gx << (res.Ppx + nl - r)) * _ci[c].Xr; long y = py == 0 ? ty0 : ((long)gy << (res.Ppy + nl - r)) * _ci[c].Yr;
                        for (var l = 0; l < t.Layers; l++) list.Add((l, r, c, p, x, y, 0));
                    }
                }
            IEnumerable<(int l, int r, int c, int p, long k1, long k2, long k3)> sorted = t.Progression switch
            {
                0 => list.OrderBy(a => a.l).ThenBy(a => a.r).ThenBy(a => a.c).ThenBy(a => a.p),
                1 => list.OrderBy(a => a.r).ThenBy(a => a.l).ThenBy(a => a.c).ThenBy(a => a.p),
                2 => list.OrderBy(a => a.r).ThenBy(a => a.k2).ThenBy(a => a.k1).ThenBy(a => a.c).ThenBy(a => a.l),
                3 => list.OrderBy(a => a.k2).ThenBy(a => a.k1).ThenBy(a => a.c).ThenBy(a => a.r).ThenBy(a => a.l),
                _ => list.OrderBy(a => a.c).ThenBy(a => a.k2).ThenBy(a => a.k1).ThenBy(a => a.r).ThenBy(a => a.l),
            };
            return sorted.Select(a => (a.l, a.r, a.c, a.p)).ToList();
        }

        // ---------------------------------------------------------------- tier 1: EBCOT
        private static readonly int[] Qe = { 0x5601, 0x3401, 0x1801, 0x0AC1, 0x0521, 0x0221, 0x5601, 0x5401, 0x4801, 0x3801, 0x3001, 0x2401, 0x1C01, 0x1601, 0x5601, 0x5401, 0x5101, 0x4801, 0x3801, 0x3401, 0x3001, 0x2801, 0x2401, 0x2201, 0x1C01, 0x1801, 0x1601, 0x1401, 0x1201, 0x1101, 0x0AC1, 0x09C1, 0x08A1, 0x0521, 0x0441, 0x02A1, 0x0221, 0x0141, 0x0111, 0x0085, 0x0049, 0x0025, 0x0015, 0x0009, 0x0005, 0x0001, 0x5601 };
        private static readonly int[] Nmps = { 1, 2, 3, 4, 5, 38, 7, 8, 9, 10, 11, 12, 13, 29, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 45, 46 };
        private static readonly int[] Nlps = { 1, 6, 9, 12, 29, 33, 6, 14, 14, 14, 17, 18, 20, 21, 14, 14, 15, 16, 17, 18, 19, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 46 };
        private static readonly int[] Sw = { 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

        private sealed class Mq
        {
            private byte[] _d = Array.Empty<byte>(); private int _bp, _end; private uint _c, _a; private int _ct;
            public readonly int[] State = new int[19], Mps = new int[19];
            public void ResetContexts() { Array.Clear(State); Array.Clear(Mps); State[0] = 4; State[17] = 3; State[18] = 46; }
            private int B(int i) => i < _end ? _d[i] : 0xFF;
            public void Init(byte[] d, int start, int end)
            {
                _d = d; _bp = start; _end = end; _c = (uint)B(_bp) << 16; ByteIn(); _c <<= 7; _ct -= 7; _a = 0x8000;
            }
            private void ByteIn()
            {
                if (B(_bp) == 0xFF)
                {
                    if (B(_bp + 1) > 0x8F) { _c += 0xFF00; _ct = 8; }
                    else { _bp++; _c += (uint)B(_bp) << 9; _ct = 7; }
                }
                else { _bp++; _c += (uint)B(_bp) << 8; _ct = 8; }
            }
            public int Decode(int cx)
            {
                var i = State[cx]; var qe = (uint)Qe[i]; int d;
                _a -= qe;
                if ((_c >> 16) < qe)
                {
                    if (_a < qe) { d = Mps[cx]; State[cx] = Nmps[i]; } else { d = 1 - Mps[cx]; if (Sw[i] == 1) Mps[cx] = 1 - Mps[cx]; State[cx] = Nlps[i]; }
                    _a = qe; Renorm();
                }
                else
                {
                    _c -= qe << 16;
                    if ((_a & 0x8000) == 0)
                    {
                        if (_a < qe) { d = 1 - Mps[cx]; if (Sw[i] == 1) Mps[cx] = 1 - Mps[cx]; State[cx] = Nlps[i]; } else { d = Mps[cx]; State[cx] = Nmps[i]; }
                        Renorm();
                    }
                    else d = Mps[cx];
                }
                return d;
            }
            private void Renorm() { do { if (_ct == 0) ByteIn(); _a <<= 1; _c <<= 1; _ct--; } while ((_a & 0x8000) == 0); }
        }

        private static readonly int[] ZcLlLh = BuildZc(false), ZcHl = BuildZc(true);
        private static int[] BuildZc(bool swap)
        {
            var t = new int[3 * 3 * 5];       // [h][v][d]
            for (var h = 0; h < 3; h++) for (var v = 0; v < 3; v++) for (var d = 0; d < 5; d++)
            {
                int hh = swap ? v : h, vv = swap ? h : v, ctx;
                if (hh == 2) ctx = 8; else if (hh == 1) ctx = vv >= 1 ? 7 : d >= 1 ? 6 : 5; else ctx = vv == 2 ? 4 : vv == 1 ? 3 : d >= 2 ? 2 : d == 1 ? 1 : 0;
                t[(h * 3 + v) * 5 + d] = ctx;
            }
            return t;
        }
        private static int ZcHh(int h, int v, int d)
        {
            var hv = h + v;
            if (d >= 3) return 8; if (d == 2) return hv >= 1 ? 7 : 6; if (d == 1) return hv >= 2 ? 5 : hv == 1 ? 4 : 3; return hv >= 2 ? 2 : hv == 1 ? 1 : 0;
        }

        private void DecodeBlock(CodeBlock cb, Band band, Coding cod)
        {
            var w = cb.X1 - cb.X0; var h = cb.Y1 - cb.Y0; if (w <= 0 || h <= 0) return;
            var numbps = band.Mb - cb.ZeroBp; if (numbps <= 0 || cb.Passes == 0) return;
            var W = w + 2; var sig = new byte[(w + 2) * (h + 2)]; var sgn = new byte[(w + 2) * (h + 2)]; var vis = new byte[(w + 2) * (h + 2)]; var refd = new byte[(w + 2) * (h + 2)];
            var mag = new int[w * h]; var info = new int[w * h]; var style = cod.Style; var mq = new Mq(); mq.ResetContexts();
            var merged = cb.Segs.Select(x => (data: x.Data.ToArray(), passes: x.Passes)).ToList();
            var plane = numbps - 1; var passType = 2; var passNo = 0; var segI = 0; var passesInSeg = 0; var vcausal = (style & 0x08) != 0;
            var zcTable = band.Orient == 1 ? ZcHl : ZcLlLh; var bypass = (style & 0x01) != 0;
            byte[] curData = Array.Empty<byte>(); var raw = false; var rawPos = 0; var rawBit = 0; var rawBuf = 0; var rawFf = false;
            int RawBit()
            {
                if (rawBit == 0) { var b = rawPos < curData.Length ? curData[rawPos++] : 0xFF; rawBuf = b; rawBit = rawFf ? 7 : 8; rawFf = b == 0xFF; }
                rawBit--; return (rawBuf >> rawBit) & 1;
            }
            var lastPlane = plane;
            for (var pass = 0; pass < cb.Passes && plane >= 0; pass++)
            {
                if (passesInSeg == 0)
                {
                    if (segI >= merged.Count) break;
                    curData = merged[segI].data; passesInSeg = merged[segI].passes; segI++;
                    raw = bypass && pass >= 10 && passType != 2;
                    if (raw) { rawPos = 0; rawBit = 0; rawFf = false; } else mq.Init(curData, 0, curData.Length);
                    if ((style & 0x02) != 0 || true) { }
                }
                if ((style & 0x02) != 0 && pass > 0) mq.ResetContexts();
                // helpers over the padded arrays
                int Idx(int x, int y) => (y + 1) * W + x + 1;
                int NbH(int i) => sig[i - 1] + sig[i + 1];
                int NbV(int i, int y) => sig[i - W] + ((vcausal && (y & 3) == 3) ? 0 : sig[i + W]);
                int NbD(int i, int y) => sig[i - W - 1] + sig[i - W + 1] + ((vcausal && (y & 3) == 3) ? 0 : sig[i + W - 1] + sig[i + W + 1]);
                int Zc(int i, int y) { int hh = NbH(i), vv = NbV(i, y), dd = NbD(i, y); return band.Orient == 3 ? ZcHh(hh, vv, dd) : zcTable[(hh * 3 + vv) * 5 + dd]; }
                int SignCtx(int i, int y, out int xor)
                {
                    int Contrib(int j) => sig[j] == 0 ? 0 : sgn[j] == 0 ? 1 : -1;
                    var hc = Math.Clamp(Contrib(i - 1) + Contrib(i + 1), -1, 1); var vc = Math.Clamp(Contrib(i - W) + ((vcausal && (y & 3) == 3) ? 0 : Contrib(i + W)), -1, 1);
                    xor = 0;
                    if (hc == 1) return vc == 1 ? 13 : vc == 0 ? 12 : 11;
                    if (hc == 0) { if (vc == 1) return 10; if (vc == 0) return 9; xor = 1; return 10; }
                    xor = 1; return vc == 1 ? 11 : vc == 0 ? 12 : 13;
                }
                int DecodeSign(int i, int y)
                {
                    if (raw) return RawBit();
                    var cx = SignCtx(i, y, out var xr); return mq.Decode(cx) ^ xr;
                }
                if (passType == 0)                                              // significance propagation
                {
                    for (var sy = 0; sy < h; sy += 4) for (var x = 0; x < w; x++) for (var y = sy; y < Math.Min(sy + 4, h); y++)
                    {
                        var i = Idx(x, y); if (sig[i] != 0) continue;
                        if (NbH(i) + NbV(i, y) + NbD(i, y) == 0) continue;
                        vis[i] = 1;
                        var bit = raw ? RawBit() : mq.Decode(Zc(i, y));
                        if (bit == 1) { var s = DecodeSign(i, y); sig[i] = 1; sgn[i] = (byte)s; mag[y * w + x] = 1 << plane; info[y * w + x] = plane; }
                    }
                }
                else if (passType == 1)                                         // magnitude refinement
                {
                    for (var sy = 0; sy < h; sy += 4) for (var x = 0; x < w; x++) for (var y = sy; y < Math.Min(sy + 4, h); y++)
                    {
                        var i = Idx(x, y); if (sig[i] == 0 || vis[i] != 0) continue;
                        int bit;
                        if (raw) bit = RawBit(); else { var cx = refd[i] != 0 ? 16 : (NbH(i) + NbV(i, y) + NbD(i, y) > 0 ? 15 : 14); bit = mq.Decode(cx); }
                        refd[i] = 1; info[y * w + x] = plane; if (bit == 1) mag[y * w + x] |= 1 << plane;
                    }
                }
                else                                                            // cleanup
                {
                    for (var sy = 0; sy < h; sy += 4) for (var x = 0; x < w; x++)
                    {
                        var y = sy; var runMode = false;
                        if (sy + 4 <= h)
                        {
                            runMode = true;
                            for (var k = 0; k < 4; k++) { var i = Idx(x, sy + k); if (sig[i] != 0 || vis[i] != 0 || NbH(i) + NbV(i, sy + k) + NbD(i, sy + k) != 0) { runMode = false; break; } }
                        }
                        var first = 0;
                        if (runMode)
                        {
                            if (mq.Decode(17) == 0) continue;
                            first = (mq.Decode(18) << 1) | mq.Decode(18);
                            var i0 = Idx(x, sy + first); var s0 = DecodeSign(i0, sy + first); sig[i0] = 1; sgn[i0] = (byte)s0; mag[(sy + first) * w + x] = 1 << plane; info[(sy + first) * w + x] = plane;
                            first++;
                        }
                        for (var k = first; k < 4 && sy + k < h; k++)
                        {
                            var yy = sy + k; var i = Idx(x, yy); if (sig[i] != 0 || vis[i] != 0) continue;
                            if (mq.Decode(Zc(i, yy)) == 1) { var s = DecodeSign(i, yy); sig[i] = 1; sgn[i] = (byte)s; mag[yy * w + x] = 1 << plane; info[yy * w + x] = plane; }
                        }
                    }
                    if ((style & 0x20) != 0) { mq.Decode(18); mq.Decode(18); mq.Decode(18); mq.Decode(18); }       // segmentation symbols
                    Array.Clear(vis);
                }
                lastPlane = passType == 2 ? plane : plane;
                passesInSeg--;
                // next pass
                if (passType == 2) { passType = 0; plane--; } else passType++;
                passNo++;
                if (bypass && passNo >= 10 && passesInSeg == 0) { /* next segment decides raw or not */ }
            }
            // store the coefficients: bits below the last decoded plane are unknown, take the middle of that range
            var bw = band.X1 - band.X0;
            for (var y = 0; y < h; y++) for (var x = 0; x < w; x++)
            {
                var m = mag[y * w + x]; if (m == 0) continue;
                var i = (y + 1) * W + x + 1; float v = m;
                var pend = info[y * w + x]; if (pend > 0) v += (1 << pend) * 0.5f; else if (cod.Transform == 0) v += 0.5f;
                v *= band.Step; if (sgn[i] != 0) v = -v;
                band.Coef[(cb.Y0 - band.Y0 + y) * bw + (cb.X0 - band.X0 + x)] = v;
            }
        }

        // ---------------------------------------------------------------- inverse wavelet
        private float[] InverseDwt(TileComp tc, out int w, out int h)
        {
            var r0 = tc.Res[0]; var cur = r0.Bands[0].Coef; var cw = r0.X1 - r0.X0; var ch = r0.Y1 - r0.Y0;
            var rev = tc.Cod.Transform == 1;
            for (var r = 1; r < tc.Res.Length; r++)
            {
                var res = tc.Res[r]; var rw = res.X1 - res.X0; var rh = res.Y1 - res.Y0; var next = new float[Math.Max(0, rw) * Math.Max(0, rh)];
                if (rw > 0 && rh > 0)
                {
                    // interleave LL (even,even), HL (odd,even), LH (even,odd), HH (odd,odd)
                    var llx0 = (res.X0 + 1) >> 1; var lly0 = (res.Y0 + 1) >> 1;
                    for (var y = 0; y < rh; y++) for (var x = 0; x < rw; x++)
                    {
                        var gx = res.X0 + x; var gy = res.Y0 + y; float v;
                        var ox = (gx & 1) != 0; var oy = (gy & 1) != 0;
                        if (!ox && !oy) v = cur[((gy >> 1) - lly0) * cw + ((gx >> 1) - llx0)];
                        else
                        {
                            var bnd = res.Bands[ox && !oy ? 0 : !ox && oy ? 1 : 2]; var bw = bnd.X1 - bnd.X0;
                            v = bnd.Coef[((gy >> 1) - bnd.Y0) * bw + ((gx >> 1) - bnd.X0)];
                        }
                        next[y * rw + x] = v;
                    }
                    var line = new float[Math.Max(rw, rh)];
                    for (var y = 0; y < rh; y++) { Array.Copy(next, y * rw, line, 0, rw); Lift(line, rw, res.X0 & 1, rev); Array.Copy(line, 0, next, y * rw, rw); }
                    for (var x = 0; x < rw; x++) { for (var y = 0; y < rh; y++) line[y] = next[y * rw + x]; Lift(line, rh, res.Y0 & 1, rev); for (var y = 0; y < rh; y++) next[y * rw + x] = line[y]; }
                }
                cur = next; cw = rw; ch = rh;
            }
            w = cw; h = ch; return cur;
        }

        private static float At(float[] a, int n, int i) { if (n == 1) return a[0]; if (i < 0) i = -i; if (i >= n) i = 2 * (n - 1) - i; if (i < 0) i = 0; return a[i]; }

        private static void Lift(float[] a, int n, int p0, bool rev)
        {
            if (n == 1) { if ((p0 & 1) != 0) a[0] = rev ? MathF.Floor(a[0] / 2) : a[0] / 2; return; }   // a single odd sample is halved
            if (rev)
            {
                for (var k = 0; k < n; k++) if (((k + p0) & 1) == 0) a[k] -= MathF.Floor((At(a, n, k - 1) + At(a, n, k + 1) + 2) / 4);
                for (var k = 0; k < n; k++) if (((k + p0) & 1) != 0) a[k] += MathF.Floor((At(a, n, k - 1) + At(a, n, k + 1)) / 2);
            }
            else
            {
                const float al = -1.586134342059924f, be = -0.052980118572961f, ga = 0.882911075530934f, de = 0.443506852043971f, K = 1.230174104914001f;
                for (var k = 0; k < n; k++) a[k] = ((k + p0) & 1) == 0 ? a[k] * K : a[k] / K;
                for (var k = 0; k < n; k++) if (((k + p0) & 1) == 0) a[k] -= de * (At(a, n, k - 1) + At(a, n, k + 1));
                for (var k = 0; k < n; k++) if (((k + p0) & 1) != 0) a[k] -= ga * (At(a, n, k - 1) + At(a, n, k + 1));
                for (var k = 0; k < n; k++) if (((k + p0) & 1) == 0) a[k] -= be * (At(a, n, k - 1) + At(a, n, k + 1));
                for (var k = 0; k < n; k++) if (((k + p0) & 1) != 0) a[k] -= al * (At(a, n, k - 1) + At(a, n, k + 1));
            }
        }
    }
}
