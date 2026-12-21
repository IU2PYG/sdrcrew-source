using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Binary telemetry of AX.25 beacons. The field layouts are data, not code: <c>telemetry_formats.json</c> in the satellite folder of the
    /// application data lists, per sending callsign, where each value sits in the information field, its type and its scale. A frame
    /// with no matching entry is shown as its 16-bit words, which is enough to see which numbers move. No satellite-specific layout is
    /// shipped: the formats are published by each satellite team and have to be checked against them.
    /// </summary>
    public static class SatTelemetry
    {
        public sealed class Field
        {
            public string Name { get; set; } = "";
            public int Offset { get; set; }
            /// <summary>u8, i8, u16be/le, i16be/le, u24be/le, u32be/le, i32be/le, f32be/le</summary>
            public string Type { get; set; } = "u8";
            public double Scale { get; set; } = 1;
            public double Add { get; set; }
            public string Unit { get; set; } = "";
            /// <summary>When set, the physical value is the polynomial c0 + c1 x + c2 x^2 ... of the raw value (thermistor curves), instead of raw * Scale + Add.</summary>
            public double[]? Poly { get; set; }
        }
        /// <summary>A byte that must have a given value for a format to apply (offset counted like the fields).</summary>
        public sealed class Match { public int Offset { get; set; } public int Value { get; set; } }
        public sealed class Format
        {
            public string Callsign { get; set; } = "";
            public int MinLength { get; set; }
            /// <summary>"ax25" (default): matched by source callsign, offsets in the information field. "csp": a bare CSP packet (GomSpace radios), offsets from the CSP header, no callsign.</summary>
            public string Kind { get; set; } = "ax25";
            public string Name { get; set; } = "";
            public List<Match> Matches { get; set; } = new();
            public List<Field> Fields { get; set; } = new();
        }

        private static volatile int _following;
        /// <summary>The satellite being received (NORAD number), 0 when not known: it chooses among the layouts of <see cref="SatLayouts"/>.</summary>
        public static int Norad { get => _following; set => _following = value; }

        public static string FilePath => Path.Combine(SDRCrew.Web.Services.Rtl433.Rtl433SettingsStore.AppDataDir, "satellite", "telemetry_formats.json");

        private static List<Format>? _formats; private static DateTime _loaded;
        /// <summary>Layouts shipped with the program, each checked against real frames (see <c>BuiltinFormats.cs</c>); a user file with the same callsign takes precedence.</summary>
        private static List<Format> Formats()
        {
            var user = new List<Format>();
            try
            {
                var t = File.Exists(FilePath) ? File.GetLastWriteTimeUtc(FilePath) : DateTime.MinValue;
                if (_formats == null || t != _loaded) { _loaded = t; _formats = t == DateTime.MinValue ? new() : JsonSerializer.Deserialize<List<Format>>(File.ReadAllText(FilePath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new(); }
                user = _formats;
            }
            catch { _formats = new(); }
            return user.Concat(SatTelemetryBuiltin.All).ToList();
        }

        private static (string src, byte[] info)? Split(byte[] f)
        {
            if (f.Length < 17) return null;
            var i = 0; var calls = new List<string>();
            while (i + 7 <= f.Length) { calls.Add(new string(Enumerable.Range(0, 6).Select(k => (char)(f[i + k] >> 1)).ToArray()).Trim()); var last = (f[i + 6] & 1) != 0; i += 7; if (last) break; }
            var start = i + 2;
            return start < f.Length && calls.Count >= 2 ? (calls[1], f.AsSpan(start).ToArray()) : null;
        }

        /// <summary>The telemetry lines for a binary AX.25 frame (empty for a text frame).</summary>
        public static IReadOnlyList<string> Describe(byte[] frame) => Logged(DescribeInner(frame));

        /// <summary>Keeps the numbers of the lines for the graphs over time (only when the satellite is known).</summary>
        internal static IReadOnlyList<string> Logged(IReadOnlyList<string> lines, int norad = -1) { if (lines.Count > 0) SatTelemetryLog.Record(norad < 0 ? Norad : norad, lines); return lines; }

        private static IReadOnlyList<string> DescribeInner(byte[] frame)
        {
            var raw = DescribeCspInner(frame); if (raw.Count > 0) return raw;          // a frame with no AX.25 header whose first bytes match a built-in raw layout (FramSat-1)
            var bin = SatBinaryBeacons.Describe(frame); if (bin.Count > 0) return bin;        // QUBE and AEPEX: binary layouts with bit fields
            var sp = Split(frame); if (sp == null) return SatLayouts.Describe(Norad, frame);
            var (src, info) = sp.Value;
            if (info.Count(b => b >= 32 && b < 127) >= info.Length * 0.85) return SatTextBeacons.Describe(src, info);       // a text frame: only the known comma-separated beacons give lines
            var fmt = Formats().FirstOrDefault(x => x.Kind == "ax25" && (x.Callsign.Length == 0 || x.Callsign.Equals(src, StringComparison.OrdinalIgnoreCase)) && info.Length >= x.MinLength && Matches(x, info));
            var lines = new List<string>();
            if (fmt != null)
            {
                return FormatLines(fmt, info);
            }
            if (SatLayouts.Describe(Norad, frame) is { Count: > 0 } known) return known;
            var words = new List<string>();
            for (var i = 0; i + 1 < info.Length && i < 64; i += 2) words.Add(((info[i] << 8) | info[i + 1]).ToString(CultureInfo.InvariantCulture));
            lines.Add("    " + Loc.T("parole a 16 bit (big-endian): ", "16-bit words (big-endian): ") + string.Join(" ", words) + (info.Length > 64 ? " …" : "")
                + "   " + Loc.T($"(nessun formato per {src}: vedi telemetry_formats.json)", $"(no format for {src}: see telemetry_formats.json)"));
            return lines;
        }

        private static bool Matches(Format x, byte[] b) => x.Matches.All(m => m.Offset >= 0 && m.Offset < b.Length && b[m.Offset] == m.Value);

        private static List<string> FormatLines(Format fmt, byte[] data)
        {
            var lines = new List<string>();
            if (fmt.Name.Length > 0) lines.Add("    [" + fmt.Name + "]");
            foreach (var fl in fmt.Fields)
            {
                var v = Read(data, fl); if (v == null) continue;
                double val;
                if (fl.Poly is { Length: > 0 }) { double r = 0, pw = 1; foreach (var c in fl.Poly) { r += c * pw; pw *= v.Value; } val = r; } else val = v.Value * fl.Scale + fl.Add;
                lines.Add("    " + fl.Name + " = " + val.ToString("0.###", CultureInfo.InvariantCulture) + (fl.Unit.Length > 0 ? " " + fl.Unit : ""));
            }
            return lines;
        }

        /// <summary>The telemetry lines of a bare CSP packet (GomSpace AX100 radios: GOMX-3, VZLUSat-2 ...); empty when no format matches.</summary>
        public static IReadOnlyList<string> DescribeCsp(byte[] packet) => Logged(DescribeCspInner(packet));

        private static IReadOnlyList<string> DescribeCspInner(byte[] packet)
        {
            var fmt = Formats().FirstOrDefault(x => x.Kind == "csp" && packet.Length >= x.MinLength && Matches(x, packet));
            return fmt == null ? SatLayouts.Describe(Norad, packet) : FormatLines(fmt, packet);
        }

        private static double? Read(byte[] b, Field f)
        {
            int Need(int n) => f.Offset >= 0 && f.Offset + n <= b.Length ? f.Offset : -1;
            switch (f.Type.ToLowerInvariant())
            {
                case "u8": { var o = Need(1); return o < 0 ? null : b[o]; }
                case "i8": { var o = Need(1); return o < 0 ? null : (sbyte)b[o]; }
                case "u16be": { var o = Need(2); return o < 0 ? null : (b[o] << 8) | b[o + 1]; }
                case "u16le": { var o = Need(2); return o < 0 ? null : (b[o + 1] << 8) | b[o]; }
                case "i16be": { var o = Need(2); return o < 0 ? null : (short)((b[o] << 8) | b[o + 1]); }
                case "i16le": { var o = Need(2); return o < 0 ? null : (short)((b[o + 1] << 8) | b[o]); }
                case "u24be": { var o = Need(3); return o < 0 ? null : (b[o] << 16) | (b[o + 1] << 8) | b[o + 2]; }
                case "u24le": { var o = Need(3); return o < 0 ? null : (b[o + 2] << 16) | (b[o + 1] << 8) | b[o]; }
                case "i32be": { var o = Need(4); return o < 0 ? null : (int)(((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3]); }
                case "i32le": { var o = Need(4); return o < 0 ? null : (int)(((uint)b[o + 3] << 24) | ((uint)b[o + 2] << 16) | ((uint)b[o + 1] << 8) | b[o]); }
                case "f32be": { var o = Need(4); return o < 0 ? null : BitConverter.ToSingle(new[] { b[o + 3], b[o + 2], b[o + 1], b[o] }, 0); }
                case "f32le": { var o = Need(4); return o < 0 ? null : BitConverter.ToSingle(b, o); }
                case "u32be": { var o = Need(4); return o < 0 ? null : ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3]; }
                case "u32le": { var o = Need(4); return o < 0 ? null : ((uint)b[o + 3] << 24) | ((uint)b[o + 2] << 16) | ((uint)b[o + 1] << 8) | b[o]; }
            }
            return null;
        }
    }
}
