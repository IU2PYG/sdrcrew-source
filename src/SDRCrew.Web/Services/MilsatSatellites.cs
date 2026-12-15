using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SDRCrew.Web.Services
{
    /// <summary>A geostationary satellite that carries UHF (243-270 MHz) transponders. Longitude in degrees, east positive.</summary>
    public sealed record MilsatSat(string Name, double LonDeg, string Family);

    /// <summary>Where a satellite is seen from the listener's grid square.</summary>
    public sealed record MilsatSighting(MilsatSat Sat, double ElevationDeg, double AzimuthDeg, bool Exact)
    {
        public bool Visible => ElevationDeg > 0;
        public string Text => $"{Sat.Name} ({FormatLon(Sat.LonDeg)}) " +
            (Visible ? $"el {ElevationDeg:0}° az {AzimuthDeg:0}°" : Loc.T("sotto l'orizzonte", "below the horizon"));
        private static string FormatLon(double l) => Math.Abs(l).ToString("0.0", CultureInfo.InvariantCulture) + "°" + (l >= 0 ? "E" : "W");
    }

    /// <summary>
    /// Which satellite is probably behind a UHF frequency, and whether it can be seen from the listener's own locator.
    /// Positions: satellitenwelt.de (uhfmilsat) and Matt Blaze's page; the satellites drift and get relocated, so treat the
    /// longitudes as approximate. Skynet 5 transponder frequencies come from satellitenwelt.de/UHF-Satcom.com; for the US plans the
    /// active transponder per channel is not public, so every US satellite that is above the horizon is listed as a candidate.
    /// </summary>
    public static class MilsatSatellites
    {
        public static readonly MilsatSat[] Us =
        {
            new("FLTSATCOM F8", -15.1, "US"), new("UFO F7", -22.4, "US"), new("UFO F2", 29.1, "US"),
            new("UFO F10", 72.4, "US"), new("UFO F11", 71.3, "US"), new("UFO F8", 171.8, "US"),
            new("UFO F4", -177.8, "US"), new("UFO F5", -99.8, "US"), new("UFO F6", -105.1, "US"),
        };

        public static readonly MilsatSat Skynet5A = new("Skynet 5A", 6.0, "Skynet");
        public static readonly MilsatSat Skynet5B = new("Skynet 5B", 24.8, "Skynet");
        public static readonly MilsatSat Skynet5C = new("Skynet 5C", -17.8, "Skynet");
        public static readonly MilsatSat Skynet5D = new("Skynet 5D", 52.8, "Skynet");

        public static IEnumerable<MilsatSat> All => Us.Concat(new[] { Skynet5A, Skynet5B, Skynet5C, Skynet5D });

        // 38 kHz / 8 kHz transponder centre frequencies (MHz) of the Skynet 5 family, current and past.
        private static readonly (MilsatSat Sat, double[] Mhz)[] SkynetTp =
        {
            (Skynet5A, new[] { 245.850, 245.800, 249.480, 249.530, 249.840, 249.880, 250.230, 250.300, 251.200, 253.700, 257.600, 261.100 }),
            (Skynet5B, new[] { 245.200, 247.380, 250.140, 249.850, 250.160, 249.500, 250.100, 249.550, 251.250, 254.830, 257.900, 261.200 }),
            (Skynet5C, new[] { 245.800, 249.830, 249.900, 249.920, 249.450, 250.230, 250.190, 254.075, 256.600, 261.280 }),
            (Skynet5D, new[] { 245.900, 247.380, 250.150, 249.950, 250.050, 249.930, 251.100, 253.400, 254.730, 256.450, 257.700, 260.900, 262.000 }),
        };

        /// <summary>Elevation/azimuth of a geostationary satellite from a point on the ground (standard GEO formula).</summary>
        public static (double El, double Az) Look(double satLonDeg, double latDeg, double lonDeg)
        {
            const double Re = 6378.137, Rg = 42164.0;
            double phi = latDeg * Math.PI / 180, dl = (satLonDeg - lonDeg) * Math.PI / 180;
            double cg = Math.Cos(phi) * Math.Cos(dl);
            double r = Math.Sqrt(Re * Re + Rg * Rg - 2 * Re * Rg * cg);
            double el = Math.Atan2(cg - Re / Rg, Math.Sqrt(1 - cg * cg)) * 180 / Math.PI;
            double v = Math.Abs(Math.Sin(phi)) < 1e-9 ? Math.PI / 2 * Math.Sign(dl) : Math.Atan(Math.Tan(dl) / Math.Sin(phi));
            double azDeg = v * 180 / Math.PI;
            // azimuth from north, clockwise: a northern observer looks south, a southern one north
            azDeg = latDeg >= 0 ? 180 - azDeg : -azDeg;
            return (el, ((azDeg % 360) + 360) % 360);
        }

        /// <summary>Candidate satellites for a frequency, most specific first, as seen from the given position.</summary>
        public static List<MilsatSighting> Candidates(double mhz, double latDeg, double lonDeg)
        {
            var exact = SkynetTp.Where(t => t.Mhz.Any(f => Math.Abs(f - mhz) <= 0.010)).Select(t => t.Sat).ToList();
            IEnumerable<MilsatSat> sats = exact.Count > 0 ? exact : Us;
            return sats.Select(s => { var (el, az) = Look(s.LonDeg, latDeg, lonDeg); return new MilsatSighting(s, el, az, exact.Count > 0); })
                       .OrderByDescending(x => x.Visible).ThenByDescending(x => x.ElevationDeg).ToList();
        }
    }
}
