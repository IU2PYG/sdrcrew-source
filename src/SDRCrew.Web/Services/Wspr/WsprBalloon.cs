using System;
using System.Globalization;

namespace SDRCrew.Web.Services.Wspr
{
    /// <summary>
    /// Telemetry of WSPR pico-balloon trackers (the QRP Labs S-4 / U4B convention). The second message of a balloon is an ordinary type 1 message whose fields are overwritten:
    /// the callsign (first character 0, 1 or Q, a digit third) carries the 5th and 6th locator letters and the altitude, the 4-character locator and the power carry
    /// temperature, battery, speed and the GPS flags. Constants from the QRP Labs page (https://qrp-labs.com/flights/s4.html); the digit order inside the two numbers is NOT written there:
    /// it was found against a real balloon (1A2MQP, 2026-12-07, 14 MHz, wspr.live spots "HB22" at 43 dBm) whose published values (12140 m, -15 C, 4.90 V, 72 kn, GPS ok) it reproduces exactly.
    /// </summary>
    public static class WsprBalloon
    {
        public sealed record Telemetry(string Locator6, int AltitudeM, int TempC, double BatteryV, int SpeedKnots, bool GpsLock, bool Sats8)
        {
            public string Text => string.Create(CultureInfo.InvariantCulture, $"{Locator6} {AltitudeM} m, {TempC} °C, {BatteryV:0.00} V, {SpeedKnots} kn, GPS {(GpsLock ? "ok" : "no")}{(Sats8 ? ", ≥8 sat" : "")}");
        }

        private static readonly int[] Levels = { 0, 3, 7, 10, 13, 17, 20, 23, 27, 30, 33, 37, 40, 43, 47, 50, 53, 57, 60 };

        private static int Char36(char c) => c >= '0' && c <= '9' ? c - '0' : c >= 'A' && c <= 'Z' ? c - 'A' + 10 : -1;

        /// <summary>The telemetry of a spot, or null when it is not a balloon telemetry message (an ordinary station, or values out of range).</summary>
        public static Telemetry? Decode(string call, string grid, int powerDbm)
        {
            call = call.Trim().ToUpperInvariant(); grid = grid.Trim().ToUpperInvariant();
            if (call.Length != 6 || (call[0] != '0' && call[0] != '1' && call[0] != 'Q') || !char.IsDigit(call[2])) return null;
            var c1 = Char36(call[1]); if (c1 < 0) return null;
            int n1 = c1;
            foreach (var i in new[] { 3, 4, 5 }) { var v = call[i] - 'A'; if (v < 0 || v > 25) return null; n1 = n1 * 26 + v; }
            var sub = n1 / 1068; var alt20 = n1 % 1068; if (sub >= 576) return null;
            if (grid.Length != 4 || grid[0] < 'A' || grid[0] > 'R' || grid[1] < 'A' || grid[1] > 'R' || !char.IsDigit(grid[2]) || !char.IsDigit(grid[3])) return null;
            var p = Array.IndexOf(Levels, powerDbm); if (p < 0) return null;
            var n2 = ((((grid[0] - 'A') * 18 + (grid[1] - 'A')) * 10 + (grid[2] - '0')) * 10 + (grid[3] - '0')) * 19 + p;
            if (n2 >= 604800) return null;
            var sats = n2 & 1; n2 >>= 1; var gps = n2 & 1; n2 >>= 1;
            var speed = n2 % 42; n2 /= 42; var bat = n2 % 40; var temp = n2 / 40;
            if (temp >= 90) return null;
            var loc6 = grid + (char)('A' + sub / 24) + (char)('A' + sub % 24);
            return new Telemetry(loc6, alt20 * 20, temp - 50, 3.0 + 0.05 * bat, speed * 2, gps == 1, sats == 1);
        }
    }
}
