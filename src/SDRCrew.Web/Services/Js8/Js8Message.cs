using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Js8
{
    /// <summary>
    /// Turns a decoded 12 character JS8 frame (plus its 3 transmission-type bits) into text the way JS8Call shows it: heartbeats and CQ, compound callsigns, directed messages and commands
    /// (callsign to callsign, with grid / SNR / command words), and free text (Huffman or the 262144 word JSC dictionary). Written from the public description of the format (JS8Call, GPL-3).
    /// </summary>
    public static class Js8Message
    {
        private const string Alphabet72 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-+/?.";
        private const string Alphanumeric = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ /@";
        private const uint NBaseCall = 37 * 36 * 10 * 27 * 27 * 27;
        private const int NBaseGrid = 180 * 180, NUserGrid = NBaseGrid + 10, NMaxGrid = (1 << 15) - 1;
        private const int FrameHeartbeat = 0, FrameCompound = 1, FrameCompoundDirected = 2, FrameDirected = 3, FrameData = 4;

        // the commands of directed messages (value -1..31); several words share a value, the first in ordinal order of the text wins (as the original's map lookup does)
        private static readonly (string Text, int Value)[] Commands =
        {
            (" HEARTBEAT", -1), (" HB", -1), (" CQ", -1), (" SNR?", 0), ("?", 0), (" DIT DIT", 1), (" HEARING?", 3), (" GRID?", 4), (">", 5), (" STATUS?", 6), (" STATUS", 7),
            (" HEARING", 8), (" MSG", 9), (" MSG TO:", 10), (" QUERY", 11), (" QUERY MSGS", 12), (" QUERY MSGS?", 12), (" QUERY CALL", 13), (" GRID", 15), (" INFO?", 16), (" INFO", 17),
            (" FB", 18), (" HW CPY?", 19), (" SK", 20), (" RR", 21), (" QSL?", 22), (" QSL", 23), (" CMD", 24), (" SNR", 25), (" NO", 26), (" YES", 27), (" 73", 28), (" NACK", 2),
            (" ACK", 14), (" HEARTBEAT SNR", 29), (" AGN?", 30), ("  ", 31), (" ", 31),
        };
        private static readonly string[] CommandByValue = BuildCommandByValue();
        private static string[] BuildCommandByValue()
        {
            var r = new string[33];
            foreach (var g in Commands.GroupBy(c => c.Value)) r[g.Key + 1] = g.Select(c => c.Text).OrderBy(t => t, StringComparer.Ordinal).First();
            return r;
        }
        private static string CommandOf(int value) => value >= -1 && value <= 31 ? CommandByValue[value + 1] ?? "" : "";
        private static bool IsSnrCommand(string cmd) => cmd == " SNR" || cmd == " HEARTBEAT SNR";

        private static readonly string[] Cqs = { "CQ CQ CQ", "CQ DX", "CQ QRP", "CQ CONTEST", "CQ FIELD", "CQ FD", "CQ CQ", "CQ" };

        private static readonly string[] BaseCalls =
        {
            "", "<....>", "@ALLCALL", "@JS8NET", "@DX/NA", "@DX/SA", "@DX/EU", "@DX/AS", "@DX/AF", "@DX/OC", "@DX/AN", "@REGION/1", "@REGION/2", "@REGION/3",
            "@GROUP/0", "@GROUP/1", "@GROUP/2", "@GROUP/3", "@GROUP/4", "@GROUP/5", "@GROUP/6", "@GROUP/7", "@GROUP/8", "@GROUP/9", "@COMMAND", "@CONTROL", "@NET", "@NTS",
            "@RESERVE/0", "@RESERVE/1", "@RESERVE/2", "@RESERVE/3", "@RESERVE/4", "@APRSIS", "@RAGCHEW", "@JS8", "@EMCOMM", "@ARES", "@MARS", "@AMRRON", "@RACES", "@RAYNET",
            "@RADAR", "@SKYWARN", "@CQ", "@HB", "@QSO", "@QSOPARTY", "@CONTEST", "@FIELDDAY", "@SOTA", "@IOTA", "@POTA", "@QRP", "@QRO",
        };

        private static readonly Dictionary<string, char> Huffman = BuildHuffman();
        private static Dictionary<string, char> BuildHuffman()
        {
            var t = new (char C, string Code)[]
            {
                (' ', "01"), ('E', "100"), ('T', "1101"), ('A', "0011"), ('O', "11111"), ('I', "11100"), ('N', "10111"), ('S', "10100"), ('H', "00011"), ('R', "00000"), ('D', "111011"),
                ('L', "110011"), ('C', "110001"), ('U', "101101"), ('M', "101011"), ('W', "001011"), ('F', "001001"), ('G', "000101"), ('Y', "000011"), ('P', "1111011"), ('B', "1111001"),
                ('.', "1110100"), ('V', "1100101"), ('K', "1100100"), ('-', "1100001"), ('+', "1100000"), ('?', "1011001"), ('!', "1011000"), ('"', "1010101"), ('X', "1010100"),
                ('0', "0010101"), ('J', "0010100"), ('1', "0010001"), ('Q', "0010000"), ('2', "0001001"), ('Z', "0001000"), ('3', "0000101"), ('5', "0000100"), ('4', "11110101"),
                ('9', "11110100"), ('8', "11110001"), ('6', "11110000"), ('7', "11101011"), ('/', "11101010"),
            };
            return t.ToDictionary(x => x.Code, x => x.C);
        }

        // ------------------------------------------------------------------ bits

        /// <summary>The 72 bits of a 12 character frame (each character is a 6 bit word, most significant bit first); null if it holds a space or a character that is not a word.</summary>
        private static bool[]? FrameBits(string frame)
        {
            if (frame.Length < 12 || frame.Contains(' ')) return null;
            var bits = new bool[72];
            for (var i = 0; i < 12; i++)
            {
                var v = Alphabet72.IndexOf(frame[i]); if (v < 0) return null;
                for (var k = 0; k < 6; k++) bits[6 * i + k] = ((v >> (5 - k)) & 1) != 0;
            }
            return bits;
        }

        private static ulong Int(bool[] bits, int start, int n) { ulong v = 0; for (var i = 0; i < n; i++) v = (v << 1) | (bits[start + i] ? 1UL : 0UL); return v; }

        // ------------------------------------------------------------------ JSC dictionary

        private static string[]? _jsc;
        private static string[] Jsc()
        {
            if (_jsc != null) return _jsc;
            using var s = typeof(Js8Message).Assembly.GetManifestResourceStream("SDRCrew.Web.Services.Js8.jsc_words.bin.gz") ?? throw new InvalidOperationException("JSC dictionary missing");
            using var gz = new GZipStream(s, CompressionMode.Decompress); using var ms = new MemoryStream(); gz.CopyTo(ms);
            var raw = ms.ToArray(); var words = new List<string>(262144); var start = 0;
            for (var i = 0; i <= raw.Length; i++)
                if (i == raw.Length || raw[i] == 0) { words.Add(Encoding.Latin1.GetString(raw, start, i - start)); start = i + 1; }
            return _jsc = words.ToArray();
        }

        /// <summary>Decompresses a JSC bit string: 4 bit groups, the values 0..6 end a word (followed by a 1 bit for "a space comes after"), 7..15 continue it.</summary>
        internal static string JscDecompress(bool[] bits)
        {
            const int s = 7, c = 9; var words = Jsc();
            var bas = new uint[8]; bas[0] = 0; bas[1] = s; uint pw = s * c;
            for (var k = 2; k < 8; k++) { bas[k] = bas[k - 1] + pw; pw *= c; }
            var bytes = new List<int>(); var seps = new List<int>(); var i = 0; var count = bits.Length;
            while (i < count)
            {
                if (count - i < 4) break;
                var b = (int)Int(bits, i, 4); bytes.Add(b); i += 4;
                if (b < s) { if (count - i > 0 && bits[i]) seps.Add(bytes.Count - 1); i += 1; }
            }
            var sb = new StringBuilder(); var start = 0; var sepIdx = 0;
            while (start < bytes.Count)
            {
                long j = 0; var k = 0;
                while (start + k < bytes.Count && bytes[start + k] >= s) { j = j * c + (bytes[start + k] - s); k++; if (k > 7) return sb.ToString(); }
                if (j >= words.Length) break;
                if (start + k >= bytes.Count) break;
                j = j * s + bytes[start + k] + bas[k];
                if (j >= words.Length) break;
                sb.Append(words[j]);
                if (sepIdx < seps.Count && seps[sepIdx] == start + k) { sb.Append(' '); sepIdx++; }
                start += k + 1;
            }
            return sb.ToString();
        }

        private static string HuffDecode(bool[] bits)
        {
            var sb = new StringBuilder(); var i = 0;
            while (i < bits.Length)
            {
                var code = new StringBuilder(); var found = false;
                for (var len = 1; len <= 8 && i + len <= bits.Length; len++)
                {
                    code.Append(bits[i + len - 1] ? '1' : '0');
                    if (Huffman.TryGetValue(code.ToString(), out var ch)) { sb.Append(ch); i += len; found = true; break; }
                }
                if (!found) break;
            }
            return sb.ToString();
        }

        private static int LastZero(bool[] bits) { for (var i = bits.Length - 1; i >= 0; i--) if (!bits[i]) return i; return -1; }

        private static string UnpackFastData(bool[] bits72)
        {
            var n = LastZero(bits72); if (n <= 0) return "";
            return JscDecompress(bits72[..n]);
        }

        private static string UnpackData(bool[] bits72)
        {
            if (!bits72[0]) return "";
            var bits = bits72[1..]; var compressed = bits[0]; var n = LastZero(bits);
            if (n < 1) return "";
            var body = bits[1..n];                                   // n - 1 bits after the compressed flag, without the pad marker
            return compressed ? JscDecompress(body) : HuffDecode(body);
        }

        // ------------------------------------------------------------------ callsigns, grids

        private static string UnpackAlphaNumeric50(ulong packed)
        {
            var w = new char[11]; ulong t;
            t = packed % 38; w[10] = Alphanumeric[(int)t]; packed /= 38;
            t = packed % 38; w[9] = Alphanumeric[(int)t]; packed /= 38;
            t = packed % 38; w[8] = Alphanumeric[(int)t]; packed /= 38;
            t = packed % 2; w[7] = t != 0 ? '/' : ' '; packed /= 2;
            t = packed % 38; w[6] = Alphanumeric[(int)t]; packed /= 38;
            t = packed % 38; w[5] = Alphanumeric[(int)t]; packed /= 38;
            t = packed % 38; w[4] = Alphanumeric[(int)t]; packed /= 38;
            t = packed % 2; w[3] = t != 0 ? '/' : ' '; packed /= 2;
            t = packed % 38; w[2] = Alphanumeric[(int)t]; packed /= 38;
            t = packed % 38; w[1] = Alphanumeric[(int)t]; packed /= 38;
            t = packed % 39; w[0] = Alphanumeric[(int)t];
            return new string(w).Replace(" ", "");
        }

        private static string UnpackCallsign(uint value, bool portable)
        {
            if (value > NBaseCall && value - NBaseCall < BaseCalls.Length) return BaseCalls[value - NBaseCall];
            if (value > NBaseCall) return "";
            var w = new char[6];
            w[5] = Alphanumeric[(int)(value % 27 + 10)]; value /= 27;
            w[4] = Alphanumeric[(int)(value % 27 + 10)]; value /= 27;
            w[3] = Alphanumeric[(int)(value % 27 + 10)]; value /= 27;
            w[2] = Alphanumeric[(int)(value % 10)]; value /= 10;
            w[1] = Alphanumeric[(int)(value % 36)]; value /= 36;
            if (value >= Alphanumeric.Length) return "";
            w[0] = Alphanumeric[(int)value];
            var call = new string(w);
            if (call.StartsWith("3D0")) call = "3DA0" + call[3..];
            if (call[0] == 'Q' && call[1] >= 'A' && call[1] <= 'Z') call = "3X" + call[1..];
            if (portable) call = call.Trim() + "/P";
            return call.Trim();
        }

        private static string UnpackGrid(int value)
        {
            if (value > NBaseGrid) return "";
            float dlat = value % 180 - 90, dlong = value / 180 * 2 - 180 + 2;
            if (dlong < -180) dlong += 360; if (dlong > 180) dlong -= 360;
            var nlong = (int)(60.0f * (180.0f - dlong) / 5); var n1 = nlong / 240; var n2 = (nlong - 240 * n1) / 24;
            var nlat = (int)(60.0f * (dlat + 90) / 2.5f); var m1 = nlat / 240; var m2 = (nlat - 240 * m1) / 24;
            return new string(new[] { (char)('A' + n1), (char)('A' + m1), (char)('0' + n2), (char)('0' + m2) });
        }

        private static string FormatSnr(int snr)
        {
            if (snr < -60 || snr > 60) return "";
            var abs = Math.Abs(snr).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return snr < 0 ? "-" + abs.PadLeft(2, '0') : "+" + abs.PadLeft(2, '0');
        }

        // ------------------------------------------------------------------ the frame kinds

        private static (int Flag, string Callsign, int Num, int Bits3)? CompoundFrame(bool[] bits72)
        {
            var flag = (int)Int(bits72, 0, 3);
            if (flag == FrameData || flag == FrameDirected) return null;
            var packed50 = Int(bits72, 3, 50); var packed11 = (int)Int(bits72, 53, 11);
            var packed8 = (int)Int(bits72, 64, 8); var packed5 = packed8 >> 3; var packed3 = packed8 & 7;
            return (flag, UnpackAlphaNumeric50(packed50), (packed11 << 5) | packed5, packed3);
        }

        private static string? Heartbeat(bool[] bits72)
        {
            var cf = CompoundFrame(bits72); if (cf == null || cf.Value.Flag != FrameHeartbeat) return null;
            var (_, call, num, bits3) = cf.Value;
            var grid = UnpackGrid(num & 0x7FFF); var alt = (num & (1 << 15)) != 0;
            var msg = call + ": ";
            msg += alt ? "@ALLCALL " + Cqs[bits3] : "@HB HEARTBEAT";
            return msg + " " + grid + " ";
        }

        private static string? Compound(bool[] bits72)
        {
            var cf = CompoundFrame(bits72); if (cf == null) return null;
            var (flag, call, extra, _) = cf.Value;
            if (flag != FrameCompound && flag != FrameCompoundDirected) return null;
            var parts = new List<string>();
            if (extra <= NBaseGrid) parts.Add(" " + UnpackGrid(extra));
            else if (extra >= NUserGrid && extra < NMaxGrid)
            {
                var v = extra - NUserGrid; int num, cmd;
                if ((v & 0x80) != 0) { num = v & 63; cmd = (v & 0x40) != 0 ? 29 : 25; } else { num = 0; cmd = v & 127; }
                var cmdStr = CommandOf(cmd); parts.Add(cmdStr);
                if (IsSnrCommand(cmdStr)) parts.Add(FormatSnr(num - 31));
            }
            return flag == FrameCompound ? call + ": " : call + string.Join(' ', parts) + " ";
        }

        private static string? Directed(bool[] bits72)
        {
            if ((int)Int(bits72, 0, 3) != FrameDirected) return null;
            var from = (uint)Int(bits72, 3, 28); var to = (uint)Int(bits72, 31, 28); var cmdBits = (int)Int(bits72, 59, 5); var extra = (int)Int(bits72, 64, 8);
            var portFrom = ((extra >> 7) & 1) == 1; var portTo = ((extra >> 6) & 1) == 1; extra %= 64;
            var parts = new List<string> { UnpackCallsign(from, portFrom), UnpackCallsign(to, portTo), CommandOf(cmdBits % 32) };
            if (extra != 0) parts.Add(IsSnrCommand(parts[2]) ? FormatSnr(extra - 31) : (extra - 31).ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (parts.Count is 3 or 4) return parts[0] + ": " + parts[1] + string.Join(' ', parts.Skip(2)) + " ";
            return string.Join("", parts);
        }

        /// <summary>The text of a decoded frame, or null if no known kind fits. <paramref name="type"/> is the 3 transmission-type bits (4 = data frame without a header).</summary>
        public static string? Unpack(string frame, int type)
        {
            var bits = FrameBits(frame); if (bits == null) return null;
            string? m;
            if ((type & 4) == 4) { var d = UnpackFastData(bits); if (d.Length > 0) return d; }
            else
            {
                var d = UnpackData(bits); if (d.Length > 0) return d;
                if ((m = Heartbeat(bits)) != null) return m;
                if ((m = Compound(bits)) != null) return m;
                if ((m = Directed(bits)) != null) return m;
                return null;
            }
            return null;
        }
    }
}
