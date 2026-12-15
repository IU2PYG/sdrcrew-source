// Hand port of rtl_433 src/devices/silver_spring_mesh.c (Silver Spring Networks narrow-band FHSS mesh, GPL-2.0-or-later).
using System;
using System.Collections.Generic;
using System.Text;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_silver_spring_mesh
    {
        private const int PREAMBLE_BITLEN = 32, PHR_BYTELEN = 3, FCS_BYTELEN = 4, MAX_BYTELEN = 512;
        private static readonly byte[] syncPattern = { 0xaa, 0xaa, 0x18, 0xbf };

        private static uint Crc32(byte[] d, int len)
        {
            var crc = 0xffffffffu;
            for (var i = 0; i < len; i++) { crc ^= (uint)d[i] << 24; for (var b = 0; b < 8; b++) crc = (crc & 0x80000000u) != 0 ? (crc << 1) ^ 0x04c11db7u : crc << 1; }
            return crc;
        }

        private static void Descramble(byte[] buf, int len, byte seed)
        {
            var reg = seed;
            for (var i = 0; i < len; i++)
            {
                byte k = 0;
                for (var b = 0; b < 8; b++)
                {
                    k = (byte)((k << 1) | ((reg >> 7) & 1));
                    var t = (byte)(reg & 0x8e); t ^= (byte)(t >> 4); t ^= (byte)(t >> 2); t ^= (byte)(t >> 1);
                    reg = (byte)((reg << 1) | (t & 1));
                }
                buf[i] ^= k;
            }
        }

        // bounded text like the original's snprintf buffers (it clamps at size - 1 characters)
        private sealed class Text { public readonly StringBuilder Sb = new(); public readonly int Max; public Text(int sz) { Max = sz - 1; } public int Len => Sb.Length; public void Add(string s) { var room = Max - Sb.Length; if (room <= 0) return; Sb.Append(s.Length <= room ? s : s[..room]); } public override string ToString() => Sb.ToString(); }

        private sealed class Extras
        {
            public bool SeenDll2, SeenDll4, SeenDll9, SeenMpdu, HaveSeq, HaveFet, HaveRssi, HaveCli, HaveSync;
            public int Retry, FragMore, FragNum, SeqNum, Fet, Rssi, CliTxPri, CliTxTime, CliRxPri, CliRxTime, SyncChannel;
            public Text Routes = new(384), Ipv6 = new(256);
        }

        private static string h8(byte[] b, int o) { var s = ""; for (var k = 0; k < 8; k++) s += b[o + k].ToString("x2"); return s; }

        private static int AppendRoute(byte[] buf, int len, int o, Text outp)
        {
            if (o + 36 > len || buf[o] != 0x21) return 0;
            int count = buf[o + 28]; var total = 36 + 8 * count;
            if (o + total > len) return 0;
            var pathCost = (buf[o + 32] << 8) | buf[o + 33]; var linkCost = (buf[o + 34] << 8) | buf[o + 35];
            outp.Add((outp.Len > 0 ? "; " : "") + $"hop<={buf[o + 1]} cost={pathCost}/{linkCost} egress=");
            outp.Add(h8(buf, o + 20));
            for (var n = 0; n < count; n++) { outp.Add(" next="); outp.Add(h8(buf, o + 36 + 8 * n)); }
            return total;
        }

        private static void ParseRoutes(byte[] buf, int off, int len, Text outp)
        {
            var seg = new byte[len]; Array.Copy(buf, off, seg, 0, len);
            var o = 0;
            while (o < len) { var used = AppendRoute(seg, len, o, outp); if (used == 0) break; o += used; }
        }

        private static uint IpSum(uint sum, byte[] d, int off, int len)
        {
            int i;
            for (i = 0; i + 1 < len; i += 2) sum += (uint)((d[off + i] << 8) | d[off + i + 1]);
            if (i < len) sum += (uint)(d[off + i] << 8);
            return sum;
        }

        private static void ParseIpv6(byte[] p, int off, int len, Text outp)
        {
            if (len < 40) return;
            var plen = (p[off + 4] << 8) | p[off + 5]; int nextHdr = p[off + 6];
            int src = off + 8, dst = off + 24, body = off + 40;
            if (40 + plen > len) return;
            var sb = new StringBuilder("[");
            for (var i = 0; i < 16; i += 2) sb.Append((i > 0 ? ":" : "") + p[src + i].ToString("x2") + p[src + i + 1].ToString("x2"));
            sb.Append("] -> [");
            for (var i = 0; i < 16; i += 2) sb.Append((i > 0 ? ":" : "") + p[dst + i].ToString("x2") + p[dst + i + 1].ToString("x2"));
            sb.Append(']');
            outp.Add(sb.ToString());
            if (nextHdr == 17 && plen >= 8)
            {
                var sport = (p[body] << 8) | p[body + 1]; var dport = (p[body + 2] << 8) | p[body + 3]; var ulen = (p[body + 4] << 8) | p[body + 5];
                if (ulen <= plen)
                {
                    uint sum = 17; sum += (uint)ulen;
                    sum = IpSum(sum, p, src, 16); sum = IpSum(sum, p, dst, 16); sum = IpSum(sum, p, body, ulen);
                    while ((sum >> 16) != 0) sum = (sum & 0xffff) + (sum >> 16);
                    outp.Add($" {sport}->{dport} len={ulen} cksum={((sum & 0xffff) == 0xffff ? "ok" : "bad")}");
                    if (dport == 648 && ulen >= 14) outp.Add($" mgmt_len={(p[body + 12] << 8) | p[body + 13]}");
                }
            }
        }

        private static void ParseMpdu16(byte[] psdu, int vo, int vlen, Extras ex)
        {
            if (vlen < 1) return;
            if (psdu[vo] == 0x21) { ParseRoutes(psdu, vo, vlen, ex.Routes); return; }
            if (vlen < 4) return;
            var pid = psdu[vo] & 0x0f; var addrCnt = psdu[vo + 3] & 0x3f; var hdr = 4 + 8 * addrCnt;
            if (hdr > vlen) return;
            if (pid == 3) ParseRoutes(psdu, vo + hdr, vlen - hdr, ex.Routes);
            else if (pid == 6) ParseIpv6(psdu, vo + hdr, vlen - hdr, ex.Ipv6);
        }

        private static int AppendTlv(byte[] psdu, int len, int i, Text outp, out int type, out bool isDll, Extras? ex)
        {
            type = 0; isDll = false;
            if (i + 2 > len) return 0;
            int h0 = psdu[i], h1 = psdu[i + 1];
            var isMpdu = (h0 & 0x80) != 0;
            type = isMpdu ? h0 >> 3 : (h0 << 1) | (h1 >> 7);
            var vlen = isMpdu ? ((h0 & 7) << 8) | h1 : h1 & 0x7f;
            if (i + 2 + vlen > len) return 0;
            var v = i + 2;
            outp.Add((outp.Len > 0 ? " " : "") + (isMpdu ? "M" : "D") + type + "/" + vlen);
            if (isMpdu && type == 17 && vlen > 0)
            {
                outp.Add("{");
                AppendTlv(psdu, i + 2 + vlen, i + 2, outp, out _, out _, null);
                outp.Add("}");
            }
            if (ex != null)
            {
                if (isMpdu) { ex.SeenMpdu = true; if (type == 16) ParseMpdu16(psdu, v, vlen, ex); }
                else switch (type)
                    {
                        case 2:
                            ex.SeenDll2 = true;
                            if (vlen == 3) { var raw = (psdu[v] << 16) | (psdu[v + 1] << 8) | psdu[v + 2]; ex.HaveCli = true; ex.CliTxPri = (raw >> 21) & 7; ex.CliTxTime = (raw >> 12) & 0x1ff; ex.CliRxPri = (raw >> 9) & 7; ex.CliRxTime = raw & 0x1ff; }
                            break;
                        case 4:
                            ex.SeenDll4 = true;
                            if (vlen == 2) { var raw = (psdu[v] << 8) | psdu[v + 1]; ex.HaveSeq = true; ex.Retry = (raw >> 15) & 1; ex.FragMore = (raw >> 14) & 1; ex.FragNum = (raw >> 10) & 0xf; ex.SeqNum = raw & 0x3ff; }
                            break;
                        case 9:
                            ex.SeenDll9 = true;
                            if (vlen == 1) { ex.HaveRssi = true; ex.Rssi = psdu[v] >= 128 ? psdu[v] - 256 : psdu[v]; }
                            break;
                        case 1:
                            if (vlen == 2) { ex.HaveFet = true; ex.Fet = (psdu[v] << 8) | psdu[v + 1]; }
                            break;
                        case 8:
                            if (vlen == 5) { ex.HaveSync = true; ex.SyncChannel = psdu[v + 4]; }
                            break;
                    }
            }
            isDll = !isMpdu;
            return 2 + vlen;
        }

        private static void ParseTlvs(byte[] psdu, int psduLen, int start, Text outp, Extras ex)
        {
            var i = start; var sawCrc = false;
            while (i < psduLen)
            {
                var used = AppendTlv(psdu, psduLen, i, outp, out var type, out var isDll, ex);
                if (used == 0) break;
                i += used;
                if (isDll && type == 6) { sawCrc = true; continue; }
                if (isDll && type == 5) { if (i < psduLen) outp.Add($" +{psduLen - i}B"); return; }
            }
            if (sawCrc && i + 4 == psduLen)
            {
                var want = ((uint)psdu[i] << 24) | ((uint)psdu[i + 1] << 16) | ((uint)psdu[i + 2] << 8) | psdu[i + 3];
                outp.Add((outp.Len > 0 ? " " : "") + ":" + (Crc32(psdu, i) == want ? "ok" : "bad"));
            }
            else if (i < psduLen) outp.Add((outp.Len > 0 ? " " : "") + $"+{psduLen - i}B");
        }

        private static string Classify(int fctrl, Extras ex)
        {
            if (fctrl == 2) return "broadcast";
            if (fctrl == 3) return "poll";
            if (fctrl == 1)
            {
                if (ex.SeenDll4 || ex.SeenMpdu) return "data";
                if (ex.SeenDll2) return "poll_ack";
                if (ex.SeenDll9) return "data_ack";
            }
            return "";
        }

        private static int decode(BitBuffer bb)
        {
            if (bb.NumRows != 1) return DECODE_ABORT_EARLY;
            var pos = bb.Search(0, 0, syncPattern, PREAMBLE_BITLEN);
            if (pos >= bb.BitsPerRow[0])
            {
                bb.Invert();
                pos = bb.Search(0, 0, syncPattern, PREAMBLE_BITLEN);
                if (pos >= bb.BitsPerRow[0]) return DECODE_ABORT_EARLY;
            }
            var frameStart = pos + PREAMBLE_BITLEN - 1;
            var availBits = bb.BitsPerRow[0] - frameStart;
            if (availBits < (PHR_BYTELEN + FCS_BYTELEN) * 8) return DECODE_ABORT_LENGTH;
            var frame = new byte[MAX_BYTELEN + 8];
            var availBytes = Math.Min(availBits / 8, MAX_BYTELEN);
            bb.Invert();
            bb.ExtractBytes(0, frameStart, frame, availBytes * 8);
            if ((frame[1] & 0xf8) != 0) return DECODE_FAIL_SANITY;
            int channel = frame[0]; var psduLen = ((frame[1] & 7) << 8) | frame[2];
            var frameLen = PHR_BYTELEN + psduLen + FCS_BYTELEN;
            if (psduLen < 1 || frameLen > availBytes) return DECODE_ABORT_LENGTH;
            var psdu = new byte[MAX_BYTELEN + 8]; var scrLen = psduLen + FCS_BYTELEN; var seedFound = -1;
            for (var seed = 1; seed < 256 && seedFound < 0; seed++)
            {
                Array.Copy(frame, PHR_BYTELEN, psdu, 0, scrLen);
                Descramble(psdu, scrLen, (byte)seed);
                var fcs = ((uint)psdu[psduLen] << 24) | ((uint)psdu[psduLen + 1] << 16) | ((uint)psdu[psduLen + 2] << 8) | psdu[psduLen + 3];
                if (Crc32(psdu, psduLen) == fcs) seedFound = seed;
            }
            if (seedFound < 0) return DECODE_FAIL_MIC;
            var psduStr = Convert.ToHexString(psdu, 0, psduLen).ToLowerInvariant();
            int fctrl = psdu[0]; var addrOff = 1; string dst = "", src = "";
            if ((fctrl & 1) != 0 && addrOff + 8 <= psduLen) { dst = h8(psdu, addrOff); addrOff += 8; }
            if ((fctrl & 2) != 0 && addrOff + 8 <= psduLen) { src = h8(psdu, addrOff); addrOff += 8; }
            var tlv = new Text(256); var ex = new Extras();
            ParseTlvs(psdu, psduLen, addrOff, tlv, ex);
            var link = Classify(fctrl, ex);
            var m = new Rtl433Message().A("model", "SilverSpring-Mesh");
            if (dst.Length > 0) m.A("dst_id", dst);
            if (src.Length > 0) m.A("src_id", src);
            m.A("channel", channel).A("seed", seedFound).A("len", psduLen);
            if (link.Length > 0) m.A("link", link);
            if (ex.HaveSeq) m.A("seq_num", ex.SeqNum).A("frag_num", ex.FragNum).A("frag_more", ex.FragMore).A("retry", ex.Retry);
            if (ex.HaveFet) m.A("fet", ex.Fet);
            if (ex.HaveRssi) m.A("rssi", ex.Rssi);
            if (ex.HaveCli) m.A("cli_tx_pri", ex.CliTxPri).A("cli_tx_time", ex.CliTxTime).A("cli_rx_pri", ex.CliRxPri).A("cli_rx_time", ex.CliRxTime);
            if (ex.HaveSync) m.A("sync_channel", ex.SyncChannel);
            if (ex.Routes.Len > 0) m.A("routes", ex.Routes.ToString());
            if (ex.Ipv6.Len > 0) m.A("ipv6", ex.Ipv6.ToString());
            if (tlv.Len > 0) m.A("tlvs", tlv.ToString());
            m.A("data", psduStr).A("mic", "CRC");
            Emit(m);
            return 1;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "Silver Spring Networks mesh endpoint (-s 1600k)", Modulation = Modulation.FskPcm, Short = 10, Long = 10, Reset = 1000, Decode = bb => Run(bb, decode) });
        }
    }
}
