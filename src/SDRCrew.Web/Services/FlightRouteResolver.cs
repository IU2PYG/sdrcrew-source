using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services
{
    /// <summary>The route of a flight in progress. Declared = the usual route of the callsign, confirmed by the aircraft's real position;
    /// otherwise rebuilt from the aircraft's own track (departure airport) and its descent (destination, estimated).</summary>
    public record ResolvedRoute(string Airline, AirportPoint? Origin, AirportPoint? Destination, bool Declared, bool DestinationEstimated, RouteDetail? Usual);

    /// <summary>
    /// adsbdb.com only knows the route a callsign normally flies; on the day the aircraft may do something else. This checks the declared route
    /// against the real position and, when it does not fit, works the route out from today's track: the airport the aircraft took off from
    /// and, while it descends, the airport it is lining up on. Airports: OurAirports (public domain), embedded.
    /// </summary>
    public static class FlightRouteResolver
    {
        private sealed record Airport(string Icao, string Iata, string Name, string City, string Country, double Lat, double Lon, char Size);

        private static readonly Lazy<List<Airport>> Airports = new(Load);

        private static List<Airport> Load()
        {
            var list = new List<Airport>();
            try
            {
                using var s = typeof(FlightRouteResolver).Assembly.GetManifestResourceStream("SDRCrew.Web.Services.Data.airports.tsv");
                if (s == null) return list;
                using var r = new StreamReader(s);
                string? line;
                while ((line = r.ReadLine()) != null)
                {
                    var f = line.Split('\t');
                    if (f.Length < 8) continue;
                    list.Add(new Airport(f[0], f[1], f[2], f[3], CountryName(f[4]), double.Parse(f[5], CultureInfo.InvariantCulture), double.Parse(f[6], CultureInfo.InvariantCulture), f[7][0]));
                }
            }
            catch { /* no airport table: only the declared route is available */ }
            return list;
        }

        private static string CountryName(string iso)
        {
            try { return new RegionInfo(iso).DisplayName; } catch { return iso; }
        }

        private static AirportPoint ToPoint(Airport a) => new(a.Icao, a.Iata, a.Name, a.City, a.Country, a.Lat, a.Lon);

        private static double Bearing(double lat1, double lon1, double lat2, double lon2)
        {
            const double d = Math.PI / 180;
            var y = Math.Sin((lon2 - lon1) * d) * Math.Cos(lat2 * d);
            var x = Math.Cos(lat1 * d) * Math.Sin(lat2 * d) - Math.Sin(lat1 * d) * Math.Cos(lat2 * d) * Math.Cos((lon2 - lon1) * d);
            return (Math.Atan2(y, x) / d + 360) % 360;
        }

        public static async Task<ResolvedRoute?> ResolveAsync(string hex, string callsign, LiveFlight? live)
        {
            RouteDetail? declared = null;
            if (callsign.Length > 0)
                try { declared = await AircraftInfoService.GetRouteDetailAsync(callsign); } catch { }

            if (live?.Lat is not double lat || live.Lon is not double lon || live.OnGround)
                return declared == null ? null : new ResolvedRoute(declared.Airline, declared.Origin, declared.Destination, true, false, declared);

            // where did today's leg start?
            Airport? origin = null;
            if (hex.Length == 6)
            {
                var trace = await AircraftInfoService.GetFullTraceAsync(hex);
                var g = -1;
                for (var i = 0; i < trace.Count; i++) if (trace[i].Ground) g = i;
                if (g >= 0 && g < trace.Count - 1)
                    origin = Nearest(trace[g].Lat, trace[g].Lon, 12);
            }

            if (declared != null && AircraftInfoService.RouteFits(declared, lat, lon, live.TrackDeg)
                && (origin == null || AircraftInfoService.DistanceKm(origin.Lat, origin.Lon, declared.Origin.Lat, declared.Origin.Lon) < 40))
                return new ResolvedRoute(declared.Airline, declared.Origin, declared.Destination, true, false, declared);

            // the declared route does not match today's flight: rebuild it
            Airport? dest = null;
            if (live.TrackDeg is double track && live.AltitudeFt is double alt && live.ClimbFtMin is double vr && vr < -300 && alt < 20000)
                dest = LiningUp(lat, lon, track, alt, origin);

            if (origin == null && dest == null) return null;
            return new ResolvedRoute(declared?.Airline ?? "", origin == null ? null : ToPoint(origin), dest == null ? null : ToPoint(dest), false, dest != null, declared);
        }

        private static Airport? Nearest(double lat, double lon, double maxKm)
        {
            Airport? best = null; var bestD = maxKm;
            foreach (var a in Airports.Value)
            {
                if (Math.Abs(a.Lat - lat) > 0.5) continue;
                var d = AircraftInfoService.DistanceKm(lat, lon, a.Lat, a.Lon);
                if (d < bestD) { bestD = d; best = a; }
            }
            return best;
        }

        // The airport straight ahead of a descending aircraft, within the distance it can still cover while coming down.
        private static Airport? LiningUp(double lat, double lon, double track, double altFt, Airport? origin)
        {
            var maxKm = altFt / 1000 * 6 + 40;
            Airport? best = null; var bestScore = double.MaxValue;
            foreach (var a in Airports.Value)
            {
                if (origin != null && a.Icao == origin.Icao) continue;
                if (Math.Abs(a.Lat - lat) > 2) continue;
                var dist = AircraftInfoService.DistanceKm(lat, lon, a.Lat, a.Lon);
                if (dist > maxKm) continue;
                var diff = Math.Abs(((Bearing(lat, lon, a.Lat, a.Lon) - track + 540) % 360) - 180);
                var low = altFt < 6000;   // on the approach the aircraft turns towards the runway
                if (diff > (low ? 70 : dist > 25 ? 25 : 50)) continue;
                var cross = dist * Math.Sin(diff * Math.PI / 180);
                if (cross > (low ? 25 : 12)) continue;
                var score = cross + a.Size switch { 'l' => 0, 'm' => 4, _ => 12 };
                if (score < bestScore) { bestScore = score; best = a; }
            }
            return best;
        }
    }
}
