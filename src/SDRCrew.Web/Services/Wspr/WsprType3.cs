using System;
using System.Collections.Concurrent;
using System.Text;

namespace SDRCrew.Web.Services.Wspr
{
    /// <summary>
    /// WSPR type 3 messages: "&lt;callsign&gt; LOCATOR6 power". The 50 bits carry the six character locator (rotated one place so that it packs like a callsign: "FK52UD" is sent as "K52UDF"),
    /// a 15 bit hash of the callsign instead of the callsign, and the power as 63 - dBm in the low 7 bits (type 1 has 64 + dBm there, so the two never mix).
    /// The hash is Bob Jenkins' lookup3 "hashlittle" (public domain) of the callsign with initial value 146, kept to 15 bits; the callsign is found again from a table of callsigns heard
    /// in other messages (<see cref="Remember"/>). Structure as read in OnAir's description of the format (GPL: no code taken) and checked here by round trip only: there is no
    /// recording of a type 3 message in the test set.
    /// </summary>
    public static class WsprType3
    {
        private static uint Rot(uint x, int k) => (x << k) | (x >> (32 - k));

        /// <summary>lookup3 hashlittle of a byte string (the result of the reference C code on a little-endian machine).</summary>
        public static uint HashLittle(ReadOnlySpan<byte> key, uint initval)
        {
            uint a, b, c; a = b = c = 0xdeadbeef + (uint)key.Length + initval;
            var k = key;
            while (k.Length > 12)
            {
                a += BitConverter.ToUInt32(k.Slice(0, 4)); b += BitConverter.ToUInt32(k.Slice(4, 4)); c += BitConverter.ToUInt32(k.Slice(8, 4));
                a -= c; a ^= Rot(c, 4); c += b; b -= a; b ^= Rot(a, 6); a += c; c -= b; c ^= Rot(b, 8); b += a;
                a -= c; a ^= Rot(c, 16); c += b; b -= a; b ^= Rot(a, 19); a += c; c -= b; c ^= Rot(b, 4); b += a;
                k = k.Slice(12);
            }
            if (k.Length == 0) return c;
            var t = new byte[12]; k.CopyTo(t); uint Byte(int i) => t[i];
            a += Byte(0) | Byte(1) << 8 | Byte(2) << 16 | Byte(3) << 24;
            b += Byte(4) | Byte(5) << 8 | Byte(6) << 16 | Byte(7) << 24;
            c += Byte(8) | Byte(9) << 8 | Byte(10) << 16 | Byte(11) << 24;
            c ^= b; c -= Rot(b, 14); a ^= c; a -= Rot(c, 11); b ^= a; b -= Rot(a, 25); c ^= b; c -= Rot(b, 16);
            a ^= c; a -= Rot(c, 4); b ^= a; b -= Rot(a, 14); c ^= b; c -= Rot(b, 24);
            return c;
        }

        public static int CallHash(string call) => (int)(HashLittle(Encoding.ASCII.GetBytes(call.Trim().ToUpperInvariant()), 146) & 32767);

        private static readonly ConcurrentDictionary<int, string> Heard = new();
        /// <summary>Remembers a callsign heard in a type 1 (or type 2) message so that a later type 3 message can name it.</summary>
        public static void Remember(string call) { if (!string.IsNullOrWhiteSpace(call)) Heard[CallHash(call)] = call.Trim().ToUpperInvariant(); }
        public static string? Lookup(int hash) => Heard.TryGetValue(hash, out var c) ? c : null;
        public static void Forget() => Heard.Clear();

        /// <summary>Reads 50 bits as a type 3 message: the six character locator, the 15 bit hash of the callsign and the power; false if it is not one.</summary>
        public static bool Unpack(ulong bits50, out string grid6, out int hash, out int powerDbm)
        {
            grid6 = ""; hash = 0; powerDbm = 0;
            var m = (int)(bits50 & 0x3FFFFF); var n = bits50 >> 22; var field = (m & 127) - 64;
            if (field >= 0 || n >= 262177560UL) return false;
            powerDbm = -(field + 1); if (!WsprCodec.ValidPower(powerDbm)) return false;
            hash = m >> 7;
            var c = new int[6];
            c[5] = (int)(n % 27); n /= 27; c[4] = (int)(n % 27); n /= 27; c[3] = (int)(n % 27); n /= 27;
            c[2] = (int)(n % 10); n /= 10; c[1] = (int)(n % 36); n /= 36; c[0] = (int)n;
            if (c[0] > 35 || c[3] > 23 || c[4] > 23 || c[5] > 17) return false;                 // rotated: sub-square letters A-X, then the first locator letter A-R
            char Ch(int v) => v <= 9 ? (char)('0' + v) : (char)('A' + v - 10);
            if (c[0] < 10 || c[0] > 27 || c[1] > 9) return false;
            grid6 = new string(new[] { (char)('A' + c[5]), (char)('A' + c[0] - 10), Ch(c[1]), Ch(c[2]), (char)('A' + c[3]), (char)('A' + c[4]) });
            return true;
        }

        /// <summary>The 50 bits of a type 3 message (for tests and for a transmitter); null if the locator or power do not fit.</summary>
        public static ulong? Pack(string call, string grid6, int powerDbm)
        {
            grid6 = grid6.Trim().ToUpperInvariant();
            if (grid6.Length != 6 || grid6[0] < 'A' || grid6[0] > 'R' || grid6[1] < 'A' || grid6[1] > 'R' || !char.IsDigit(grid6[2]) || !char.IsDigit(grid6[3]) || grid6[4] < 'A' || grid6[4] > 'X' || grid6[5] < 'A' || grid6[5] > 'X') return null;
            if (!WsprCodec.ValidPower(powerDbm)) return null;
            int V(char ch) => ch <= '9' ? ch - '0' : ch - 'A' + 10;
            ulong n = (ulong)V(grid6[1]); n = n * 36 + (ulong)V(grid6[2]); n = n * 10 + (ulong)V(grid6[3]);
            n = n * 27 + (ulong)(grid6[4] - 'A'); n = n * 27 + (ulong)(grid6[5] - 'A'); n = n * 27 + (ulong)(grid6[0] - 'A');
            return (n << 22) | (ulong)((CallHash(call) << 7) | (63 - powerDbm));
        }
    }
}
