using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>One valid SSDV packet (a 256-byte slice of a JPEG sent by a balloon or a satellite).</summary>
    public sealed class SsdvPacket
    {
        public bool HasFec { get; init; }
        public string Callsign { get; init; } = "";
        public int ImageId { get; init; }
        public int PacketId { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public bool Eoi { get; init; }
        public int Quality { get; init; }
        public int McuMode { get; init; }
        public int McuOffset { get; init; }
        public int McuId { get; init; }
        public int McuCount { get; init; }
        public byte[] Payload { get; init; } = Array.Empty<byte>();
        /// <summary>Byte errors that the Reed-Solomon code repaired (0 = the packet arrived clean).</summary>
        public int Corrected { get; init; }
        public string Key => Callsign + "/" + ImageId;
    }

    /// <summary>
    /// SSDV ("slow scan digital video"): a JPEG cut into 256-byte packets that each start at a known MCU, so a lost packet only
    /// costs a few blocks of the picture. Packet layout, CRC and Reed-Solomon parameters as published in the SSDV format
    /// description (UKHAS wiki / the reference encoder); this is an independent implementation.
    /// </summary>
    public static class Ssdv
    {
        public const int PacketSize = 256, HeaderSize = 15, CrcSize = 4, RsSize = 32;

        // ------------------------------------------------------------------ CRC32 (zlib)
        private static readonly uint[] CrcTable = BuildCrcTable();
        private static uint[] BuildCrcTable()
        {
            var t = new uint[256];
            for (uint i = 0; i < 256; i++) { var c = i; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1; t[i] = c; }
            return t;
        }
        public static uint Crc32(ReadOnlySpan<byte> d)
        {
            var c = 0xFFFFFFFFu;
            foreach (var b in d) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
            return c ^ 0xFFFFFFFF;
        }

        // ------------------------------------------------------------------ callsign (base 40)
        public static string DecodeCallsign(uint code)
        {
            if (code > 0xF423FFFF) return "";
            var sb = new System.Text.StringBuilder();
            while (code != 0)
            {
                var s = (int)(code % 40);
                sb.Append(s == 0 ? '-' : s < 11 ? (char)('0' + s - 1) : s < 14 ? '-' : (char)('A' + s - 14));
                code /= 40;
            }
            return sb.ToString();
        }

        public static uint EncodeCallsign(string cs)
        {
            uint x = 0;
            var c = cs.Length > 6 ? cs[..6] : cs;
            for (var i = c.Length - 1; i >= 0; i--)
            {
                x *= 40;
                var ch = c[i];
                if (ch is >= 'A' and <= 'Z') x += (uint)(ch - 'A' + 14);
                else if (ch is >= 'a' and <= 'z') x += (uint)(ch - 'a' + 14);
                else if (ch is >= '0' and <= '9') x += (uint)(ch - '0' + 1);
            }
            return x;
        }

        // ------------------------------------------------------------------ Reed-Solomon RS(255,223), GF(2^8) poly 0x187, first root 112, primitive 11
        private const int Nn = 255, Fcr = 112, Prim = 11;
        private static readonly byte[] Exp = new byte[512];
        private static readonly byte[] Log = new byte[256];
        private static readonly byte[] Gen = BuildGenerator();

        static Ssdv()
        {
            int x = 1;
            for (var i = 0; i < 255; i++) { Exp[i] = (byte)x; Log[x] = (byte)i; x <<= 1; if ((x & 0x100) != 0) x ^= 0x187; }
            for (var i = 255; i < 512; i++) Exp[i] = Exp[i - 255];
        }

        private static byte Mul(int a, int b) => a == 0 || b == 0 ? (byte)0 : Exp[Log[a] + Log[b]];
        private static byte Div(int a, int b) => a == 0 ? (byte)0 : Exp[(Log[a] + 255 - Log[b]) % 255];
        private static byte Pow(int e) => Exp[((e % 255) + 255) % 255];

        // g(x) = product of (x - alpha^(prim*(fcr+i))), i = 0..31, highest degree first
        private static byte[] BuildGenerator()
        {
            // the tables are built in the static constructor, which runs after field initialisers: build them here too
            int x = 1;
            var exp = new byte[512]; var log = new byte[256];
            for (var i = 0; i < 255; i++) { exp[i] = (byte)x; log[x] = (byte)i; x <<= 1; if ((x & 0x100) != 0) x ^= 0x187; }
            for (var i = 255; i < 512; i++) exp[i] = exp[i - 255];
            byte M(int a, int b) => a == 0 || b == 0 ? (byte)0 : exp[log[a] + log[b]];
            var g = new byte[RsSize + 1]; g[0] = 1;                    // degree 0 so far
            var deg = 0;
            for (var i = 0; i < RsSize; i++)
            {
                var root = exp[(Prim * (Fcr + i)) % 255];
                var ng = new byte[RsSize + 1];
                for (var j = 0; j <= deg; j++)
                {
                    ng[j] ^= g[j];                                    // x * g
                    ng[j + 1] ^= M(g[j], root);                       // root * g
                }
                g = ng; deg++;
            }
            return g;
        }

        /// <summary>Parity (32 bytes) for the first 223 bytes of <paramref name="data255"/> (the packet minus its sync byte).</summary>
        public static void RsEncode(byte[] data255)
        {
            var par = new byte[RsSize];
            for (var i = 0; i < Nn - RsSize; i++)
            {
                var fb = data255[i] ^ par[0];
                Array.Copy(par, 1, par, 0, RsSize - 1); par[RsSize - 1] = 0;
                if (fb != 0) for (var j = 0; j < RsSize; j++) par[j] ^= Mul(fb, Gen[j + 1]);
            }
            Array.Copy(par, 0, data255, Nn - RsSize, RsSize);
        }

        /// <summary>Repairs up to 16 wrong bytes in a 255-byte codeword. Returns the number repaired, or -1 if it cannot.</summary>
        public static int RsDecode(byte[] cw)
        {
            var s = new int[RsSize]; var any = false;
            for (var i = 0; i < RsSize; i++)
            {
                var root = Pow(Prim * (Fcr + i));
                int v = 0;
                for (var j = 0; j < Nn; j++) v = cw[j] ^ Mul(v, root);
                s[i] = v; if (v != 0) any = true;
            }
            if (!any) return 0;

            // Berlekamp-Massey
            var lam = new int[RsSize + 1]; lam[0] = 1;
            var b = new int[RsSize + 1]; b[0] = 1;
            int L = 0, m = 1, bd = 1;
            for (var n = 0; n < RsSize; n++)
            {
                var d = s[n];
                for (var i = 1; i <= L; i++) d ^= Mul(lam[i], s[n - i]);
                if (d == 0) { m++; continue; }
                var t = (int[])lam.Clone();
                var coef = Div(d, bd);
                for (var i = 0; i + m <= RsSize; i++) lam[i + m] ^= Mul(coef, b[i]);
                if (2 * L <= n) { L = n + 1 - L; b = t; bd = d; m = 1; } else m++;
            }
            if (L > RsSize / 2) return -1;

            // Chien search: position j (0 = first byte) has locator X = alpha^(prim*(254-j)); root of lambda at X^-1
            var pos = new List<int>(); var xs = new List<int>();
            for (var j = 0; j < Nn; j++)
            {
                var X = Pow(Prim * (254 - j));
                var xinv = Pow(-(Prim * (254 - j)));
                int v = 0, p = 1;
                for (var i = 0; i <= L; i++) { v ^= Mul(lam[i], p); p = Mul(p, xinv); }
                if (v == 0) { pos.Add(j); xs.Add(X); }
            }
            if (pos.Count != L) return -1;

            // Forney: omega(x) = S(x) * lambda(x) mod x^32 ; e = X^(1-fcr) * omega(X^-1) / lambda'(X^-1)
            var omega = new int[RsSize];
            for (var i = 0; i < RsSize; i++) { int v = 0; for (var j = 0; j <= i && j <= L; j++) v ^= Mul(lam[j], s[i - j]); omega[i] = v; }
            for (var k = 0; k < pos.Count; k++)
            {
                var X = xs[k]; var xinv = Div(1, X);
                int om = 0, p = 1;
                for (var i = 0; i < RsSize; i++) { om ^= Mul(omega[i], p); p = Mul(p, xinv); }
                int dl = 0;                                            // formal derivative of lambda: its odd terms
                for (var i = 1; i <= L; i += 2) { int pw = 1; for (var e = 0; e < i - 1; e++) pw = Mul(pw, xinv); dl ^= Mul(lam[i], pw); }
                if (dl == 0) return -1;
                var xe = Pow(Log[X] * (1 - Fcr));                      // X^(1-fcr)
                cw[pos[k]] ^= Mul(Mul(xe, om), Div(1, dl));
            }
            // verify
            for (var i = 0; i < RsSize; i++)
            {
                var root = Pow(Prim * (Fcr + i));
                int v = 0;
                for (var j = 0; j < Nn; j++) v = cw[j] ^ Mul(v, root);
                if (v != 0) return -1;
            }
            return pos.Count;
        }

        // ------------------------------------------------------------------ packet parsing
        /// <summary>
        /// Reads an SSDV packet out of <paramref name="data"/>: 256 bytes (the first byte is the sync 0x55) or 255 bytes (sync left off).
        /// The CRC must match, after a Reed-Solomon repair if the packet has FEC and the CRC does not match at first.
        /// </summary>
        public static bool TryParse(ReadOnlySpan<byte> data, out SsdvPacket packet)
        {
            packet = null!;
            if (data.Length != PacketSize && data.Length != PacketSize - 1) return false;
            var pkt = new byte[PacketSize];
            if (data.Length == PacketSize) data.CopyTo(pkt); else data.CopyTo(pkt.AsSpan(1));
            pkt[0] = 0x55;

            var type = pkt[1];
            if (type != 0x66 && type != 0x67) return false;
            var fec = type == 0x66;
            var payload = PacketSize - HeaderSize - CrcSize - (fec ? RsSize : 0);
            var crcLen = HeaderSize + payload - 1;                      // from byte 1

            bool CrcOk(byte[] p) =>
                Crc32(p.AsSpan(1, crcLen)) == (uint)((p[1 + crcLen] << 24) | (p[2 + crcLen] << 16) | (p[3 + crcLen] << 8) | p[4 + crcLen]);

            var corrected = 0;
            if (!CrcOk(pkt))
            {
                if (!fec) return false;
                var cw = new byte[Nn]; Array.Copy(pkt, 1, cw, 0, Nn);
                var r = RsDecode(cw);
                if (r < 0) return false;
                Array.Copy(cw, 0, pkt, 1, Nn);
                pkt[1] = 0x66;
                if (!CrcOk(pkt)) return false;
                corrected = r;
            }

            var w = pkt[9] << 4; var h = pkt[10] << 4;
            var mode = pkt[11] & 3;
            var mcus = pkt[9] * pkt[10] * (mode == 0 ? 1 : mode == 3 ? 4 : 2);
            var mcuId = (pkt[13] << 8) | pkt[14];
            var mcuOff = pkt[12];
            if (w == 0 || h == 0) return false;
            if (mcuId != 0xFFFF && (mcuId >= mcus || mcuOff >= payload)) return false;

            packet = new SsdvPacket
            {
                HasFec = fec, Callsign = DecodeCallsign((uint)((pkt[2] << 24) | (pkt[3] << 16) | (pkt[4] << 8) | pkt[5])), ImageId = pkt[6],
                PacketId = (pkt[7] << 8) | pkt[8], Width = w, Height = h, Eoi = ((pkt[11] >> 2) & 1) != 0, Quality = ((pkt[11] >> 3) & 7) ^ 4,
                McuMode = mode, McuOffset = mcuOff, McuId = mcuId, McuCount = mcus, Payload = pkt.AsSpan(HeaderSize, payload).ToArray(), Corrected = corrected,
            };
            return true;
        }

        /// <summary>Finds the SSDV packet in the information field of an AX.25 frame (the field is normally exactly one packet).</summary>
        public static SsdvPacket? FromAx25Info(byte[] info)
        {
            foreach (var len in new[] { PacketSize, PacketSize - 1 })
            {
                if (info.Length < len) continue;
                // the packet is the last len bytes of the info field, or starts at the beginning
                if (TryParse(info.AsSpan(info.Length - len, len), out var a)) return a;
                if (TryParse(info.AsSpan(0, len), out var b)) return b;
            }
            return null;
        }
    }
}
