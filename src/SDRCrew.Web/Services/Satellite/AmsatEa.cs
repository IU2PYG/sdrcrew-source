using System;
using System.Collections.Generic;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// AMSAT-EA "GENESIS" family telemetry (HADES-R, HADES-ICM, GENESIS-M, MARIA-G, UNNE-1 at 200 bit/s; HADES-SA and HADES-L at 200 and 800 bit/s),
    /// written from AMSAT-EA's published transmission description and reference sources (CC BY 4.0, credit AMSAT-EA).
    /// Frame: 0xAA training, sync 0xBF35, (800 bit/s family: one size byte), then type/address byte, data, CRC-16. Self-synchronising scrambler
    /// (x^17 + x^12 + 1) on the bytes after the type byte, seven most significant bits of each byte only; CRC-CCITT-FALSE over everything before it as sent (scrambled bytes, checked against AMSAT-EA's reference packets).
    /// </summary>
    public static class AmsatEa
    {
        // bytes after the sync word, type/address byte and CRC included, for the 200 bit/s family (index = packet type)
        private static readonly int[] Len200 = { 0, 31, 17, 29, 35, 27, 135, 101, 31, 123, 17, 9, 64, 0, 38, 41 };
        // the same for HADES-SA / HADES-L (size byte tells the same thing, the table is a cross-check)
        private static readonly int[] LenSa = { 2, 31, 17, 41, 35, 27, 135, 45, 31, 123, 251, 37, 64, 249, 38, 73 };

        public static readonly string[] TypeNames =
        {
            "?", "power", "temperatures", "status", "power ranges", "temperature ranges", "sun vector", "sensors", "antenna", "INA/inertial",
            "SSDV / payload", "codec2 / payload", "ephemeris", "PN9 test", "time series", "BBS"
        };

        public sealed record Frame(int Type, int Address, byte[] Body, bool HasSizeByte, bool Inverted)
        {
            public string TypeName => Type < TypeNames.Length ? TypeNames[Type] : "?";
            public string Satellite => Address switch { 2 => "HADES-ICM", 3 => "HADES-SA / HADES-L", 0xB => "MARIA-G", 0xC => "UNNE-1", 0xD => "HADES-R", 9 => "GENESIS-M", _ => "address " + Address.ToString("X") };
            public override string ToString() => $"{Satellite} type {Type} ({TypeName}), {Body.Length} bytes: {Convert.ToHexString(Body)}";
        }

        /// <summary>Descrambles in place the bytes [from, to) of <paramref name="d"/>: only the 7 MSBs of each byte are scrambled, the register restarts per packet.</summary>
        public static void Descramble(byte[] d, int from, int to)
        {
            uint lfsr = 0x2C350000;
            for (var i = from; i < to; i++)
            {
                for (var b = 7; b > 0; b--)
                {
                    var inBit = (uint)(d[i] >> b) & 1;
                    var outBit = (inBit ^ (lfsr >> 16) ^ (lfsr >> 11)) & 1;
                    if (outBit != 0) d[i] |= (byte)(1 << b); else d[i] &= (byte)~(1 << b);
                    lfsr = ((lfsr << 1) | inBit) & 0x1FFFF;
                }
            }
        }

        public static void Scramble(byte[] d, int from, int to)
        {
            uint lfsr = 0x2C350000;
            for (var i = from; i < to; i++)
                for (var b = 7; b > 0; b--)
                {
                    var inBit = (uint)(d[i] >> b) & 1;
                    var outBit = (inBit ^ (lfsr >> 16) ^ (lfsr >> 11)) & 1;
                    if (outBit != 0) d[i] |= (byte)(1 << b); else d[i] &= (byte)~(1 << b);
                    lfsr = ((lfsr << 1) | outBit) & 0x1FFFF;
                }
        }

        /// <summary>One line for a person: the satellite, the packet type and, for the housekeeping packets, the on-board clock (32 bit, little endian, right after the type byte) and uptime.</summary>
        public static string Describe(Frame f)
        {
            var b = f.Body; var sb = new System.Text.StringBuilder("AMSAT-EA ").Append(f.Satellite).Append(" · ").Append(f.TypeName).Append(" (tipo ").Append(f.Type).Append(") · ").Append(b.Length).Append(" B");
            if (f.Type is >= 1 and <= 5 && b.Length >= 9) sb.Append(" · orologio di bordo ").Append(BitConverter.ToUInt32(b, 1)).Append(" s");
            if (f.Type == 3 && b.Length >= 13) sb.Append(", acceso da ").Append(BitConverter.ToUInt32(b, 5)).Append(" s");
            sb.Append(" · ").Append(Convert.ToHexString(b, 0, Math.Min(24, b.Length))); if (b.Length > 24) sb.Append('…');
            return sb.ToString();
        }

        public static ushort Crc(ReadOnlySpan<byte> d) => SatBits.Crc16(d, 0x1021, 0xFFFF, false, 0);

        /// <summary>Length of the packet (type byte to CRC included) for a packet type, or 0.</summary>
        public static int ExpectedLength(int type, bool sizeByte) => type is < 0 or > 15 ? 0 : sizeByte ? LenSa[type] : Len200[type];

        // UNNE-1 table from AMSAT-EA's UNNE-1B decoder source (index = packet type); differs from the HADES-R one at types 7, 13, 15
        private static readonly int[] LenUnne = { 12, 31, 17, 29, 35, 27, 135, 45, 31, 123, 17, 9, 64, 47, 38, 37 };
        private static bool TryUnne(Func<int, int> get, int o, int type, out int len)
        {
            len = LenUnne[type]; var buf = new byte[len];
            for (var i = 0; i < len; i++) { var v = get(o + i); if (v < 0) return true; buf[i] = (byte)v; }      // not enough bits yet: keep the length, the caller waits
            var crc = Crc(buf.AsSpan(0, len - 2));
            return buf[len - 2] == (byte)(crc >> 8) && buf[len - 1] == (byte)crc;                               // otherwise the HADES-R length is tried
        }

        /// <summary>
        /// Tries to read one packet from the bits that follow a sync word (<paramref name="get"/> returns the byte at an offset, or -1 when there are not enough bits yet).
        /// Returns: 1 = frame found, 0 = not a frame, -1 = need more bits.
        /// </summary>
        public static int TryRead(Func<int, int> get, bool inverted, out Frame? frame, out int consumed)
        {
            frame = null; consumed = 0; var needMore = false;
            foreach (var sizeByte in new[] { false, true })
            {
                var o = sizeByte ? 1 : 0;
                var first = get(o); if (first < 0) { needMore = true; continue; }
                var type = first >> 4; var addr = first & 15;
                var len = ExpectedLength(type, sizeByte);
                if (!sizeByte && addr == 0xC && type is 7 or 13 or 15 && TryUnne(get, o, type, out var ul)) len = ul;   // UNNE-1 / UNNE-1B: three types have their own lengths
                if (sizeByte)
                {
                    var size = get(0); if (size < 0) { needMore = true; continue; }
                    if (size != len && size != len - 1 && size != len + 1) { /* tolerate: the size byte is the authority only when it is plausible */ if (size < 4 || size > 255) continue; len = size; }
                }
                if (len < 4) continue;
                var buf = new byte[len]; var ok = true;
                for (var i = 0; i < len; i++) { var v = get(o + i); if (v < 0) { ok = false; break; } buf[i] = (byte)v; }
                if (!ok) { needMore = true; continue; }
                var crc = Crc(buf.AsSpan(0, len - 2));          // the CRC is computed over the packet as sent, scrambled bytes included
                if (buf[len - 2] == (byte)(crc >> 8) && buf[len - 1] == (byte)crc)
                {
                    Descramble(buf, 1, len - 2);
                    frame = new Frame(type, addr, buf, sizeByte, inverted); consumed = o + len; return 1;
                }
            }
            return needMore ? -1 : 0;
        }
    }

    /// <summary>Bit stream in, AMSAT-EA packets out (see <see cref="AmsatEa"/>). Looks for the 0xBF35 sync word in either polarity.</summary>
    public sealed class AmsatEaFramer
    {
        private const ulong Sync = 0xBF35;
        private readonly List<bool> _bits = new(); private int _scan;
        public Action<AmsatEa.Frame>? OnFrame; public Action<byte[], bool>? OnSyncDebug; public int Frames, SyncHits;

        public void PushBit(bool bit)
        {
            _bits.Add(bit);
            while (_scan + 16 <= _bits.Count)
            {
                ulong w = 0; for (var k = 0; k < 16; k++) w = (w << 1) | (_bits[_scan + k] ? 1UL : 0UL);
                var e0 = System.Numerics.BitOperations.PopCount(w ^ Sync); var e1 = System.Numerics.BitOperations.PopCount((~w & 0xFFFF) ^ Sync);
                if (e0 > 1 && e1 > 1) { _scan++; continue; }
                var inv = e1 < e0; var start = _scan + 16; var count = _bits.Count;
                int Get(int byteOffset)
                {
                    var p = start + byteOffset * 8; if (p + 8 > count) return -1;
                    var v = 0; for (var i = 0; i < 8; i++) v = (v << 1) | ((_bits[p + i] ^ inv) ? 1 : 0);
                    return v;
                }
                var r = AmsatEa.TryRead(Get, inv, out var frame, out var consumed);
                if (r < 0) break;                                   // wait for the rest of the packet
                SyncHits++;
                if (OnSyncDebug != null) { var dbg = new byte[40]; for (var i = 0; i < 40; i++) dbg[i] = (byte)Math.Max(0, Get(i)); OnSyncDebug(dbg, inv); }
                if (r > 0) { Frames++; OnFrame?.Invoke(frame!); _scan = start + consumed * 8; }
                else _scan++;
            }
            if (_scan > 8192 && _bits.Count > 16384) { _bits.RemoveRange(0, _scan); _scan = 0; }
        }

        /// <summary>End of the input: packets still waiting for their last bits are given up.</summary>
        public void Finish() { for (var i = 0; i < 2200; i++) PushBit(false); }
    }

    /// <summary>Receiver audio (FM discriminator output) at any rate → AMSAT-EA packets, at 200 or 800 bit/s.</summary>
    public sealed class AmsatEaReceiver
    {
        private readonly FskSymbolClock _clock; private readonly AmsatEaFramer _framer = new();
        public Action<AmsatEa.Frame>? OnFrame { get => _framer.OnFrame; set => _framer.OnFrame = value; }
        public Action<byte[], bool>? OnSyncDebug { get => _framer.OnSyncDebug; set => _framer.OnSyncDebug = value; }
        public int Frames => _framer.Frames; public int SyncHits => _framer.SyncHits;
        public AmsatEaReceiver(double sampleRate, double baud, double cutoffRatio = 0.75, double kp = 0.02, double ki = 0.0002)
        {
            _clock = new FskSymbolClock(sampleRate, baud, cutoffRatio) { Kp = kp, Ki = ki };
            _clock.OnSymbol = s => _framer.PushBit(s > 0);
        }
        public void Process(ReadOnlySpan<float> audio) => _clock.Push(audio);
        public void Finish() => _framer.Finish();
    }
}
