using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Aprs
{
    /// <summary>An AX.25 UI frame (the only kind APRS uses): addresses plus the information field.</summary>
    public sealed class Ax25Frame
    {
        public string Source { get; init; } = "";
        public string Destination { get; init; } = "";
        public IReadOnlyList<string> Digipeaters { get; init; } = Array.Empty<string>();
        public byte[] Info { get; init; } = Array.Empty<byte>();

        public string Path => Digipeaters.Count == 0 ? "" : string.Join(",", Digipeaters);

        /// <summary>The frame as it is usually written: SOURCE&gt;DEST,PATH:info</summary>
        public string ToTnc2() =>
            $"{Source}>{Destination}{(Digipeaters.Count > 0 ? "," + Path : "")}:{Encoding.Latin1.GetString(Info)}";

        public static bool TryParse(byte[] f, out Ax25Frame frame)
        {
            frame = null!;
            if (f.Length < 16) return false;

            string Address(int at, out bool last, out bool hBit)
            {
                var sb = new StringBuilder();
                for (var i = 0; i < 6; i++)
                {
                    var c = (char)(f[at + i] >> 1);
                    if (c != ' ') sb.Append(c);
                }
                var ssid = (f[at + 6] >> 1) & 0x0F;
                if (ssid != 0) sb.Append('-').Append(ssid);
                last = (f[at + 6] & 1) != 0;
                hBit = (f[at + 6] & 0x80) != 0;
                return sb.ToString();
            }

            var dest = Address(0, out _, out _);
            var src = Address(7, out var end, out _);
            var digis = new List<string>();
            var pos = 14;
            while (!end)
            {
                if (pos + 7 > f.Length || digis.Count >= 8) return false;
                var d = Address(pos, out end, out var h);
                digis.Add(h ? d + "*" : d);
                pos += 7;
            }
            if (pos + 2 > f.Length) return false;
            if (f[pos] != 0x03) return false; // UI frames only
            pos += 2;                          // control + PID
            if (src.Length == 0 || dest.Length == 0) return false;

            frame = new Ax25Frame
            {
                Source = src,
                Destination = dest,
                Digipeaters = digis,
                Info = f.AsSpan(pos).ToArray(),
            };
            return true;
        }
    }

    public enum AprsKind { Position, MicE, Message, Object, Item, Weather, Status, Telemetry, ThirdParty, Other }

    public class AprsWeather
    {
        public double? WindDirDeg, WindSpeedMs, GustMs, TempC, HumidityPct, PressureHpa;
        public double? RainLastHourMm, RainLast24hMm, RainSinceMidnightMm;
    }

    /// <summary>One decoded APRS packet.</summary>
    public class AprsPacket
    {
        public DateTime Time { get; init; } = DateTime.Now;
        public string Source { get; init; } = "";
        public string Destination { get; init; } = "";
        public string Path { get; init; } = "";
        public string Raw { get; init; } = "";
        public AprsKind Kind { get; set; } = AprsKind.Other;

        /// <summary>The thing the position belongs to: the sending station, or the object / item name.</summary>
        public string Name { get; set; } = "";

        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public char SymbolTable { get; set; } = '/';
        public char SymbolCode { get; set; } = ' ';
        public double? AltitudeM { get; set; }
        public double? CourseDeg { get; set; }
        public double? SpeedKmh { get; set; }
        public string Comment { get; set; } = "";

        public string? MessageTo { get; set; }
        public string? MessageText { get; set; }
        public string? MessageId { get; set; }

        public bool ObjectKilled { get; set; }
        public AprsWeather? Weather { get; set; }

        public bool HasPosition => Latitude.HasValue && Longitude.HasValue;
    }
}
