using System;
using System.Collections.Generic;
using System.Linq;
using SDRCrew.Web.Services.Acars;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Iridium duplex data frames: link control word, DA (short burst data) frames, IDA fragment reassembly, SBD transport and ACARS over SBD. Ported from the BSD-2 iridium-toolkit
    /// via the MIT/Apache crate xng (LCW permutation and BCH polynomials 29/465/41, DA block mapping into BCH(31,21) poly 3545 blocks, CRC-CCITT placement, fragment counter and
    /// timing rules, SBD pre-header variants); see THIRD_PARTY_NOTICES.md. Verified only by a loopback with an own encoder (no real duplex frame was available).
    /// </summary>
    public static class IridiumSbd
    {
        private static readonly int[] LcwTable = { 40, 39, 36, 35, 32, 31, 28, 27, 24, 23, 20, 19, 16, 15, 12, 11, 8, 7, 4, 3, 41, 38, 37, 34, 33, 30, 29, 26, 25, 22, 21, 18, 17, 14, 13, 10, 9, 6, 5, 2, 1, 46, 45, 44, 43, 42 };
        private const uint HdrPoly = 29, Lcw2Poly = 465, Lcw3Poly = 41, DaPoly = 3545;

        public sealed record DaFrame(bool Continuation, int Ctr, int Len, byte[] Data, bool CrcOk, int Corrected);

        private static (byte[] Odd, byte[] Even) De2(byte[] g, int off, int nbits)
        {
            var n = nbits / 2; var sy = new byte[n][]; for (var i = 0; i < n; i++) sy[i] = new[] { g[off + 2 * i + 1], g[off + 2 * i] };
            var even = new List<byte>(); var odd = new List<byte>();
            for (var x = n - 2; x >= 0; x -= 2) even.AddRange(sy[x]);
            for (var x = n - 1; x >= 0; x -= 2) odd.AddRange(sy[x]);
            return (odd.ToArray(), even.ToArray());
        }
        public static byte[] Inter2(byte[] odd, byte[] even)
        {
            var n = (odd.Length + even.Length) / 2; var sy = new byte[n][]; var x = n - 1;
            for (var i = 0; i + 1 < odd.Length; i += 2) { sy[x] = new[] { odd[i], odd[i + 1] }; x -= 2; }
            x = n - 2; for (var i = 0; i + 1 < even.Length; i += 2) { sy[x] = new[] { even[i], even[i + 1] }; x -= 2; }
            return sy.SelectMany(p => new[] { p[1], p[0] }).ToArray();
        }
        private static byte[] Slice(byte[] a, int o, int l) => a.AsSpan(o, l).ToArray();
        private static int Bits(byte[] b, int from, int to) { var v = 0; for (var i = from; i < to; i++) v = (v << 1) | b[i]; return v; }

        /// <summary>46-bit LCW (bits right after the access code): frame type, lcw2, lcw3 and number of corrected bits, or null.</summary>
        public static (int Ft, int Lcw2, int Lcw3, int Errs)? DecodeLcw(byte[] data)
        {
            if (data.Length < 46) return null;
            var lcw = LcwTable.Select(i => data[i - 1]).ToArray();
            var b1 = Slice(lcw, 0, 7); var e1 = IridiumNative.BchRepair(HdrPoly, b1); if (e1 < 0) return null;
            var b2a = Slice(lcw, 7, 13).Concat(new byte[] { 0 }).ToArray(); var r2a = IridiumNative.BchRepair(Lcw2Poly, b2a);
            var b2b = Slice(lcw, 7, 13).Concat(new byte[] { 1 }).ToArray(); var r2b = IridiumNative.BchRepair(Lcw2Poly, b2b);
            int e2; byte[] b2;
            if (r2a >= 0 && r2b >= 0 && r2b < r2a) { e2 = r2b; b2 = b2b; } else if (r2a >= 0) { e2 = r2a; b2 = b2a; } else if (r2b >= 0) { e2 = r2b; b2 = b2b; } else return null;
            var b3 = Slice(lcw, 20, 26); var e3 = IridiumNative.BchRepair(Lcw3Poly, b3); if (e3 < 0) return null;
            return (Bits(b1, 0, 3), Bits(b2, 0, 6), Bits(b3, 0, 21), e1 + e2 + e3);
        }

        public static ushort Crc3740(byte[] d)
        {
            var c = 0xFFFF;
            foreach (var b in d) { c ^= b << 8; for (var k = 0; k < 8; k++) c = (c & 0x8000) != 0 ? (c << 1) ^ 0x1021 : c << 1; c &= 0xFFFF; }
            return (ushort)c;
        }
        public static byte[] PackBits(IEnumerable<byte> bits) { var l = bits.ToArray(); var o = new byte[l.Length / 8]; for (var i = 0; i < o.Length; i++) { var v = 0; for (var k = 0; k < 8; k++) v = (v << 1) | l[8 * i + k]; o[i] = (byte)v; } return o; }

        /// <summary>The 312 bits after the LCW of a data frame: 124-bit chunks into a 2-way deinterleave, BCH(31,21) poly 3545 blocks in the order b4 b2 b3 b1, final 64-bit chunk with two blocks.</summary>
        public static DaFrame? DecodeDa(byte[] data)
        {
            if (data.Length < 312) return null;
            var blocks = new List<byte[]>();
            for (var c = 0; c < 2; c++)
            {
                var (b1, b2) = De2(data, c * 124, 124); var all = b1.Concat(b2).ToArray();
                var q = Enumerable.Range(0, 4).Select(i => Slice(all, 31 * i, 31)).ToArray();
                blocks.Add(q[3]); blocks.Add(q[1]); blocks.Add(q[2]); blocks.Add(q[0]);
            }
            var (o1, o2) = De2(data, 248, 64); blocks.Add(o2.Skip(1).ToArray()); blocks.Add(o1.Skip(1).ToArray());
            var bits = new List<byte>(); var fixedN = 0;
            foreach (var blk in blocks) { var e = IridiumNative.BchRepair(DaPoly, blk); if (e < 0) return null; if (e > 0) fixedN++; bits.AddRange(blk.Take(20)); }
            var bb = bits.ToArray(); if (Bits(bb, 17, 20) != 0 || Bits(bb, 196, 200) != 0) return null;
            var payload = PackBits(bb.Skip(20).Take(160)); var len = Bits(bb, 11, 16);
            var stream = bb.Take(20).Concat(new byte[12]).Concat(bb.Skip(20).Take(176)).ToArray();
            var ok = len > 0 && Crc3740(PackBits(stream)) == 0;
            return new DaFrame(bb[3] == 1, Bits(bb, 5, 8), len, payload, ok, fixedN);
        }

        /// <summary>Data frame (bits from the access code): LCW frame type 2 then DA.</summary>
        public static DaFrame? DecodeDaBits(byte[] bits)
        {
            if (bits.Length < 24 + 46 + 312) return null;
            var data = bits.AsSpan(24).ToArray(); var l = DecodeLcw(data);
            if (l == null || l.Value.Ft != 2 || l.Value.Errs > 6) return null;
            return DecodeDa(data.AsSpan(46).ToArray());
        }

        private sealed class Pending { public double Freq; public bool Ul; public int NextCtr; public List<byte> Data = new(); public double Last; }
        private sealed class Multi { public int MsgNo, MsgCnt, Typ; public string Hdr = ""; public bool Ul; public List<byte> Body = new(); public double Last; }

        /// <summary>Reassembles DA fragments (same channel, direction, counter + 1, within 280 ms), then the SBD transport (multi packet by sequence number) and extracts ACARS.</summary>
        public sealed class Reassembler
        {
            private readonly List<Pending> _buf = new(); private readonly List<Multi> _multi = new();

            public string? Push(DaFrame f, double time, double freq, bool ul)
            {
                if (!f.CrcOk) return null;
                _buf.RemoveAll(p => time - p.Last >= 1.0);
                var bytes = f.Data.Take(Math.Min(f.Len, 20)).ToArray();
                var i = _buf.FindIndex(p => Math.Abs(p.Freq - freq) < 2000 && p.Ul == ul && p.NextCtr == f.Ctr && time >= p.Last && time <= p.Last + 0.28);
                if (i >= 0)
                {
                    _buf[i].Data.AddRange(bytes); _buf[i].Last = time;
                    if (f.Continuation) { _buf[i].NextCtr = (f.Ctr + 1) % 8; return null; }
                    var p = _buf[i]; _buf.RemoveAt(i); return ParseL2(p.Data.ToArray(), p.Ul, time, freq);
                }
                if (f.Ctr == 0 && !f.Continuation) return ParseL2(bytes, ul, time, freq);
                if (f.Ctr == 0 && f.Continuation) _buf.Add(new Pending { Freq = freq, Ul = ul, NextCtr = 1, Data = bytes.ToList(), Last = time });
                return null;
            }

            private string? ParseL2(byte[] data, bool ul, double time, double freq)
            {
                if (data.Length < 5) return null;
                _multi.RemoveAll(m => time - m.Last >= 5.0);
                int typ; var rest = data.Skip(2).ToArray(); var msgNo = 0; var msgCnt = -1; var hdr = "";
                if (data[0] == 0x76 && data[1] != 5) typ = (data[0] << 8) | data[1];
                else if (data[0] == 0x06 && data[1] == 0x00) typ = 0x0600;
                else return null;
                if (typ == 0x0600)
                {
                    if (rest.Length < 29) return null;
                    msgCnt = rest[15]; msgNo = rest[15] == 0 ? 0 : 1; hdr = $"messaggi {rest[15]}";
                    return Emit(typ, rest.Skip(29).ToArray(), hdr, freq, msgNo, msgCnt, ul, time);
                }
                if ((typ >> 8) == 0x76 && (typ & 0xff) == 0x08 && rest.Length > 0)
                {
                    if (rest[0] == 0x26 && rest.Length >= 7) { hdr = $"mtmsn {(rest[1] << 8) | rest[2]} pacchetti {rest[3]} coda {rest[4]}"; msgCnt = rest[3]; rest = rest.Skip(7).ToArray(); }
                    else if (rest[0] == 0x20 && rest.Length >= 5) { msgCnt = rest[3]; rest = rest.Skip(5).ToArray(); }
                }
                if (ul && rest.Length >= 3 && (rest[0] == 0x50 || rest[0] == 0x51)) rest = rest.Skip(3).ToArray();
                if (rest.Length > 3 && rest[0] == 0x10) { var len = rest[1]; msgNo = rest[2]; rest = rest.Skip(3).ToArray(); if (rest.Length > len) rest = rest.Take(len).ToArray(); }
                return Emit(typ, rest, hdr, freq, msgNo, msgCnt, ul, time);
            }

            private string? Emit(int typ, byte[] body, string hdr, double freq, int msgNo, int msgCnt, bool ul, double time)
            {
                if (msgNo == 0 || (msgCnt <= 1 && msgNo == 1)) return Render(typ, body, hdr, freq, 1);
                if (msgCnt > 1 && msgNo == 1) { _multi.Add(new Multi { MsgNo = 1, MsgCnt = msgCnt, Typ = typ, Hdr = hdr, Ul = ul, Body = body.ToList(), Last = time }); return null; }
                if (msgNo > 1)
                {
                    var i = _multi.FindIndex(m => m.Ul == ul && msgNo == m.MsgNo + 1 && msgNo <= m.MsgCnt); if (i < 0) return null;
                    _multi[i].Body.AddRange(body); _multi[i].MsgNo = msgNo; _multi[i].Last = time;
                    if (msgNo == _multi[i].MsgCnt) { var m = _multi[i]; _multi.RemoveAt(i); return Render(m.Typ, m.Body.ToArray(), m.Hdr, freq, m.MsgCnt); }
                    return null;
                }
                return Render(typ, body, hdr, freq, 1);
            }

            private static string Render(int typ, byte[] payload, string hdr, double freq, int packets)
            {
                var head = $"SBD tipo {typ:x4}{(hdr.Length > 0 ? " (" + hdr + ")" : "")}{(packets > 1 ? $", {packets} pacchetti" : "")}: ";
                if (payload.Length >= 16 && payload[0] == 0x01)
                {
                    var body = payload.Length > 9 && payload[1] == 0x03 ? new byte[] { 0x01 }.Concat(payload.Skip(9)).ToArray() : payload;
                    var m = AcarsDecoder.Decode(body.Skip(1).ToArray(), body.Length - 1, freq / 1e6);
                    if (m != null) return head + $"ACARS {(m.IsDownlink ? "da aereo" : "a terra")} {m.Registration} etichetta {m.Label} blocco {m.BlockId}: " + m.Text.Replace("\r", " ").Replace("\n", " ");
                    return head + "ACARS con errori: " + Convert.ToHexString(body);
                }
                var printable = payload.Count(b => b >= 0x20 && b < 0x7f);
                return head + (printable * 2 >= payload.Length ? new string(payload.Select(b => b >= 0x20 && b < 0x7f ? (char)b : '.').ToArray()) : Convert.ToHexString(payload));
            }
        }
    }
}
