using System;

namespace SDRCrew.Web.Services.Rtl433Native
{
    // Ports of the checksum helpers of rtl_433 (bit_util.c, GPL-2.0-or-later).
    public static class BitUtil
    {
        public static byte Reverse8(int x) { var r = 0; for (var i = 0; i < 8; i++) if ((x & (1 << i)) != 0) r |= 0x80 >> i; return (byte)r; }

        public static byte Crc4(ReadOnlySpan<byte> m, int n, int poly, int init)
        {
            var rem = (uint)init << 4; var p = (uint)poly << 4;
            for (var i = 0; i < n; i++) { rem ^= m[i]; for (var b = 0; b < 8; b++) rem = (rem & 0x80) != 0 ? (rem << 1) ^ p : rem << 1; }
            return (byte)((rem >> 4) & 0x0F);
        }

        public static byte Crc7(ReadOnlySpan<byte> m, int n, int poly, int init)
        {
            var rem = (uint)init << 1; var p = (uint)poly << 1;
            for (var i = 0; i < n; i++) { rem ^= m[i]; for (var b = 0; b < 8; b++) rem = (rem & 0x80) != 0 ? (rem << 1) ^ p : rem << 1; }
            return (byte)((rem >> 1) & 0x7F);
        }

        public static byte Crc8(ReadOnlySpan<byte> m, int n, int poly, int init)
        {
            var rem = (byte)init;
            for (var i = 0; i < n; i++) { rem ^= m[i]; for (var b = 0; b < 8; b++) rem = (byte)((rem & 0x80) != 0 ? (rem << 1) ^ poly : rem << 1); }
            return rem;
        }

        public static byte Crc8le(ReadOnlySpan<byte> m, int n, int poly, int init)
        {
            var rem = Reverse8(init); var p = Reverse8(poly);
            for (var i = 0; i < n; i++) { rem ^= m[i]; for (var b = 0; b < 8; b++) rem = (byte)((rem & 1) != 0 ? (rem >> 1) ^ p : rem >> 1); }
            return rem;
        }

        public static ushort Crc16(ReadOnlySpan<byte> m, int n, int poly, int init)
        {
            var rem = (ushort)init;
            for (var i = 0; i < n; i++) { rem ^= (ushort)(m[i] << 8); for (var b = 0; b < 8; b++) rem = (ushort)((rem & 0x8000) != 0 ? (rem << 1) ^ poly : rem << 1); }
            return rem;
        }

        public static ushort Crc16lsb(ReadOnlySpan<byte> m, int n, int poly, int init)
        {
            var rem = (ushort)init;
            for (var i = 0; i < n; i++) { rem ^= m[i]; for (var b = 0; b < 8; b++) rem = (ushort)((rem & 1) != 0 ? (rem >> 1) ^ poly : rem >> 1); }
            return rem;
        }

        public static byte LfsrDigest8(ReadOnlySpan<byte> m, int bytes, int gen, int key)
        {
            byte sum = 0; var k8 = (byte)key;
            for (var k = 0; k < bytes; k++) { var data = m[k]; for (var i = 7; i >= 0; i--) { if (((data >> i) & 1) != 0) sum ^= k8; k8 = (byte)((k8 & 1) != 0 ? (k8 >> 1) ^ gen : k8 >> 1); } }
            return sum;
        }

        public static byte LfsrDigest8Reflect(ReadOnlySpan<byte> m, int bytes, int gen, int key)
        {
            byte sum = 0; var k8 = (byte)key;
            for (var k = bytes - 1; k >= 0; k--) { var data = m[k]; for (var i = 0; i < 8; i++) { if (((data >> i) & 1) != 0) sum ^= k8; k8 = (byte)((k8 & 0x80) != 0 ? (k8 << 1) ^ gen : k8 << 1); } }
            return sum;
        }

        public static ushort LfsrDigest16(ReadOnlySpan<byte> m, int bytes, int gen, int key)
        {
            ushort sum = 0; var k16 = (ushort)key;
            for (var k = 0; k < bytes; k++) { var data = m[k]; for (var i = 7; i >= 0; i--) { if (((data >> i) & 1) != 0) sum ^= k16; k16 = (ushort)((k16 & 1) != 0 ? (k16 >> 1) ^ gen : k16 >> 1); } }
            return sum;
        }

        public static int Parity8(int x) => System.Numerics.BitOperations.PopCount((uint)(x & 0xFF)) & 1;
        public static int ParityBytes(ReadOnlySpan<byte> m, int n) { var r = 0; for (var i = 0; i < n; i++) r ^= Parity8(m[i]); return r; }
        public static byte XorBytes(ReadOnlySpan<byte> m, int n) { byte r = 0; for (var i = 0; i < n; i++) r ^= m[i]; return r; }
        public static int AddBytes(ReadOnlySpan<byte> m, int n) { var r = 0; for (var i = 0; i < n; i++) r += m[i]; return r; }
        public static int AddNibbles(ReadOnlySpan<byte> m, int n) { var r = 0; for (var i = 0; i < n; i++) r += (m[i] >> 4) + (m[i] & 0x0F); return r; }
        public static void ReverseBytes(byte[] m, int n) { for (var i = 0; i < n; i++) m[i] = Reverse8(m[i]); }
    }
}
