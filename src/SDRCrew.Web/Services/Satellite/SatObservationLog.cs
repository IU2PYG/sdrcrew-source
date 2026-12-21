using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>One satellite pass or reception that was logged.</summary>
    public sealed record SatObservation(DateTime StartUtc, DateTime EndUtc, string Satellite, int Norad, double FrequencyMHz, string Mode, double MaxElevationDeg, int Frames, string Grid, string Comment);

    /// <summary>
    /// The observation log of the Satellite tab: one JSON object per line in a file (append only, so a crash loses nothing), export to ADIF 3 (one record per observation,
    /// PROP_MODE=SAT, so it can be imported by loggers that accept satellite contacts) and a UDP broadcast of one observation as JSON for other programs on the network.
    /// </summary>
    public static class SatObservationLog
    {
        public static void Append(string path, SatObservation o)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.AppendAllText(path, JsonSerializer.Serialize(o) + "\n", new UTF8Encoding(false));
        }

        public static List<SatObservation> Read(string path)
        {
            var o = new List<SatObservation>(); if (!File.Exists(path)) return o;
            foreach (var line in File.ReadLines(path)) { if (line.Length == 0) continue; try { var x = JsonSerializer.Deserialize<SatObservation>(line); if (x != null) o.Add(x); } catch (JsonException) { } }
            return o;
        }

        private static string Field(string name, string value) => value.Length == 0 ? "" : $"<{name}:{Encoding.UTF8.GetByteCount(value)}>{value}";

        /// <summary>The band letter name ADIF uses for a frequency (only the satellite bands that matter here; empty when unknown).</summary>
        public static string Band(double mhz) => mhz switch
        {
            >= 28 and < 29.7 => "10m", >= 50 and < 54 => "6m", >= 144 and < 148 => "2m", >= 222 and < 225 => "1.25m", >= 420 and < 450 => "70cm",
            >= 902 and < 928 => "33cm", >= 1240 and < 1300 => "23cm", >= 2300 and < 2450 => "13cm", >= 5650 and < 5925 => "5cm", >= 10000 and < 10500 => "3cm", _ => "",
        };

        /// <summary>ADIF 3 text: header, then one record per observation. ADIF counts bytes, so accented text is measured in UTF-8.</summary>
        public static string ToAdif(IEnumerable<SatObservation> items, string programId = "SDRCrew")
        {
            var sb = new StringBuilder();
            sb.Append("SDRCrew satellite observations\n").Append(Field("ADIF_VER", "3.1.4")).Append(Field("PROGRAMID", programId)).Append("<EOH>\n\n");
            foreach (var o in items) sb.Append(Record(o));
            return sb.ToString();
        }

        /// <summary>One ADIF record (no header), the text loggers accept in a UDP datagram.</summary>
        public static string Record(SatObservation o)
        {
            {
                var f = new StringBuilder();
                f.Append(Field("SAT_NAME", o.Satellite.ToUpperInvariant())).Append(Field("PROP_MODE", "SAT"));
                f.Append(Field("QSO_DATE", o.StartUtc.ToString("yyyyMMdd", CultureInfo.InvariantCulture))).Append(Field("TIME_ON", o.StartUtc.ToString("HHmmss", CultureInfo.InvariantCulture)));
                f.Append(Field("QSO_DATE_OFF", o.EndUtc.ToString("yyyyMMdd", CultureInfo.InvariantCulture))).Append(Field("TIME_OFF", o.EndUtc.ToString("HHmmss", CultureInfo.InvariantCulture)));
                if (o.FrequencyMHz > 0) { f.Append(Field("FREQ_RX", o.FrequencyMHz.ToString("0.######", CultureInfo.InvariantCulture))).Append(Field("BAND_RX", Band(o.FrequencyMHz))); }
                f.Append(Field("MODE", o.Mode.Length == 0 ? "" : o.Mode.ToUpperInvariant())).Append(Field("MY_GRIDSQUARE", o.Grid.ToUpperInvariant()));
                var comment = $"NORAD {o.Norad}, max elevation {o.MaxElevationDeg:0} deg, {o.Frames} frames" + (o.Comment.Length > 0 ? ". " + o.Comment : "");
                f.Append(Field("COMMENT", comment)).Append("<EOR>\n");
                return f.ToString();
            }
        }

        /// <summary>Sends one observation as an ADIF record in a UDP datagram, the way loggers that listen for ADIF on the network expect it.</summary>
        public static void SendAdif(SatObservation o, string host, int port)
        {
            var data = Encoding.UTF8.GetBytes(Record(o));
            using var udp = new UdpClient(); udp.Send(data, data.Length, host, port);
        }

        /// <summary>Six-character Maidenhead locator of a position (for example 45.4, 9.2 gives JN45QK).</summary>
        public static string Locator(double lat, double lon)
        {
            var a = lon + 180; var b = lat + 90; if (a < 0 || a >= 360 || b < 0 || b >= 180) return "";
            var c = new char[6]; c[0] = (char)('A' + (int)(a / 20)); c[1] = (char)('A' + (int)(b / 10));
            c[2] = (char)('0' + (int)(a % 20 / 2)); c[3] = (char)('0' + (int)(b % 10)); c[4] = (char)('A' + (int)(a % 2 * 12)); c[5] = (char)('A' + (int)(b % 1 * 24));
            return new string(c);
        }

        /// <summary>The recordings already kept on disk as observations: start time, length from the raw pass file when it is still there, pictures counted as frames.</summary>
        public static List<SatObservation> FromRecordings(IEnumerable<SatRecording> recordings, string grid)
        {
            var o = new List<SatObservation>();
            foreach (var r in recordings.OrderBy(r => r.TimeUtc))
            {
                var name = r.Name; var i = name.IndexOf("  ", StringComparison.Ordinal); if (i > 0) name = name[..i];
                var end = r.TimeUtc;
                try { var raw = Path.Combine(r.Folder, "pass.cu8"); if (r.SampleRate > 0 && File.Exists(raw)) end = r.TimeUtc.AddSeconds(new FileInfo(raw).Length / 2.0 / r.SampleRate); } catch { }
                o.Add(new SatObservation(r.TimeUtc, end, name, r.Norad, r.FrequencyMHz, r.Pipeline, r.MaxElevationDeg, r.Images.Count, grid, ""));
            }
            return o;
        }

        /// <summary>Sends one observation as a JSON datagram (for loggers or dashboards listening on the network).</summary>
        public static void Broadcast(SatObservation o, string host, int port)
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(o);
            using var udp = new UdpClient(); udp.Send(data, data.Length, host, port);
        }
    }
}
