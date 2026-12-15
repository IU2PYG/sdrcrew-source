using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// The GOES Data Collection System messages that the satellite re-broadcasts inside LRIT (file type 130, "DCSdat...lrit"): reports of weather stations, river gauges, buoys.
    /// Every message starts with 02 02 18 55, then fixed-width text: DCP address (8 hex), time YYDDDHHMMSS, status (1), signal strength (2), frequency offset (sign + digit, 50 Hz units),
    /// modulation index (1), data quality (1), channel (3), spacecraft E/W (1), source (2), data length (5), the data, then " " + two 14-digit times (carrier start and end, with milliseconds).
    /// </summary>
    public static class GoesDcs
    {
        public sealed record Message(string Address, DateTime TimeUtc, char Status, int SignalDbm, int FreqOffsetHz, char Modulation, char Quality, int Channel, char Spacecraft, string Source, byte[] Data, string CarrierStart, string CarrierEnd)
        {
            /// <summary>The data as text (most stations send ASCII or "pseudo-binary" printable characters).</summary>
            public string Text => new string(Data.Select(b => b >= 32 && b < 127 ? (char)b : (b == 10 || b == 13 ? ' ' : '.')).ToArray()).Trim();
        }

        private static bool Digits(ReadOnlySpan<byte> s) { foreach (var b in s) if (b < (byte)'0' || b > (byte)'9') return false; return true; }

        public static List<Message> Parse(byte[] file)
        {
            var o = new List<Message>(); var i = 0;
            while (i + 4 + 37 <= file.Length)
            {
                if (file[i] != 0x02 || file[i + 1] != 0x02 || file[i + 2] != 0x18 || file[i + 3] != 0x55) { i++; continue; }
                var p = i + 4; var h = file.AsSpan(p, 37);
                var addr = Encoding.ASCII.GetString(h.Slice(0, 8)); var t = h.Slice(8, 11);
                var lenField = h.Slice(32, 5);
                if (!Digits(t) || !Digits(lenField) || !Digits(h.Slice(20, 2)) || !Digits(h.Slice(26, 3))) { i++; continue; }
                var n = int.Parse(Encoding.ASCII.GetString(lenField), CultureInfo.InvariantCulture); if (p + 37 + n > file.Length) { i++; continue; }
                var ts = Encoding.ASCII.GetString(t);
                DateTime when;
                try { when = new DateTime(2000 + int.Parse(ts[..2], CultureInfo.InvariantCulture), 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(int.Parse(ts.Substring(2, 3), CultureInfo.InvariantCulture) - 1).AddHours(int.Parse(ts.Substring(5, 2), CultureInfo.InvariantCulture)).AddMinutes(int.Parse(ts.Substring(7, 2), CultureInfo.InvariantCulture)).AddSeconds(int.Parse(ts.Substring(9, 2), CultureInfo.InvariantCulture)); }
                catch { i++; continue; }
                var off = (h[22] == (byte)'-' ? -1 : 1) * (h[23] - (byte)'0') * 50;
                var data = file.AsSpan(p + 37, n).ToArray(); var q = p + 37 + n; string c0 = "", c1 = "";
                if (q + 31 <= file.Length && file[q] == (byte)' ' && Digits(file.AsSpan(q + 1, 14)) && file[q + 15] == (byte)' ' && Digits(file.AsSpan(q + 16, 14)))
                { c0 = Encoding.ASCII.GetString(file, q + 1, 14); c1 = Encoding.ASCII.GetString(file, q + 16, 14); q += 30; }
                o.Add(new Message(addr, when, (char)h[19], int.Parse(Encoding.ASCII.GetString(h.Slice(20, 2)), CultureInfo.InvariantCulture), off, (char)h[24], (char)h[25], int.Parse(Encoding.ASCII.GetString(h.Slice(26, 3)), CultureInfo.InvariantCulture), (char)h[29], Encoding.ASCII.GetString(h.Slice(30, 2)), data, c0, c1));
                i = q;
            }
            return o;
        }

        public static void WriteCsv(IEnumerable<Message> messages, string path)
        {
            var sb = new StringBuilder("address;time_utc;status;signal;freq_offset_hz;modulation;quality;channel;spacecraft;source;data\n");
            foreach (var m in messages) sb.Append(m.Address).Append(';').Append(m.TimeUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append(';').Append(m.Status).Append(';').Append(m.SignalDbm).Append(';').Append(m.FreqOffsetHz).Append(';').Append(m.Modulation).Append(';').Append(m.Quality).Append(';').Append(m.Channel).Append(';').Append(m.Spacecraft).Append(';').Append(m.Source).Append(';').Append('"').Append(m.Text.Replace("\"", "'")).Append("\"\n");
            File.WriteAllText(path, sb.ToString());
        }

        /// <summary>
        /// A file of GOES LRIT frames (1024-byte CADUs): the DCS files inside are decoded and written as <c>dcs_messages.csv</c>, every other complete file is saved as it came
        /// (<c>lrit_files</c>). Returns the number of DCS messages, or -1 when the file does not look like LRIT frames (no complete LRIT file in the first frames).
        /// </summary>
        public static int ProcessCadu(string path, string outDir, Action<string>? log = null, int probeFrames = 6000)
        {
            var len = new FileInfo(path).Length; if (len < 1024 * 200 || len % 1024 != 0) return -1;
            var asm = new HritAssembler(); var files = new List<HritAssembler.LritFile>(); asm.OnFile = f => files.Add(f);
            using var fs = File.OpenRead(path); var buf = new byte[1024]; var n = 0; var probed = false;
            while (fs.Read(buf, 0, 1024) == 1024)
            {
                if (buf[0] != 0x1A || buf[1] != 0xCF || buf[2] != 0xFC || buf[3] != 0x1D) continue;
                asm.PushVcdu(buf.AsSpan(4, 892).ToArray()); n++;
                if (!probed && n >= probeFrames) { probed = true; if (!files.Any(f => f.FileType == 130 || f.FileType == 0 && f.HeaderLength > 16 && f.Name.Length > 0)) return -1; }
            }
            var dcs = files.Where(f => f.FileType == 130).SelectMany(f => Parse(f.Data)).ToList();
            var named = files.Where(f => f.Name.Length > 0 && f.FileType != 130).ToList();
            if (dcs.Count == 0 && named.Count == 0) return -1;
            Directory.CreateDirectory(outDir);
            if (dcs.Count > 0) WriteCsv(dcs, Path.Combine(outDir, "dcs_messages.csv"));
            if (named.Count > 0)
            {
                var d = Path.Combine(outDir, "lrit_files"); Directory.CreateDirectory(d);
                foreach (var f in named) { var safe = string.Concat(f.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)); File.WriteAllBytes(Path.Combine(d, safe), f.Bytes); }
            }
            log?.Invoke($"GOES LRIT: {n} frame, {files.Count} file, {dcs.Count} messaggi DCS (stazioni meteo, mareografi, boe), {named.Count} altri file con nome");
            return dcs.Count;
        }
    }
}
