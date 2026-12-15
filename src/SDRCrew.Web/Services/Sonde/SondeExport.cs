using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Security;

namespace SDRCrew.Web.Services.Sonde
{
    /// <summary>The track of one sonde as a file other programs read: KML (Google Earth, with the height), GPX (maps, GPS devices), CSV (spreadsheets).</summary>
    public static class SondeExport
    {
        private static string N(double v, string f = "0.#####") => v.ToString(f, CultureInfo.InvariantCulture);
        private static IEnumerable<SondeFrame> WithPosition(IEnumerable<SondeFrame> frames) => frames.Where(f => f.HasPosition);

        public static string ToKml(string id, string type, IReadOnlyList<SondeFrame> frames)
        {
            var pts = WithPosition(frames).ToList();
            var sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
            sb.AppendLine("<kml xmlns=\"http://www.opengis.net/kml/2.2\"><Document>");
            sb.AppendLine($"<name>{SecurityElement.Escape(id)} {SecurityElement.Escape(type)}</name>");
            sb.AppendLine("<Style id=\"track\"><LineStyle><color>ff00a5ff</color><width>3</width></LineStyle><PolyStyle><color>4000a5ff</color></PolyStyle></Style>");
            if (pts.Count > 0)
            {
                sb.AppendLine("<Placemark><name>" + SecurityElement.Escape(id) + "</name><styleUrl>#track</styleUrl><LineString><extrude>1</extrude><altitudeMode>absolute</altitudeMode><coordinates>");
                foreach (var f in pts) sb.AppendLine($"{N(f.Longitude!.Value)},{N(f.Latitude!.Value)},{N(f.AltitudeM ?? 0, "0.#")}");
                sb.AppendLine("</coordinates></LineString></Placemark>");
                var first = pts[0]; var last = pts[^1];
                sb.AppendLine($"<Placemark><name>{SecurityElement.Escape(Loc.T("Primo pacchetto", "First packet"))}</name><TimeStamp><when>{first.TimeUtc:yyyy-MM-ddTHH:mm:ssZ}</when></TimeStamp><Point><altitudeMode>absolute</altitudeMode><coordinates>{N(first.Longitude!.Value)},{N(first.Latitude!.Value)},{N(first.AltitudeM ?? 0, "0.#")}</coordinates></Point></Placemark>");
                sb.AppendLine($"<Placemark><name>{SecurityElement.Escape(Loc.T("Ultimo pacchetto", "Last packet"))}</name><TimeStamp><when>{last.TimeUtc:yyyy-MM-ddTHH:mm:ssZ}</when></TimeStamp><Point><altitudeMode>absolute</altitudeMode><coordinates>{N(last.Longitude!.Value)},{N(last.Latitude!.Value)},{N(last.AltitudeM ?? 0, "0.#")}</coordinates></Point></Placemark>");
            }
            sb.AppendLine("</Document></kml>");
            return sb.ToString();
        }

        public static string ToGpx(string id, string type, IReadOnlyList<SondeFrame> frames)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
            sb.AppendLine("<gpx version=\"1.1\" creator=\"SDRCrew\" xmlns=\"http://www.topografix.com/GPX/1/1\">");
            sb.AppendLine($"<trk><name>{SecurityElement.Escape(id)} {SecurityElement.Escape(type)}</name><trkseg>");
            foreach (var f in WithPosition(frames))
                sb.AppendLine($"<trkpt lat=\"{N(f.Latitude!.Value)}\" lon=\"{N(f.Longitude!.Value)}\"><ele>{N(f.AltitudeM ?? 0, "0.#")}</ele><time>{f.TimeUtc:yyyy-MM-ddTHH:mm:ssZ}</time></trkpt>");
            sb.AppendLine("</trkseg></trk></gpx>");
            return sb.ToString();
        }

        public static string ToCsv(IReadOnlyList<SondeFrame> frames)
        {
            var sb = new StringBuilder();
            sb.AppendLine("time_utc,id,type,frame,lat,lon,alt_m,vel_h_ms,heading_deg,vel_v_ms,sats,temp_c,humidity_pct,pressure_hpa,battery_v,burst_timer_s,freq_mhz");
            string V(double? v, string f = "0.###") => v.HasValue ? v.Value.ToString(f, CultureInfo.InvariantCulture) : "";
            foreach (var f in frames)
                sb.AppendLine(string.Join(",", f.TimeUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture), f.Id, f.Type, f.Frame.ToString(CultureInfo.InvariantCulture),
                    V(f.Latitude, "0.#####"), V(f.Longitude, "0.#####"), V(f.AltitudeM, "0.#"), V(f.VelH), V(f.Heading, "0.#"), V(f.VelV), f.Sats?.ToString(CultureInfo.InvariantCulture) ?? "",
                    V(f.TempC, "0.#"), V(f.Humidity, "0.#"), V(f.PressureHpa, "0.##"), V(f.Battery, "0.##"), f.BurstKillSeconds?.ToString(CultureInfo.InvariantCulture) ?? "", f.FrequencyMHz.ToString("0.000", CultureInfo.InvariantCulture)));
            return sb.ToString();
        }
    }
}
