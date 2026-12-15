using System;
using System.Collections.Generic;
using System.Text;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// M17 channel coding, receive side, written from the public M17 protocol specification (https://spec.m17project.org, GNU Free Documentation License): randomizer, interleaver (quadratic permutation
    /// polynomial), puncturing, the K=5 convolutional code (the same one YSF and NXDN use), Golay (24,12) of the LICH, CRC-16 and the base-40 callsign addresses.
    /// </summary>
    public static class M17Fec
    {
        public const ushort SyncLsf = 0x55F7, SyncStream = 0xFF5D, SyncPacket = 0x75FF, SyncBert = 0xDF55, EndOfTransmission = 0x555D;

        private static readonly byte[] Randomizer =
        {
            0xD6, 0xB5, 0xE2, 0x30, 0x82, 0xFF, 0x84, 0x62, 0xBA, 0x4E, 0x96, 0x90, 0xD8, 0x98, 0xDD, 0x5D, 0x0C, 0xC8, 0x52, 0x43, 0x91, 0x1D, 0xF8, 0x6E,
            0x68, 0x2F, 0x35, 0xDA, 0x14, 0xEA, 0xCD, 0x76, 0x19, 0x8D, 0xD5, 0x80, 0xD1, 0x33, 0x87, 0x13, 0x57, 0x18, 0x2D, 0x29, 0x78, 0xC3
        };

        /// <summary>The 368 payload bits XORed with the pseudo-random sequence (the same operation randomizes and de-randomizes).</summary>
        public static void Randomize(byte[] bits368) { for (var i = 0; i < 368; i++) bits368[i] ^= (byte)((Randomizer[(i >> 3) % 46] >> (7 - (i & 7))) & 1); }

        /// <summary>Interleaver: bit i of the code word is sent at position (45 i + 92 i^2) mod 368.</summary>
        public static int Qpp(int i) => (45 * i + 92 * i * i) % 368;
        public static byte[] Interleave(byte[] type3) { var o = new byte[368]; for (var i = 0; i < 368; i++) o[Qpp(i)] = type3[i]; return o; }
        public static byte[] Deinterleave(byte[] type4) { var o = new byte[368]; for (var i = 0; i < 368; i++) o[i] = type4[Qpp(i)]; return o; }

        // puncture patterns (1 = bit is sent)
        public static readonly byte[] P1 = { 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0, 1, 1 };
        public static readonly byte[] P2 = { 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0 };

        public static byte[] Puncture(byte[] coded, byte[] pattern) { var o = new List<byte>(); for (var i = 0; i < coded.Length; i++) if (pattern[i % pattern.Length] != 0) o.Add(coded[i]); return o.ToArray(); }

        /// <summary>Puts erasures (value 2) where the puncturer removed bits, giving the full-length coded sequence for the Viterbi decoder.</summary>
        public static byte[] Depuncture(byte[] received, byte[] pattern, int fullLength)
        {
            var o = new byte[fullLength]; var k = 0;
            for (var i = 0; i < fullLength; i++) o[i] = pattern[i % pattern.Length] != 0 ? (k < received.Length ? received[k++] : (byte)2) : (byte)2;
            return o;
        }

        /// <summary>Hard decision Viterbi decoder for the K=5 code (g1 = 1 + D^3 + D^4, g2 = 1 + D + D^2 + D^4); coded values 0, 1 or 2 (erased, not counted). Starts and ends in state 0.</summary>
        public static byte[] ConvDecode(byte[] coded, out int cost)
        {
            var n = coded.Length / 2; const int inf = 1 << 20;
            var pm = new int[16]; for (var s = 1; s < 16; s++) pm[s] = inf;
            var back = new byte[n, 16]; var inb = new byte[n, 16];
            for (var k = 0; k < n; k++)
            {
                var np = new int[16]; Array.Fill(np, inf); int c0 = coded[2 * k], c1 = coded[2 * k + 1];
                for (var s = 0; s < 16; s++)
                {
                    if (pm[s] >= inf) continue;
                    int d1 = (s >> 3) & 1, d2 = (s >> 2) & 1, d3 = (s >> 1) & 1, d4 = s & 1;
                    for (var d = 0; d < 2; d++)
                    {
                        var g1 = d ^ d3 ^ d4; var g2 = d ^ d1 ^ d2 ^ d4;
                        var c = pm[s] + (c0 != 2 && g1 != c0 ? 1 : 0) + (c1 != 2 && g2 != c1 ? 1 : 0); var ns = (d << 3) | (s >> 1);
                        if (c < np[ns]) { np[ns] = c; back[k, ns] = (byte)s; inb[k, ns] = (byte)d; }
                    }
                }
                pm = np;
            }
            cost = pm[0]; var o = new byte[n]; var st = 0;
            for (var k = n - 1; k >= 0; k--) { o[k] = inb[k, st]; st = back[k, st]; }
            return o;
        }

        /// <summary>CRC-16 with the polynomial 0x5935, initial value 0xFFFF, most significant bit first, not reflected; a block followed by its own CRC gives 0.</summary>
        public static int Crc16(byte[] b, int len)
        {
            var crc = 0xFFFF;
            for (var i = 0; i < len; i++) { crc ^= b[i] << 8; for (var k = 0; k < 8; k++) crc = (crc & 0x8000) != 0 ? ((crc << 1) ^ 0x5935) & 0xFFFF : (crc << 1) & 0xFFFF; }
            return crc;
        }

        private const string Alphabet = " ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-/.";

        /// <summary>A 6-byte address as text: base-40 callsigns, BROADCAST, or a hexadecimal special address.</summary>
        public static string Address(byte[] b, int at)
        {
            ulong a = 0; for (var i = 0; i < 6; i++) a = (a << 8) | b[at + i];
            if (a == 0xFFFFFFFFFFFFUL) return "BROADCAST";
            if (a == 0) return "";
            if (a >= 0xEE6B28000000UL) return "#" + a.ToString("X12");
            var sb = new StringBuilder(); while (a != 0) { sb.Append(Alphabet[(int)(a % 40)]); a /= 40; }
            return sb.ToString();
        }

        public static byte[] EncodeAddress(string callsign)
        {
            ulong a = 0; var s = callsign.Length > 9 ? callsign[..9] : callsign;
            for (var i = s.Length - 1; i >= 0; i--) { var v = Alphabet.IndexOf(char.ToUpperInvariant(s[i])); a = a * 40 + (ulong)(v < 0 ? 0 : v); }
            var r = new byte[6]; for (var i = 5; i >= 0; i--) { r[i] = (byte)a; a >>= 8; }
            return r;
        }

        /// <summary>Builds a whole 368 bit payload (test and synthetic signals): LSF with CRC.</summary>
        public static byte[] EncodeLsf(byte[] lsf30)
        {
            var bits = new byte[244]; for (var i = 0; i < 240; i++) bits[i] = (byte)((lsf30[i >> 3] >> (7 - (i & 7))) & 1);
            var coded = YsfFec.ConvEncode(bits);                                  // 488 bits
            var t3 = Puncture(coded, P1); var t4 = Interleave(t3); Randomize(t4); return t4;
        }

        public static byte[] EncodeStream(byte[] lsf30, int lichCnt, int frameNumber, byte[] stream16)
        {
            var lich = new byte[48];
            for (var i = 0; i < 40; i++) lich[i] = (byte)((lsf30[(lichCnt * 40 + i) >> 3] >> (7 - ((lichCnt * 40 + i) & 7))) & 1);
            for (var i = 0; i < 3; i++) lich[40 + i] = (byte)((lichCnt >> (2 - i)) & 1);
            var t3 = new List<byte>();
            for (var w = 0; w < 4; w++) { var d = 0; for (var i = 0; i < 12; i++) d = (d << 1) | lich[12 * w + i]; var g = YsfFec.GolayEncode24(d); for (var i = 23; i >= 0; i--) t3.Add((byte)((g >> i) & 1)); }
            var data = new byte[148];
            for (var i = 0; i < 16; i++) data[i] = (byte)((frameNumber >> (15 - i)) & 1);
            for (var i = 0; i < 128; i++) data[16 + i] = (byte)((stream16[i >> 3] >> (7 - (i & 7))) & 1);
            t3.AddRange(Puncture(YsfFec.ConvEncode(data), P2));
            var t4 = Interleave(t3.ToArray()); Randomize(t4); return t4;
        }
    }

    /// <summary>The link setup data of an M17 transmission.</summary>
    public sealed class M17Lsf
    {
        public string Destination = "", Source = ""; public int Type, Can; public bool Stream, Signed; public int DataType, EncryptionType, EncryptionSubtype; public byte[] Meta = Array.Empty<byte>();
        public bool VoiceCodec2 => Stream && DataType == 2 && EncryptionType == 0;
        public string DataTypeName => DataType switch { 1 => "data", 2 => "voice", 3 => "voice+data", _ => "reserved" };
        public string EncryptionName => EncryptionType switch { 0 => "none", 1 => "scrambler", 2 => "AES", _ => "other" };
        public override string ToString() => $"{Source} -> {Destination} ({(Stream ? "stream" : "packet")}, {DataTypeName}, CAN {Can}" + (EncryptionType != 0 ? ", ENCRYPTED " + EncryptionName : "") + ")";
        public static M17Lsf Parse(byte[] b)
        {
            var type = (b[12] << 8) | b[13];
            return new M17Lsf
            {
                Destination = M17Fec.Address(b, 0), Source = M17Fec.Address(b, 6), Type = type, Stream = (type & 1) != 0, DataType = (type >> 1) & 3, EncryptionType = (type >> 3) & 3, EncryptionSubtype = (type >> 5) & 3,
                Can = ((type >> 7) & 0xF), Signed = (type & 0x800) != 0, Meta = b[14..28]
            };
        }
    }

    public sealed class M17Voice { public short[] Pcm = Array.Empty<short>(); public byte[] Stream = Array.Empty<byte>(); public int FrameNumber, Errors; public bool Last; }

    /// <summary>
    /// M17 receiver (4FSK, 4800 baud, 40 ms frames of 8 sync symbols + 184 payload symbols): finds the sync words of the link setup, stream, packet and BERT frames, decodes the link setup frame
    /// (with CRC) or rebuilds it from the LICH of the stream frames for late entry, and decodes the Codec 2 voice of the stream frames. Feed it the symbol levels of <see cref="FourFskDemodulator"/>.
    /// </summary>
    public sealed class M17Receiver
    {
        public event Action<M17Lsf>? LsfReceived;
        public event Action<M17Voice>? VoiceReceived;
        public event Action? TransmissionEnded;
        /// <summary>Frames that passed a check (an LSF with a good CRC, a stream frame whose LICH and convolutional code are consistent).</summary>
        public long Frames { get; private set; }
        /// <summary>Sync words seen, false alarms on noise included (a 16-bit sync with one tolerated error matches random symbols about three times in a thousand).</summary>
        public long SyncHits { get; private set; }
        public long LsfFrames { get; private set; }
        public long StreamFrames { get; private set; }
        public M17Lsf? Lsf { get; private set; }
        /// <summary>Frames whose convolutional decoder had to correct more than this many bits are not played.</summary>
        public int MaxCost { get; set; } = 30;

        private readonly List<float> _lv = new(); private readonly Codec2Decoder _codec = new();
        private byte[] _lsfBytes = new byte[30]; private int _lichMask; private bool _haveLsf; private int _lastFn = -1; private bool _inCall;
        private static readonly int[][] Syncs = { Dibits(M17Fec.SyncLsf), Dibits(M17Fec.SyncStream), Dibits(M17Fec.SyncPacket), Dibits(M17Fec.SyncBert) };
        private static int[] Dibits(ushort w) { var d = new int[8]; for (var i = 0; i < 8; i++) d[i] = (w >> (14 - 2 * i)) & 3; return d; }

        private int Dibit(int at, int pol) => FourFskDemodulator.Dibit(pol == 1 ? -_lv[at] : _lv[at]);

        public void Process(IReadOnlyList<float> levels)
        {
            for (var i = 0; i < levels.Count; i++) _lv.Add(levels[i]);
            var s = 0;
            while (s + 192 <= _lv.Count)
            {
                var kind = -1; var pol = 0;
                for (var p = 0; p < 2 && kind < 0; p++)
                    for (var t = 0; t < 4 && kind < 0; t++)
                    {
                        var e = 0; for (var j = 0; j < 8 && e <= 1; j++) if (Dibit(s + j, p) != Syncs[t][j]) e++;
                        if (e <= 1) { kind = t; pol = p; }
                    }
                if (kind < 0) { s++; continue; }
                var bits = new byte[368]; for (var i = 0; i < 184; i++) { var d = Dibit(s + 8 + i, pol); bits[2 * i] = (byte)(d >> 1); bits[2 * i + 1] = (byte)(d & 1); }
                SyncHits++;
                // a sync word alone proves nothing: only a frame that passes its own checks is counted and skipped; a false alarm costs one symbol, so a real frame
                // that begins inside it is not lost
                var ok = kind == 0 ? OnLsf(bits) : kind == 1 && OnStream(bits);
                if (ok) { Frames++; s += 192; } else s++;
            }
            // end of transmission marker: let the receiver forget the call after a long time without frames
            if (s > 0) _lv.RemoveRange(0, Math.Min(s, _lv.Count));
            if (_lv.Count > 20000) _lv.RemoveRange(0, _lv.Count - 400);
        }

        private bool OnLsf(byte[] type4)
        {
            M17Fec.Randomize(type4); var t3 = M17Fec.Deinterleave(type4);
            var dec = M17Fec.ConvDecode(M17Fec.Depuncture(t3, M17Fec.P1, 488), out _);
            var by = new byte[30]; for (var i = 0; i < 240; i++) by[i >> 3] |= (byte)(dec[i] << (7 - (i & 7)));
            if (M17Fec.Crc16(by, 30) != 0) return false;
            LsfFrames++; SetLsf(by); return true;
        }

        private void SetLsf(byte[] by)
        {
            _lsfBytes = by; _haveLsf = true; _lichMask = 0x3F; _lastFn = -1; _inCall = true;
            Lsf = M17Lsf.Parse(by); LsfReceived?.Invoke(Lsf);
        }

        private bool OnStream(byte[] type4)
        {
            M17Fec.Randomize(type4); var t3 = M17Fec.Deinterleave(type4);
            // LICH: four Golay words
            var lich = new byte[48]; var lichOk = true;
            for (var w = 0; w < 4; w++)
            {
                var word = 0; for (var i = 0; i < 24; i++) word = (word << 1) | t3[24 * w + i];
                var d = YsfFec.GolayDecode24(word); if (d < 0) { lichOk = false; break; }
                for (var i = 0; i < 12; i++) lich[12 * w + i] = (byte)((d >> (11 - i)) & 1);
            }
            var lichCnt = lichOk ? (lich[40] << 2) | (lich[41] << 1) | lich[42] : 0;
            // stream data (decoded first: its cost, with the LICH, tells a real frame from a false sync on noise)
            var coded = M17Fec.Depuncture(t3[96..], M17Fec.P2, 296);
            var dec = M17Fec.ConvDecode(coded, out var cost);
            if (!lichOk || lichCnt >= 6 || cost > MaxCost) return false;
            if (!_inCall && cost > MaxCost / 2) return false;          // outside a call only a clean frame is believed: noise rarely gives one (late entry just waits for a clean LICH)
            if (!_haveLsfComplete())
            {
                var cnt = lichCnt;
                if (cnt < 6)
                {
                    for (var i = 0; i < 40; i++) { var bit = cnt * 40 + i; _lsfBytes[bit >> 3] = (byte)((_lsfBytes[bit >> 3] & ~(1 << (7 - (bit & 7)))) | (lich[i] << (7 - (bit & 7)))); }
                    _lichMask |= 1 << cnt;
                    if (_lichMask == 0x3F && M17Fec.Crc16(_lsfBytes, 30) == 0) { _haveLsf = true; SetLsfFromLich(); }
                    else if (_lichMask == 0x3F) _lichMask = 0;                       // CRC failed: collect the chunks again
                }
            }
            var fn = 0; for (var i = 0; i < 16; i++) fn = (fn << 1) | dec[i];
            var stream = new byte[16]; for (var i = 0; i < 128; i++) stream[i >> 3] |= (byte)(dec[16 + i] << (7 - (i & 7)));
            StreamFrames++;
            var last = (fn & 0x8000) != 0;
            if (_haveLsf && Lsf != null && Lsf.VoiceCodec2 && cost <= MaxCost)
            {
                var pcm = new short[320];
                Array.Copy(_codec.Decode(stream.AsSpan(0, 8)), 0, pcm, 0, 160);
                Array.Copy(_codec.Decode(stream.AsSpan(8, 8)), 0, pcm, 160, 160);
                VoiceReceived?.Invoke(new M17Voice { Pcm = pcm, Stream = stream, FrameNumber = fn & 0x7FFF, Errors = cost, Last = last });
            }
            if (last && _inCall) { _inCall = false; _haveLsf = false; _lichMask = 0; TransmissionEnded?.Invoke(); }
            return true;
        }

        private bool _haveLsfComplete() => _haveLsf;
        private void SetLsfFromLich() { Lsf = M17Lsf.Parse(_lsfBytes); _inCall = true; LsfReceived?.Invoke(Lsf); }
    }
}
