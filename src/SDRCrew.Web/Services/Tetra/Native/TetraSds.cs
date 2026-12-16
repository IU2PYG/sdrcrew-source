using System;
using System.Collections.Generic;
using System.Text;

namespace SDRCrew.Web.Services.Tetra.Native
{
    /// <summary>A short data message (SDS) or status received on the downlink. <see cref="Text"/> is null when the message is not a readable text (position reports, data, encrypted).</summary>
    public sealed record TetraSdsData(long CallingSsi, long AddressedSsi, string Kind, int ProtocolId, string? Text, int MessageReference, bool Encrypted, byte[] UserData, TetraPosition? Position = null);

    /// <summary>
    /// A position sent by a radio in a short location report of the Location Information Protocol (ETSI TS 100 392-18-1 clause 6.2.1). Speed and heading are null when the radio did not know them.
    /// <see cref="Accuracy"/> is the radio's own statement of how far off the position may be ("&lt; 20 m", "not known"...). <see cref="TimeElapsed"/> is how old the fix was when it was sent: 0 under 5 s, 1 under 5 min, 2 under 30 min, 3 unknown.
    /// </summary>
    public sealed record TetraPosition(double Latitude, double Longitude, double? SpeedKmh, double? HeadingDegrees, string Accuracy, int TimeElapsed);

    /// <summary>
    /// CMCE short data service messages (EN 300 392-2 clause 14.7.1.10 D-SDS-DATA, 14.7.1.11 D-STATUS) and the SDS-TL text protocols on top of them (clause 29.5.2 simple text messaging,
    /// 29.5.3 text messaging with SDS-TL, text coding schemes 29.5.4.1, GSM 7-bit alphabet 29.5.4.3).
    /// </summary>
    public static class TetraSds
    {
        private sealed class Bits
        {
            private readonly byte[] _b; public int Pos; public Bits(byte[] b, int pos = 0) { _b = b; Pos = pos; }
            public int Left => _b.Length - Pos;
            public int Get(int n) { var v = 0; for (var i = 0; i < n; i++) v = (v << 1) | _b[Pos++]; return v; }
            public long GetL(int n) { long v = 0; for (var i = 0; i < n; i++) v = (v << 1) | _b[Pos++]; return v; }
            public byte[] Rest() { var r = new byte[_b.Length - Pos]; Array.Copy(_b, Pos, r, 0, r.Length); Pos = _b.Length; return r; }
            public byte[] Take(int n) { var r = new byte[n]; Array.Copy(_b, Pos, r, 0, n); Pos += n; return r; }
        }

        /// <summary>
        /// Reads a CMCE PDU (after the MLE protocol discriminator): D-SDS-DATA or D-STATUS. <paramref name="addressedSsi"/> is the address of the MAC PDU that carried it.
        /// Returns null for any other PDU or when the message is cut short.
        /// </summary>
        public static TetraSdsData? ParseCmce(byte[] cmce, long addressedSsi, bool encrypted = false)
        {
            try
            {
                var r = new Bits(cmce);
                var type = r.Get(5);
                if (type == 15) return ParseSdsData(r, addressedSsi, encrypted);
                if (type == 8) return ParseStatus(r, addressedSsi, encrypted);
                return null;
            }
            catch (IndexOutOfRangeException) { return null; }
        }

        private static long CallingParty(Bits r)
        {
            var cpti = r.Get(2); long ssi = 0;
            if (cpti == 0) ssi = r.Get(8);                          // short number address
            else if (cpti == 1) ssi = r.GetL(24);                    // SSI
            else if (cpti == 2) { ssi = r.GetL(24); r.GetL(24); }    // SSI + extension
            return ssi;
        }

        private static TetraSdsData ParseStatus(Bits r, long addressed, bool enc)
        {
            var calling = CallingParty(r); var status = r.Get(16);
            return new TetraSdsData(calling, addressed, "status", -1, enc ? null : "status 0x" + status.ToString("X4"), -1, enc, Array.Empty<byte>());
        }

        private static TetraSdsData ParseSdsData(Bits r, long addressed, bool enc)
        {
            var calling = CallingParty(r);
            var sdti = r.Get(2); byte[] data;
            if (sdti == 0) data = r.Take(16); else if (sdti == 1) data = r.Take(32); else if (sdti == 2) data = r.Take(64);
            else { var len = r.Get(11); data = r.Take(Math.Min(len, r.Left)); }
            if (enc) return new TetraSdsData(calling, addressed, "sds", -1, null, -1, true, data);
            return DecodeUserData(calling, addressed, data, sdti);
        }

        private static TetraSdsData DecodeUserData(long calling, long addressed, byte[] data, int sdti)
        {
            if (sdti != 3 || data.Length < 8) return new TetraSdsData(calling, addressed, "sds-data" + (sdti + 1), -1, null, -1, false, data);
            var r = new Bits(data); var pid = r.Get(8);
            try
            {
                switch (pid)
                {
                    case 0x02: case 0x09:                       // simple (immediate) text messaging: reserved bit, coding scheme, text
                        r.Get(1); return Text(calling, addressed, pid, -1, r);
                    case 0x82: case 0x89:                       // text messaging / immediate text messaging with SDS-TL
                    {
                        var msgType = r.Get(4);
                        if (msgType != 0) return new TetraSdsData(calling, addressed, "sds-tl-report", pid, null, -1, false, data);
                        r.Get(2); r.Get(1); var storage = r.Get(1); var reference = r.Get(8);
                        if (storage == 1) return new TetraSdsData(calling, addressed, "sds-tl-forwarded", pid, null, reference, false, data);
                        var tsUsed = r.Get(1) == 1;
                        return Text(calling, addressed, pid, reference, r, tsUsed);
                    }
                    case 0x0A: return Location(calling, addressed, pid, -1, r, data);
                    case 0x8A:                                  // the same with an SDS-TL transfer header in front
                    {
                        var msgType = r.Get(4);
                        if (msgType != 0) return new TetraSdsData(calling, addressed, "sds-tl-report", pid, null, -1, false, data);
                        r.Get(2); r.Get(1); var storage = r.Get(1); var reference = r.Get(8);
                        if (storage == 1) return new TetraSdsData(calling, addressed, "sds-tl-forwarded", pid, null, reference, false, data);
                        return Location(calling, addressed, pid, reference, r, data);
                    }
                    default: return new TetraSdsData(calling, addressed, "sds-pid-" + pid.ToString("X2"), pid, null, -1, false, data);
                }
            }
            catch (IndexOutOfRangeException) { return new TetraSdsData(calling, addressed, "sds-cut", pid, null, -1, false, data); }
        }

        private static long SignExtend(long value, int bits) => (value & (1L << (bits - 1))) != 0 ? value - (1L << bits) : value;

        private static readonly string[] PositionErrors = { "< 2 m", "< 20 m", "< 200 m", "< 2 km", "< 20 km", "≤ 200 km", "> 200 km", "" };

        /// <summary>Speed of the Horizontal velocity element: 0..28 km/h in steps of 1, then 16 * 1.038^(K-13) km/h; 127 = not known (clause 6.3.17).</summary>
        public static double? SpeedFromCode(int k) => k == 127 ? null : k <= 28 ? k : k == 126 ? 1043.0 : 16 * Math.Pow(1.038, k - 13);

        // The short location report (clause 6.2.1): PDU type 2 bits (0), time elapsed 2, longitude 25, latitude 24, position error 3, horizontal velocity 7, direction of travel 4,
        // type of additional data 1 (then the reason for sending or user data, 8 bits, not used here). Longitude and latitude are two's complement in steps of 360/2^25 and 180/2^24 degrees.
        // Other PDU types (the long report with its shapes) are left as an unread location message.
        private static TetraSdsData Location(long calling, long addressed, int pid, int reference, Bits r, byte[] data)
        {
            if (r.Left < 2) return new TetraSdsData(calling, addressed, "location", pid, null, reference, false, data);
            var pduType = r.Get(2);
            if (pduType == 1) return LongMessage(calling, addressed, pid, reference, r, data);   // the long location messages (clause 6.2.2 and following)
            if (pduType != 0 || r.Left < 2 + 25 + 24 + 3 + 7 + 4 + 1) return new TetraSdsData(calling, addressed, "location", pid, null, reference, false, data);
            var elapsed = r.Get(2);
            var lon = SignExtend(r.GetL(25), 25) * 360.0 / (1L << 25);
            var lat = SignExtend(r.GetL(24), 24) * 180.0 / (1L << 24);
            var error = r.Get(3); var speed = SpeedFromCode(r.Get(7)); var dir = r.Get(4);
            double? heading = dir == 15 ? null : dir * 22.5;       // 15 = 337.5 degrees or not known: it is not drawn
            var accuracy = error == 7 ? Loc.T("non nota", "not known") : PositionErrors[error];
            return new TetraSdsData(calling, addressed, "location", pid, null, reference, false, data, new TetraPosition(lat, lon, speed, heading, accuracy, elapsed));
        }

        // LIP PDU type 1 = long location message, followed by the 4 bit PDU type extension (clause 6.3.62): 1 = immediate location report request (sent by the control room
        // to a radio), 3 = long location report. Every other extension (triggers, parameters, acknowledgements...) is left as an unread location message.
        private static TetraSdsData LongMessage(long calling, long addressed, int pid, int reference, Bits r, byte[] data)
        {
            var unread = new TetraSdsData(calling, addressed, "location", pid, null, reference, false, data);
            if (r.Left < 4) return unread;
            var ext = r.Get(4);
            if (ext == 1)
            {
                if (r.Left < 1 || r.Get(1) != 0) return unread;           // request/response: 0 = request (a response goes from the radio to the control room)
                return new TetraSdsData(calling, addressed, "location-request", pid, Loc.T("richiesta di posizione immediata (la centrale chiede alla radio dove si trova)", "immediate location request (the control room asks the radio where it is)"), reference, false, data);
            }
            return ext == 3 ? LongLocationReport(calling, addressed, pid, reference, r, data, unread) : unread;
        }

        private static readonly int[] ShapeBits = { 0, 49, 55, 72, 61, 67, 84, 70, 87, -1, 52 };
        private static readonly int[] VelocityBits = { 0, 7, 10, 15, 21, 15, 21, 32 };

        // The long location report (clause 6.2.2): time data (type 2 bits: 0 none, 1 time elapsed 2 bits, 2 time of position 22 bits), location data (shape 4 bits then the shape: every
        // shape from 1 to 8 and 10 starts with longitude 25 and latitude 24 like the short report; 9, the arc, is not read), velocity data (type 3 bits, the first 7 bits of the types 1..7 are the horizontal velocity).
        private static TetraSdsData LongLocationReport(long calling, long addressed, int pid, int reference, Bits r, byte[] data, TetraSdsData unread)
        {
            if (r.Left < 2) return unread;
            var timeType = r.Get(2); var elapsed = 3;
            if (timeType == 1) { if (r.Left < 2) return unread; elapsed = r.Get(2); }
            else if (timeType == 2) { if (r.Left < 22) return unread; r.Get(22); }
            else if (timeType != 0) return unread;
            if (r.Left < 4) return unread;
            var shape = r.Get(4);
            if (shape == 0) return new TetraSdsData(calling, addressed, "location", pid, null, reference, false, data);   // no shape: the radio has no position to give
            if (shape >= ShapeBits.Length || ShapeBits[shape] < 0 || r.Left < ShapeBits[shape]) return unread;
            var start = r.Pos;
            var lon = SignExtend(r.GetL(25), 25) * 360.0 / (1L << 25);
            var lat = SignExtend(r.GetL(24), 24) * 180.0 / (1L << 24);
            var accuracy = "";
            if (shape == 10) { var error = r.Get(3); accuracy = error == 7 ? Loc.T("non nota", "not known") : PositionErrors[error]; }
            r.Pos = start + ShapeBits[shape];
            double? speed = null;
            if (r.Left >= 3)
            {
                var vt = r.Get(3);
                if (vt >= 1 && r.Left >= VelocityBits[vt]) speed = SpeedFromCode(r.Get(7));
            }
            return new TetraSdsData(calling, addressed, "location", pid, null, reference, false, data, new TetraPosition(lat, lon, speed, null, accuracy, elapsed));
        }

        /// <summary>Encoder for tests: a short location report (as the user data of an SDS of type 4, protocol 0x0A), one byte per bit.</summary>
        public static byte[] EncodeShortLocationReport(double lat, double lon, int speedCode = 127, int directionCode = 15, int positionError = 1, int timeElapsed = 0)
        {
            var bits = new List<byte>();
            void Put(long v, int n) { for (var i = n - 1; i >= 0; i--) bits.Add((byte)((v >> i) & 1)); }
            Put(0x0A, 8); Put(0, 2); Put(timeElapsed, 2);
            Put((long)Math.Round(lon * (1L << 25) / 360.0) & ((1L << 25) - 1), 25);
            Put((long)Math.Round(lat * (1L << 24) / 180.0) & ((1L << 24) - 1), 24);
            Put(positionError, 3); Put(speedCode, 7); Put(directionCode, 4); Put(0, 1); Put(0, 8);
            return bits.ToArray();
        }

        // text coding scheme (7 bits) first for the simple protocol; for SDS-TL the 'time stamp used' bit comes first and has been read by the caller
        private static TetraSdsData Text(long calling, long addressed, int pid, int reference, Bits r, bool timestamp = false)
        {
            var scheme = r.Get(7);
            if (timestamp) r.Get(24);
            var textBits = r.Rest();
            return new TetraSdsData(calling, addressed, "text", pid, DecodeText(scheme, textBits), reference, false, textBits);
        }

        /// <summary>Decodes the text bits of a message according to the text coding scheme of table 29.29 (7-bit GSM alphabet, ISO 8859-1 and -15, UCS-2; other 8-bit alphabets as Latin-1).</summary>
        public static string DecodeText(int scheme, byte[] bits)
        {
            if (scheme == 0)
            {
                var sb = new StringBuilder();
                for (var i = 0; i + 7 <= bits.Length; i += 7)
                {
                    var c = 0; for (var k = 0; k < 7; k++) c = (c << 1) | bits[i + k];
                    sb.Append(Gsm7(c));
                }
                return sb.ToString().TrimEnd('\0', '@');          // zero padding of the last octet decodes as '@'
            }
            var bytes = new List<byte>();
            for (var i = 0; i + 8 <= bits.Length; i += 8) { var c = 0; for (var k = 0; k < 8; k++) c = (c << 1) | bits[i + k]; bytes.Add((byte)c); }
            if (scheme == 26) return Encoding.BigEndianUnicode.GetString(bytes.ToArray());           // UCS-2 / UTF-16BE
            var sb2 = new StringBuilder();
            foreach (var b in bytes) sb2.Append(scheme == 13 ? Latin9(b) : (char)b);                    // ISO 8859-15 differs from Latin-1 in 8 places
            return sb2.ToString();
        }

        private static char Latin9(byte b) => b switch { 0xA4 => '€', 0xA6 => 'Š', 0xA8 => 'š', 0xB4 => 'Ž', 0xB8 => 'ž', 0xBC => 'Œ', 0xBD => 'œ', 0xBE => 'Ÿ', _ => (char)b };

        // GSM 03.38 default alphabet (table 29.39): row = low 4 bits, column = high 3 bits
        private const string Gsm = "@£$¥èéùìòÇ\nØø\rÅå" + "Δ_ΦΓΛΩΠΨΣΘΞ\u001bÆæßÉ" + " !\"#¤%&'()*+,-./" + "0123456789:;<=>?" + "¡ABCDEFGHIJKLMNO" + "PQRSTUVWXYZÄÖÑÜ§" + "¿abcdefghijklmno" + "pqrstuvwxyzäöñüà";
        private static char Gsm7(int code) => code < Gsm.Length ? Gsm[code] : '?';

        /// <summary>Encoder for tests: 7-bit GSM text to bits (MSB first). Characters outside the alphabet become '?'.</summary>
        public static byte[] EncodeGsm7(string text)
        {
            var bits = new List<byte>();
            foreach (var ch in text) { var i = Gsm.IndexOf(ch); if (i < 0) i = Gsm.IndexOf('?'); for (var k = 6; k >= 0; k--) bits.Add((byte)((i >> k) & 1)); }
            return bits.ToArray();
        }
    }
}
