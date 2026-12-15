using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Models
{
    public class Aircraft
    {
        public string Icao { get; set; } = "";
        public string? Callsign { get; set; }
        public double? Lat { get; set; }
        public double? Lon { get; set; }
        public int? AltitudeFt { get; set; }
        public double? GroundSpeedKt { get; set; }
        public double? TrackDeg { get; set; }
        public int? VerticalRateFpm { get; set; }
        public DateTime FirstSeenUtc { get; set; } = DateTime.UtcNow;
        public DateTime LastSeenUtc { get; set; }
        public int MessageCount { get; set; }

        // ---- what the transponder says besides position and speed ----
        /// <summary>Mode A identity code, four octal digits ("7700"), from DF5/DF21 replies or an extended squitter status message.</summary>
        public string? Squawk { get; set; }
        /// <summary>Emitter category: "A3" + its name (large aircraft, helicopter, glider, surface vehicle...).</summary>
        public string? Category { get; set; }
        public bool? OnGround { get; set; }
        /// <summary>Heading (degrees) from an airspeed/heading velocity message, or from a Comm-B report.</summary>
        public double? HeadingDeg { get; set; }
        public double? IasKt { get; set; }
        public double? TasKt { get; set; }
        public double? Mach { get; set; }
        /// <summary>GNSS height minus barometric altitude, feet.</summary>
        public int? GnssBaroDiffFt { get; set; }
        /// <summary>Altitude the autopilot / FMS is set to (target state message or Comm-B BDS 4,0), feet.</summary>
        public int? SelectedAltitudeFt { get; set; }
        public double? BaroSettingHpa { get; set; }
        public double? SelectedHeadingDeg { get; set; }
        /// <summary>Autopilot modes engaged, e.g. "AP VNAV LNAV".</summary>
        public string? AutopilotModes { get; set; }
        public double? RollDeg { get; set; }
        /// <summary>Emergency / priority status of an aircraft status message ("General emergency", "Minimum fuel"...).</summary>
        public string? Emergency { get; set; }
        /// <summary>ADS-B version the transponder declares (0, 1, 2).</summary>
        public int? AdsbVersion { get; set; }
        /// <summary>Where the data comes from: "ADS-B (transponder)", "ADS-B (non-transponder)", "TIS-B", "ADS-R", "Mode S replies only".</summary>
        public string? Source { get; set; }
        public bool Alert { get; set; }
        public bool Spi { get; set; }
        /// <summary>An ACAS (TCAS) message was heard from this aircraft (DF0 / DF16).</summary>
        public bool Acas { get; set; }
        /// <summary>Messages heard from this aircraft, by downlink format (index = DF).</summary>
        public int[] DfCounts { get; set; } = new int[32];

        /// <summary>Recent resolved positions, oldest first (capped) - drawn as a trail by the UI.</summary>
        public List<TrailPoint> Trail { get; set; } = new();

        /// <summary>Independent copy for handing to another thread (the live object is mutated under lock).</summary>
        public Aircraft Snapshot() => new()
        {
            Icao = Icao, Callsign = Callsign, Lat = Lat, Lon = Lon, AltitudeFt = AltitudeFt,
            GroundSpeedKt = GroundSpeedKt, TrackDeg = TrackDeg, VerticalRateFpm = VerticalRateFpm,
            FirstSeenUtc = FirstSeenUtc, LastSeenUtc = LastSeenUtc, MessageCount = MessageCount,
            Squawk = Squawk, Category = Category, OnGround = OnGround, HeadingDeg = HeadingDeg, IasKt = IasKt, TasKt = TasKt, Mach = Mach,
            GnssBaroDiffFt = GnssBaroDiffFt, SelectedAltitudeFt = SelectedAltitudeFt, BaroSettingHpa = BaroSettingHpa, SelectedHeadingDeg = SelectedHeadingDeg,
            AutopilotModes = AutopilotModes, RollDeg = RollDeg, Emergency = Emergency, AdsbVersion = AdsbVersion, Source = Source,
            Alert = Alert, Spi = Spi, Acas = Acas, DfCounts = (int[])DfCounts.Clone(),
            Trail = new List<TrailPoint>(Trail),
        };

        // Even/odd CPR frames are kept until a matching pair can be resolved into a global
        // position; both must be less than ~10s apart (spec: CPR pairs decode to ambiguous
        // positions once the aircraft has moved too far between the two frames).
        internal CprFrame? EvenFrame { get; set; }
        internal CprFrame? OddFrame { get; set; }
    }

    public readonly record struct TrailPoint(double Lat, double Lon, DateTime TimeUtc);

    internal class CprFrame
    {
        public int LatCpr { get; set; }
        public int LonCpr { get; set; }
        public DateTime ReceivedUtc { get; set; }
    }
}
