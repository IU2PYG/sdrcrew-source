using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services
{
    // Decodes the Mode S downlink messages a transponder sends (ICAO Annex 10 vol. IV, RTCA DO-260B):
    //   DF11  all-call reply (the aircraft announces itself and its capability)
    //   DF17  extended squitter from a transponder: identification and category (TC 1-4), surface position (TC 5-8), airborne position with barometric
    //         altitude (TC 9-18) or GNSS height (TC 20-22), velocity in all four subtypes (TC 19), aircraft status with emergency state and squawk (TC 28),
    //         target state (TC 29), operational status / ADS-B version (TC 31), altitude-only squitter (TC 0)
    //   DF18  the same from a non-transponder source, TIS-B and ADS-R rebroadcasts
    //   DF0 / DF16  ACAS (TCAS) air-to-air surveillance and coordination (altitude)
    //   DF4 / DF5   replies to a radar interrogation: altitude / Mode A identity (squawk), flight status (on the ground, alert, SPI)
    //   DF20 / DF21 the same with a 56-bit Comm-B message: BDS 1,0 / 2,0 (callsign) / 3,0 / 4,0 / 5,0 / 6,0 recognised
    // The demodulator (ModeSDemodulator) has already checked the CRC; for the replies whose parity carries the address it has put the address in the last
    // three bytes of the frame.
    public static class ModeSDecoder
    {
        public readonly struct ParsedMessage
        {
            public string Icao { get; init; }
            public int TypeCode { get; init; }
            public int DownlinkFormat { get; init; }
            /// <summary>"ADS-B (transponder)", "ADS-B (non-transponder)", "TIS-B", "ADS-R", "Mode S replies only"...</summary>
            public string? Source { get; init; }
            public string? Callsign { get; init; }
            public string? Category { get; init; }
            public int? AltitudeFt { get; init; }
            /// <summary>True when the altitude is GNSS height above the ellipsoid (TC 20-22), not pressure altitude.</summary>
            public bool AltitudeIsGnss { get; init; }
            public bool? CprIsOdd { get; init; }
            public int? CprLat17 { get; init; }
            public int? CprLon17 { get; init; }
            public bool CprSurface { get; init; }
            public double? GroundSpeedKt { get; init; }
            public double? TrackDeg { get; init; }
            public int? VerticalRateFpm { get; init; }
            public string? Squawk { get; init; }
            public bool? OnGround { get; init; }
            public double? HeadingDeg { get; init; }
            public double? IasKt { get; init; }
            public double? TasKt { get; init; }
            public double? Mach { get; init; }
            public int? GnssBaroDiffFt { get; init; }
            public int? SelectedAltitudeFt { get; init; }
            public double? BaroSettingHpa { get; init; }
            public double? SelectedHeadingDeg { get; init; }
            public string? AutopilotModes { get; init; }
            public double? RollDeg { get; init; }
            public string? Emergency { get; init; }
            public int? AdsbVersion { get; init; }
            public bool Alert { get; init; }
            public bool Spi { get; init; }
            public bool Acas { get; init; }
        }

        public static ParsedMessage? Parse(byte[] bytes)
        {
            if (bytes.Length < 7) return null;
            var df = (bytes[0] >> 3) & 0x1F;
            var longFrame = bytes.Length >= 14;

            switch (df)
            {
                case 17:
                case 18:
                    return longFrame ? ParseExtendedSquitter(bytes, df) : null;
                case 11:
                    return new ParsedMessage { Icao = Hex(bytes, 1), DownlinkFormat = 11, Source = SourceReplies };
                case 0:
                {
                    if (bytes.Length < 7) return null;
                    var ground = Bits(bytes, 6, 1) == 1;
                    return new ParsedMessage { Icao = Hex(bytes, bytes.Length - 3), DownlinkFormat = 0, Source = SourceReplies, AltitudeFt = Altitude13(bytes), OnGround = ground, Acas = true };
                }
                case 16:
                {
                    if (!longFrame) return null;
                    var ground = Bits(bytes, 6, 1) == 1;
                    return new ParsedMessage { Icao = Hex(bytes, bytes.Length - 3), DownlinkFormat = 16, Source = SourceReplies, AltitudeFt = Altitude13(bytes), OnGround = ground, Acas = true };
                }
                case 4:
                case 20:
                {
                    if (df == 20 && !longFrame) return null;
                    var (ground, alert, spi) = FlightStatus((int)Bits(bytes, 6, 3));
                    var comm = df == 20 ? CommB(bytes) : default;
                    return Merge(new ParsedMessage { Icao = Hex(bytes, bytes.Length - 3), DownlinkFormat = df, Source = SourceReplies, AltitudeFt = Altitude13(bytes), OnGround = ground, Alert = alert, Spi = spi }, comm);
                }
                case 5:
                case 21:
                {
                    if (df == 21 && !longFrame) return null;
                    var (ground, alert, spi) = FlightStatus((int)Bits(bytes, 6, 3));
                    var comm = df == 21 ? CommB(bytes) : default;
                    return Merge(new ParsedMessage { Icao = Hex(bytes, bytes.Length - 3), DownlinkFormat = df, Source = SourceReplies, Squawk = Squawk13(bytes), OnGround = ground, Alert = alert, Spi = spi }, comm);
                }
                default:
                    return null;
            }
        }

        private static string SourceReplies => Loc.T("Solo risposte Mode S", "Mode S replies only");

        // ------------------------------------------------------------------------------------------------ extended squitter (DF17 / DF18)

        private static ParsedMessage? ParseExtendedSquitter(byte[] bytes, int df)
        {
            var icao = Hex(bytes, 1);
            var cf = (int)Bits(bytes, 6, 3);                // DF17: capability; DF18: control field
            string source;
            if (df == 17) source = Loc.T("ADS-B (transponder)", "ADS-B (transponder)");
            else source = cf switch
            {
                0 or 1 => Loc.T("ADS-B (non transponder)", "ADS-B (non-transponder)"),
                2 or 3 or 5 => "TIS-B",
                6 => "ADS-R",
                _ => "DF18",
            };
            if (df == 18 && cf == 7) return null;           // reserved
            if (df == 18 && (cf == 5 || cf == 1)) icao = "~" + icao;       // address that is not an ICAO address: kept apart from real ones

            var tc = (int)Bits(bytes, 33, 5);

            if (tc >= 1 && tc <= 4)
            {
                var ca = (int)Bits(bytes, 38, 3);
                return new ParsedMessage { Icao = icao, DownlinkFormat = df, TypeCode = tc, Source = source, Callsign = Callsign(bytes, 41), Category = CategoryText(tc, ca) };
            }

            if (tc >= 5 && tc <= 8)
            {
                var mov = (int)Bits(bytes, 38, 7);
                var trackValid = Bits(bytes, 45, 1) == 1;
                var track = Bits(bytes, 46, 7) * 360.0 / 128;
                return new ParsedMessage
                {
                    Icao = icao, DownlinkFormat = df, TypeCode = tc, Source = source, OnGround = true, CprSurface = true,
                    GroundSpeedKt = SurfaceSpeed(mov), TrackDeg = trackValid ? track : null,
                    CprIsOdd = Bits(bytes, 54, 1) == 1, CprLat17 = (int)Bits(bytes, 55, 17), CprLon17 = (int)Bits(bytes, 72, 17),
                };
            }

            if ((tc >= 9 && tc <= 18) || (tc >= 20 && tc <= 22))
            {
                var gnss = tc >= 20;
                var ac12 = (int)Bits(bytes, 41, 12);
                int? alt = gnss ? (int)Math.Round(ac12 * 3.28084) : Altitude12(ac12);
                return new ParsedMessage
                {
                    Icao = icao, DownlinkFormat = df, TypeCode = tc, Source = source, AltitudeFt = alt, AltitudeIsGnss = gnss, OnGround = false,
                    CprIsOdd = Bits(bytes, 54, 1) == 1, CprLat17 = (int)Bits(bytes, 55, 17), CprLon17 = (int)Bits(bytes, 72, 17),
                };
            }

            if (tc == 0)
            {
                // old / limited transponders: barometric altitude and nothing else
                return new ParsedMessage { Icao = icao, DownlinkFormat = df, TypeCode = 0, Source = source, AltitudeFt = Altitude12((int)Bits(bytes, 41, 12)) };
            }

            if (tc == 19) return Velocity(bytes, icao, df, source);

            if (tc == 28)
            {
                var sub = (int)Bits(bytes, 38, 3);
                if (sub == 1)
                {
                    var es = (int)Bits(bytes, 41, 3);
                    var squawk = Squawk13Raw((int)Bits(bytes, 44, 13));
                    return new ParsedMessage { Icao = icao, DownlinkFormat = df, TypeCode = 28, Source = source, Squawk = squawk, Emergency = EmergencyText(es) };
                }
                // subtype 2: ACAS resolution advisory broadcast
                return new ParsedMessage { Icao = icao, DownlinkFormat = df, TypeCode = 28, Source = source, Acas = sub == 2 };
            }

            if (tc == 29) return TargetState(bytes, icao, df, source);

            if (tc == 31)
            {
                var version = (int)Bits(bytes, 73, 3);
                return new ParsedMessage { Icao = icao, DownlinkFormat = df, TypeCode = 31, Source = source, AdsbVersion = version <= 2 ? version : null };
            }

            return new ParsedMessage { Icao = icao, DownlinkFormat = df, TypeCode = tc, Source = source };
        }

        private static ParsedMessage Velocity(byte[] bytes, string icao, int df, string source)
        {
            var sub = (int)Bits(bytes, 38, 3);
            // vertical rate and the difference between GNSS and barometric height are the same in all subtypes
            var svr = Bits(bytes, 69, 1);
            var vr = (int)Bits(bytes, 70, 9);
            int? vrate = vr == 0 ? null : (vr - 1) * 64 * (svr == 1 ? -1 : 1);
            var sd = Bits(bytes, 81, 1);
            var dv = (int)Bits(bytes, 82, 7);
            int? diff = dv == 0 ? null : (dv - 1) * 25 * (sd == 1 ? -1 : 1);

            if (sub == 1 || sub == 2)
            {
                var signEw = Bits(bytes, 46, 1);
                var vEw = (int)Bits(bytes, 47, 10);
                var signNs = Bits(bytes, 57, 1);
                var vNs = (int)Bits(bytes, 58, 10);
                if (vEw == 0 || vNs == 0) return new ParsedMessage { Icao = icao, DownlinkFormat = df, TypeCode = 19, Source = source, VerticalRateFpm = vrate, GnssBaroDiffFt = diff };

                var multiplier = sub == 2 ? 4 : 1;     // subtype 2 = supersonic, 4x resolution
                var velEw = (vEw - 1) * multiplier * (signEw == 1 ? -1 : 1);
                var velNs = (vNs - 1) * multiplier * (signNs == 1 ? -1 : 1);
                var speed = Math.Sqrt((double)velEw * velEw + (double)velNs * velNs);
                var track = Math.Atan2(velEw, velNs) * 180.0 / Math.PI;
                if (track < 0) track += 360;
                return new ParsedMessage { Icao = icao, DownlinkFormat = df, TypeCode = 19, Source = source, GroundSpeedKt = speed, TrackDeg = track, VerticalRateFpm = vrate, GnssBaroDiffFt = diff };
            }

            if (sub == 3 || sub == 4)
            {
                // airspeed and heading (the aircraft has no usable GNSS velocity): heading, then IAS or TAS
                var hdgValid = Bits(bytes, 46, 1) == 1;
                var heading = Bits(bytes, 47, 10) * 360.0 / 1024;
                var isTas = Bits(bytes, 57, 1) == 1;
                var asRaw = (int)Bits(bytes, 58, 10);
                double? speed = asRaw == 0 ? null : (asRaw - 1) * (sub == 4 ? 4 : 1);
                return new ParsedMessage
                {
                    Icao = icao, DownlinkFormat = df, TypeCode = 19, Source = source,
                    HeadingDeg = hdgValid ? heading : null, IasKt = isTas ? null : speed, TasKt = isTas ? speed : null,
                    VerticalRateFpm = vrate, GnssBaroDiffFt = diff,
                };
            }

            return new ParsedMessage { Icao = icao, DownlinkFormat = df, TypeCode = 19, Source = source };
        }

        // Target state and status (DO-260B, subtype 1): what the autopilot / FMS has selected.
        private static ParsedMessage TargetState(byte[] bytes, string icao, int df, string source)
        {
            var sub = (int)Bits(bytes, 38, 2);
            if (sub != 1) return new ParsedMessage { Icao = icao, DownlinkFormat = df, TypeCode = 29, Source = source };
            var selAlt = (int)Bits(bytes, 42, 11);
            var baro = (int)Bits(bytes, 53, 9);
            var hdgValid = Bits(bytes, 62, 1) == 1;
            var hdg = Bits(bytes, 63, 9) * 360.0 / 512;
            var modesValid = Bits(bytes, 79, 1) == 1;
            var modes = new List<string>();
            if (modesValid)
            {
                if (Bits(bytes, 80, 1) == 1) modes.Add("AP");
                if (Bits(bytes, 81, 1) == 1) modes.Add("VNAV");
                if (Bits(bytes, 82, 1) == 1) modes.Add("ALT HOLD");
                if (Bits(bytes, 84, 1) == 1) modes.Add("APPR");
                if (Bits(bytes, 86, 1) == 1) modes.Add("LNAV");
            }
            return new ParsedMessage
            {
                Icao = icao, DownlinkFormat = df, TypeCode = 29, Source = source,
                SelectedAltitudeFt = selAlt == 0 ? null : (selAlt - 1) * 32,
                BaroSettingHpa = baro == 0 ? null : 800 + (baro - 1) * 0.8,
                SelectedHeadingDeg = hdgValid ? hdg : null,
                AutopilotModes = modes.Count > 0 ? string.Join(" ", modes) : null,
            };
        }

        // ------------------------------------------------------------------------------------------------ Comm-B (DF20 / DF21)

        private static ParsedMessage CommB(byte[] bytes)
        {
            var mb = new byte[7];
            Array.Copy(bytes, 4, mb, 0, 7);
            var first = mb[0];

            // BDS 2,0: aircraft identification
            if (first == 0x20)
            {
                var cs = CallsignStrict(mb);
                if (cs != null) return new ParsedMessage { Callsign = cs };
            }
            // BDS 3,0: ACAS active resolution advisory
            if (first == 0x30) return new ParsedMessage { Acas = true };
            // BDS 1,0: data link capability report (reserved bits 10-14 must be zero)
            if (first == 0x10 && MbBits(mb, 10, 5) == 0) return new ParsedMessage();

            // 4,0 / 5,0 / 6,0 have no register number in the message: believed only when exactly one of them is plausible
            var b40 = Bds40(mb); var b50 = Bds50(mb); var b60 = Bds60(mb);
            var valid = (b40 != null ? 1 : 0) + (b50 != null ? 1 : 0) + (b60 != null ? 1 : 0);
            if (valid == 1) return b40 ?? b50 ?? b60 ?? default;
            return default;
        }

        private static ParsedMessage? Bds40(byte[] mb)
        {
            bool Status(int bit, int from, int len) => MbBits(mb, bit, 1) == 1 || MbBits(mb, from, len) == 0;
            if (!Status(1, 2, 12) || !Status(14, 15, 12) || !Status(27, 28, 12) || !Status(48, 49, 3) || !Status(54, 55, 2)) return null;
            if (MbBits(mb, 40, 8) != 0 || MbBits(mb, 52, 2) != 0) return null;
            int? mcp = MbBits(mb, 1, 1) == 1 ? (int)MbBits(mb, 2, 12) * 16 : null;
            int? fms = MbBits(mb, 14, 1) == 1 ? (int)MbBits(mb, 15, 12) * 16 : null;
            double? baro = MbBits(mb, 27, 1) == 1 ? 800 + MbBits(mb, 28, 12) * 0.1 : null;
            if (mcp == null && fms == null && baro == null) return null;
            if (mcp > 50000 || fms > 50000) return null;
            if (baro != null && (baro < 900 || baro > 1100)) return null;
            var sel = mcp ?? fms;
            var modes = new List<string>();
            if (MbBits(mb, 48, 1) == 1)
            {
                if (MbBits(mb, 49, 1) == 1) modes.Add("VNAV");
                if (MbBits(mb, 50, 1) == 1) modes.Add("ALT HOLD");
                if (MbBits(mb, 51, 1) == 1) modes.Add("APPR");
            }
            return new ParsedMessage { SelectedAltitudeFt = sel, BaroSettingHpa = baro, AutopilotModes = modes.Count > 0 ? string.Join(" ", modes) : null };
        }

        private static ParsedMessage? Bds50(byte[] mb)
        {
            bool Status(int bit, int from, int len) => MbBits(mb, bit, 1) == 1 || MbBits(mb, from, len) == 0;
            if (!Status(1, 2, 10) || !Status(12, 13, 11) || !Status(24, 25, 10) || !Status(35, 36, 10) || !Status(46, 47, 10)) return null;
            double? roll = MbBits(mb, 1, 1) == 1 ? Signed(MbBits(mb, 2, 10), 10) * 45.0 / 256 : null;
            double? gs = MbBits(mb, 24, 1) == 1 ? MbBits(mb, 25, 10) * 2.0 : null;
            double? tas = MbBits(mb, 46, 1) == 1 ? MbBits(mb, 47, 10) * 2.0 : null;
            double? track = MbBits(mb, 12, 1) == 1 ? Signed(MbBits(mb, 13, 11), 11) * 90.0 / 512 : null;
            if (roll == null && gs == null && tas == null && track == null) return null;
            if (roll is double r && Math.Abs(r) > 50) return null;
            if (gs is double g && (g < 20 || g > 700)) return null;
            if (tas is double t && (t < 20 || t > 700)) return null;
            if (gs != null && tas != null && Math.Abs(gs.Value - tas.Value) > 200) return null;
            if (track is double tr && tr < 0) track = tr + 360;
            return new ParsedMessage { RollDeg = roll, GroundSpeedKt = gs, TasKt = tas, TrackDeg = track };
        }

        private static ParsedMessage? Bds60(byte[] mb)
        {
            bool Status(int bit, int from, int len) => MbBits(mb, bit, 1) == 1 || MbBits(mb, from, len) == 0;
            if (!Status(1, 2, 11) || !Status(13, 14, 10) || !Status(24, 25, 10) || !Status(35, 36, 10) || !Status(46, 47, 10)) return null;
            double? hdg = MbBits(mb, 1, 1) == 1 ? Signed(MbBits(mb, 2, 11), 11) * 90.0 / 512 : null;
            double? ias = MbBits(mb, 13, 1) == 1 ? MbBits(mb, 14, 10) : null;
            double? mach = MbBits(mb, 24, 1) == 1 ? MbBits(mb, 25, 10) * 2.048 / 512 : null;
            double? bvr = MbBits(mb, 35, 1) == 1 ? Signed(MbBits(mb, 36, 10), 10) * 32 : null;
            double? ivr = MbBits(mb, 46, 1) == 1 ? Signed(MbBits(mb, 47, 10), 10) * 32 : null;
            if (hdg == null && ias == null && mach == null && bvr == null && ivr == null) return null;
            if (ias is double i && (i < 30 || i > 500)) return null;
            if (mach is double m && (m < 0.1 || m > 1.0)) return null;
            if (bvr is double b && Math.Abs(b) > 6000) return null;
            if (ivr is double v && Math.Abs(v) > 6000) return null;
            if (hdg is double h && h < 0) hdg = h + 360;
            int? vrate = bvr != null ? (int)bvr : ivr != null ? (int)ivr : null;
            return new ParsedMessage { HeadingDeg = hdg, IasKt = ias, Mach = mach, VerticalRateFpm = vrate };
        }

        // keeps the identity fields of the base message and adds what the Comm-B register gave
        private static ParsedMessage Merge(ParsedMessage a, ParsedMessage c) => new()
        {
            Icao = a.Icao, TypeCode = a.TypeCode, DownlinkFormat = a.DownlinkFormat, Source = a.Source, AltitudeFt = a.AltitudeFt, Squawk = a.Squawk,
            OnGround = a.OnGround, Alert = a.Alert, Spi = a.Spi, Acas = a.Acas || c.Acas,
            Callsign = c.Callsign, GroundSpeedKt = c.GroundSpeedKt, TrackDeg = c.TrackDeg, VerticalRateFpm = c.VerticalRateFpm, HeadingDeg = c.HeadingDeg,
            IasKt = c.IasKt, TasKt = c.TasKt, Mach = c.Mach, SelectedAltitudeFt = c.SelectedAltitudeFt, BaroSettingHpa = c.BaroSettingHpa,
            AutopilotModes = c.AutopilotModes, RollDeg = c.RollDeg,
        };

        // ------------------------------------------------------------------------------------------------ fields

        // Flight status of DF4/5/20/21: (on the ground?, alert, SPI)
        private static (bool? Ground, bool Alert, bool Spi) FlightStatus(int fs) => fs switch
        {
            0 => (false, false, false),
            1 => (true, false, false),
            2 => (false, true, false),
            3 => (true, true, false),
            4 => ((bool?)null, true, true),
            5 => ((bool?)null, false, true),
            _ => ((bool?)null, false, false),
        };

        private static string Hex(byte[] b, int index) => $"{b[index]:X2}{b[index + 1]:X2}{b[index + 2]:X2}";

        /// <summary>The 13-bit altitude field of DF0/4/16/20 (message bits 20-32): 25 ft steps with the Q bit, or the Gillham (Gray) code of older transponders.</summary>
        private static int? Altitude13(byte[] bytes)
        {
            var field = (int)Bits(bytes, 20, 13);              // C1 A1 C2 A2 C4 A4 M B1 Q B2 D2 B4 D4
            var m = (field >> 6) & 1;
            var q = (field >> 4) & 1;
            if (field == 0) return null;
            if (m == 1) return null;                           // metric altitude: not used in practice
            if (q == 1)
            {
                var n = ((field & 0x1F80) >> 2) | ((field & 0x20) >> 1) | (field & 0x0F);   // drop M and Q
                return n * 25 - 1000;
            }
            return ModeAcCodes.GillhamAltitude(Slots(field));
        }

        private static int? Altitude12(int ac12)
        {
            if (ac12 == 0) return null;
            if ((ac12 & 0x10) != 0)
            {
                var n = ((ac12 & 0x0FE0) >> 1) | (ac12 & 0x000F);
                return n * 25 - 1000;
            }
            // Gillham: C1 A1 C2 A2 C4 A4 B1 (Q=0) B2 D2 B4 D4 -> the 13-slot order with X (M) = 0
            var field13 = ((ac12 & 0xFC0) << 1) | (ac12 & 0x3F);   // insert the M bit after the 6th bit
            return ModeAcCodes.GillhamAltitude(Slots(field13));
        }

        private static bool[] Slots(int field13)
        {
            var s = new bool[13];
            for (var i = 0; i < 13; i++) s[i] = ((field13 >> (12 - i)) & 1) != 0;
            return s;
        }

        private static string? Squawk13(byte[] bytes) => Squawk13Raw((int)Bits(bytes, 20, 13));

        private static string? Squawk13Raw(int field)
        {
            var sq = ModeAcCodes.PackSquawk(Slots(field));
            return sq.ToString("0000");
        }

        private static string EmergencyText(int state) => state switch
        {
            1 => Loc.T("Emergenza generica", "General emergency"),
            2 => Loc.T("Emergenza medica", "Medical emergency"),
            3 => Loc.T("Carburante minimo", "Minimum fuel"),
            4 => Loc.T("Radio guasta", "No communications"),
            5 => Loc.T("Interferenza illecita (dirottamento)", "Unlawful interference (hijack)"),
            6 => Loc.T("Aereo abbattuto", "Downed aircraft"),
            _ => "",
        };

        private static string? CategoryText(int tc, int ca)
        {
            if (ca == 0) return null;
            return tc switch
            {
                4 => "A" + ca + " " + ca switch
                {
                    1 => Loc.T("leggero (<7 t)", "light (<15,500 lb)"),
                    2 => Loc.T("piccolo (7-34 t)", "small (15,500-75,000 lb)"),
                    3 => Loc.T("grande (34-136 t)", "large (75,000-300,000 lb)"),
                    4 => Loc.T("grande, forte scia (B757)", "large, high vortex (B757)"),
                    5 => Loc.T("pesante (>136 t)", "heavy (>300,000 lb)"),
                    6 => Loc.T("alte prestazioni", "high performance"),
                    _ => Loc.T("elicottero", "rotorcraft"),
                },
                3 => "B" + ca + " " + ca switch
                {
                    1 => Loc.T("aliante", "glider"),
                    2 => Loc.T("aerostato", "lighter than air"),
                    3 => Loc.T("paracadutista", "parachutist"),
                    4 => Loc.T("ultraleggero / deltaplano", "ultralight / hang glider"),
                    6 => Loc.T("drone (UAV)", "UAV"),
                    7 => Loc.T("veicolo spaziale", "space vehicle"),
                    _ => Loc.T("riservato", "reserved"),
                },
                2 => "C" + ca + " " + ca switch
                {
                    1 => Loc.T("veicolo di emergenza a terra", "surface emergency vehicle"),
                    2 => Loc.T("veicolo di servizio a terra", "surface service vehicle"),
                    3 => Loc.T("ostacolo fisso", "fixed obstruction"),
                    4 => Loc.T("ostacolo puntuale", "point obstacle"),
                    5 => Loc.T("gruppo di ostacoli", "cluster obstacle"),
                    6 => Loc.T("ostacolo lineare", "line obstacle"),
                    _ => Loc.T("riservato", "reserved"),
                },
                _ => null,
            };
        }

        // Ground speed from the 7-bit movement field of a surface position message (kt).
        private static double? SurfaceSpeed(int mov)
        {
            if (mov == 0 || mov > 124) return null;
            if (mov == 1) return 0;
            if (mov == 2) return 0.125;
            if (mov <= 8) return 0.25 + (mov - 3) * 0.25;
            if (mov <= 12) return 1 + (mov - 9) * 0.25;
            if (mov <= 38) return 2 + (mov - 13) * 0.5;
            if (mov <= 93) return 15 + (mov - 39);
            if (mov <= 108) return 70 + (mov - 94) * 2;
            if (mov <= 123) return 100 + (mov - 109) * 5;
            return 175;
        }

        private static readonly char[] Charset = BuildCharset();

        private static char[] BuildCharset()
        {
            var c = new char[64];
            for (var i = 0; i < 64; i++) c[i] = '#';
            c[32] = ' ';
            for (var i = 1; i <= 26; i++) c[i] = (char)('A' + i - 1);
            for (var i = 48; i <= 57; i++) c[i] = (char)('0' + i - 48);
            return c;
        }

        // Aircraft identification of an ES message: 8 characters of 6 bits starting at the given message bit.
        private static string Callsign(byte[] bytes, int startBit)
        {
            var chars = new char[8];
            for (var i = 0; i < 8; i++)
            {
                var ch = Charset[(int)Bits(bytes, startBit + i * 6, 6)];
                chars[i] = ch == '#' ? ' ' : ch;
            }
            return new string(chars).TrimEnd();
        }

        // BDS 2,0: the eight characters follow the register number; a code that is not a letter, digit or space means this is not BDS 2,0.
        private static string? CallsignStrict(byte[] mb)
        {
            var chars = new char[8];
            for (var i = 0; i < 8; i++)
            {
                var ch = Charset[(int)MbBits(mb, 9 + i * 6, 6)];
                if (ch == '#') return null;
                chars[i] = ch;
            }
            var s = new string(chars).TrimEnd();
            return s.Length >= 2 ? s : null;
        }

        private static long Signed(ulong value, int bits) => (value & (1UL << (bits - 1))) != 0 ? (long)value - (1L << bits) : (long)value;

        // 1-indexed bit position from the MSB of the whole message (bit 1 = MSB of byte 0).
        private static ulong Bits(byte[] bytes, int startBit1Indexed, int length)
        {
            ulong v = 0;
            for (var i = 0; i < length; i++)
            {
                var pos = startBit1Indexed - 1 + i;
                var bit = (bytes[pos >> 3] >> (7 - (pos & 7))) & 1;
                v = (v << 1) | (uint)bit;
            }
            return v;
        }

        // The same on a 56-bit Comm-B message (MB), bit 1 = MSB of its first byte.
        private static ulong MbBits(byte[] mb, int startBit1Indexed, int length)
        {
            ulong v = 0;
            for (var i = 0; i < length; i++)
            {
                var pos = startBit1Indexed - 1 + i;
                var bit = (mb[pos >> 3] >> (7 - (pos & 7))) & 1;
                v = (v << 1) | (uint)bit;
            }
            return v;
        }

        public static class Cpr
        {
            // Global CPR position decode (ICAO Annex 10 / RTCA DO-260 airborne position
            // algorithm): resolves one even + one odd frame into an unambiguous lat/lon.
            // Returns null if the pair straddles a latitude-zone boundary (NL mismatch) - the
            // spec-defined "cannot resolve" case, caller should just wait for the next pair.
            public static (double Lat, double Lon)? DecodeGlobal(
                int evenLat17, int evenLon17, int oddLat17, int oddLon17, bool mostRecentIsOdd)
            {
                const double dLatEven = 360.0 / 60.0;
                const double dLatOdd = 360.0 / 59.0;

                var j = Math.Floor((59.0 * evenLat17 - 60.0 * oddLat17) / 131072.0 + 0.5);

                var rLatEven = dLatEven * (Mod(j, 60) + evenLat17 / 131072.0);
                var rLatOdd = dLatOdd * (Mod(j, 59) + oddLat17 / 131072.0);
                if (rLatEven >= 270) rLatEven -= 360;
                if (rLatOdd >= 270) rLatOdd -= 360;

                if (Nl(rLatEven) != Nl(rLatOdd)) return null;

                // The most recently received frame's own CPR format determines which
                // rlat/n solution is reported (the other frame only contributed to solving j).
                double lat, lon;
                if (mostRecentIsOdd)
                {
                    lat = rLatOdd;
                    var ni = Math.Max(Nl(lat) - 1, 1);
                    var m = Math.Floor((evenLon17 * (Nl(lat) - 1) - oddLon17 * Nl(lat)) / 131072.0 + 0.5);
                    lon = (360.0 / ni) * (Mod(m, ni) + oddLon17 / 131072.0);
                }
                else
                {
                    lat = rLatEven;
                    var ni = Math.Max(Nl(lat), 1);
                    var m = Math.Floor((evenLon17 * (Nl(lat) - 1) - oddLon17 * Nl(lat)) / 131072.0 + 0.5);
                    lon = (360.0 / ni) * (Mod(m, ni) + evenLon17 / 131072.0);
                }
                if (lon > 180) lon -= 360;

                return (lat, lon);
            }

            /// <summary>
            /// Local CPR decode from a single frame and a reference position that is within about a quarter of the zone size of the aircraft
            /// (airborne: 180 nm; surface zones are four times smaller: 45 nm). Used for the surface position messages, where a global decode would
            /// still need a reference to pick one of four longitudes.
            /// </summary>
            public static (double Lat, double Lon) DecodeLocal(int lat17, int lon17, bool isOdd, double refLat, double refLon, bool surface)
            {
                var span = surface ? 90.0 : 360.0;
                var i = isOdd ? 1 : 0;
                var dLat = span / (60 - i);
                var latCpr = lat17 / 131072.0;
                var j = Math.Floor(refLat / dLat) + Math.Floor(0.5 + Mod(refLat, dLat) / dLat - latCpr);
                var lat = dLat * (j + latCpr);
                var nl = Nl(lat);
                var dLon = nl - i > 0 ? span / (nl - i) : span;
                var lonCpr = lon17 / 131072.0;
                var m = Math.Floor(refLon / dLon) + Math.Floor(0.5 + Mod(refLon, dLon) / dLon - lonCpr);
                var lon = dLon * (m + lonCpr);
                if (lon > 180) lon -= 360;
                return (lat, lon);
            }

            private static double Mod(double a, double b)
            {
                var r = a % b;
                return r < 0 ? r + b : r;
            }

            // Closed-form equivalent of the spec's 59-row NL lookup table (number of
            // longitude zones at a given latitude), NZ = 15 geodesic latitude zones.
            private static int Nl(double lat)
            {
                lat = Math.Abs(lat);
                if (lat < 1e-9) return 59;
                if (lat >= 87.0) return 1;
                const int nz = 15;
                var denom = Math.Cos(Math.PI / 180.0 * lat);
                var cosArg = 1 - (1 - Math.Cos(Math.PI / (2 * nz))) / (denom * denom);
                cosArg = Math.Clamp(cosArg, -1, 1);
                return (int)Math.Floor(2 * Math.PI / Math.Acos(cosArg));
            }
        }
    }
}
