using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Telemetry sent as comma-separated text in an AX.25 frame ("U,3290507,62105198,19,0,1685,..."): the beacons of CroCube (9A0CC) and GRBBeta (HA2GRB), which share one family of boards
    /// (UHF/VHF radio, OBC, PSU, magnetometer/gyro, solar-panel temperatures). Layouts come from the public SatNOGS decoder descriptions, which give no units.
    /// Checked on real frames of 2026-12-09/10: the radio's total uptime minus its uptime since reset is the same in every frame (58814691 s on CroCube), the counters rise between beacons,
    /// the PSU battery reads 8.1-8.2 V (two cells) and the temperature numbers, read as hundredths of a degree, give believable values in sun and in eclipse (+21 C to -3 C); that scale is inferred, not documented.
    /// LASARsat (OK0LSR) and KOSTKA (OK0KST), built by the same Czech team, send the same radio frame; their other frames differ and are listed apart (layouts from the SatNOGS decoder descriptions
    /// lasarsat.ksy and kostka.ksy, checked on real frames of December 2026). LASARsat's GPS position is metres from the Earth's centre, negative numbers sent as unsigned 32 bits: the distance comes out
    /// as 6.7-6.9 thousand km in every frame. Where the unit of a number is not known it is shown as received and marked "raw".
    /// </summary>
    public static class SatTextBeacons
    {
        private sealed record TF(string Name, double Scale = 1, string Unit = "", bool Text = false, bool Hex = false, bool Signed32 = false);
        private sealed record Layout(string Prefix, string Title, TF[] Fields);

        private static readonly string[] Callsigns = { "9A0CC", "HA2GRB", "OK0LSR", "OK0KST", "OM9MAR" };

        private static TF[] Radio() => new[]
        {
            new TF("uptime dal reset / since reset", 1, "s"), new TF("uptime totale / total", 1, "s"), new TF("reset scheda / board resets"), new TF("reset RF / RF resets"),
            new TF("T transceiver", 0.01, "C"), new TF("T RF", 0.01, "C"), new TF("T amplificatore / PA", 0.01, "C"),
            new TF("pacchetti ripetuti / digipeated"), new TF("ultimo ripetuto / last digipeated", Text: true), new TF("RX pacchetti / RX count"), new TF("TX pacchetti / TX count"),
            new TF("RSSI attivo (grezzo) / active RSSI (raw)"), new TF("RSSI DCD (grezzo) / DCD RSSI (raw)"),
        };

        private static readonly Layout[] Layouts =
        {
            new("U,", "radio UHF / UHF radio", Radio()),
            new("V,", "radio VHF / VHF radio", Radio()),
            new("OBC,", "computer di bordo / OBC", new[] { new TF("reset"), new TF("uptime dal reset / since reset", 1, "s"), new TF("uptime totale / total", 1, "s"), new TF("batteria / battery", 0.001, "V"), new TF("T MCU", 0.01, "C"), new TF("memoria libera / free memory") }),
            new("PSU,", "alimentazione / power supply", new[] { new TF("reset"), new TF("uptime dal reset / since reset", 1, "s"), new TF("uptime totale / total", 1, "s"), new TF("batteria / battery", 0.001, "V"),
                new TF("T sistema / system", 0.01, "C"), new TF("T batteria / battery", 0.01, "C"), new TF("corrente in ingresso (grezza) / input current (raw)"), new TF("corrente in uscita (grezza) / output current (raw)"),
                new TF("canali attivi (bit 0-6) / channels on", Hex: true), new TF("stato sistema / system state"), new TF("watchdog di terra / ground watchdog") }),
            new("MGS,", "magnetometro e giroscopio / magnetometer and gyro", new[] { new TF("T magnetometro interno / internal mag", 0.01, "C"), new TF("T giroscopio interno / internal gyro", 0.01, "C"),
                new TF("campo interno X (grezzo) / internal mag X (raw)"), new TF("campo interno Y"), new TF("campo interno Z"), new TF("giroscopio interno X (grezzo) / internal gyro X (raw)"), new TF("giroscopio interno Y"), new TF("giroscopio interno Z"),
                new TF("T magnetometro esterno / external mag", 0.01, "C"), new TF("T giroscopio esterno / external gyro", 0.01, "C"),
                new TF("campo esterno X (grezzo) / external mag X (raw)"), new TF("campo esterno Y"), new TF("campo esterno Z"), new TF("giroscopio esterno X (grezzo) / external gyro X (raw)"), new TF("giroscopio esterno Y"), new TF("giroscopio esterno Z") }),
            new("SOL,", "pannelli solari / solar panels", new[] { new TF("T Z+", 0.01, "C"), new TF("T X+", 0.01, "C"), new TF("T Y+", 0.01, "C"), new TF("T Z-", 0.01, "C"), new TF("T X-", 0.01, "C"), new TF("T Y-", 0.01, "C"),
                new TF("diodo Z+ (grezzo) / diode Z+ (raw)"), new TF("diodo X+"), new TF("diodo Y+"), new TF("diodo Z-"), new TF("diodo X-"), new TF("diodo Y-") }),
        };

        private static TF[] Raw(params string[] names) => names.Select(n => new TF(n)).ToArray();
        private static TF[] Position(string axis) => new[] { new TF("posizione " + axis + " / position " + axis, 0.001, "km", Signed32: true) };

        private static readonly Layout[] Lasarsat =
        {
            new("OBC,", "computer di bordo / OBC", new[] { new TF("reset"), new TF("uptime dal reset / since reset", 1, "s"), new TF("uptime totale / total", 1, "s"), new TF("T MCU", 0.01, "C"), new TF("memoria libera / free memory") }),
            new("DOS,", "esperimento di dosimetria / dosimetry payload", Raw("modo / mode", "giroscopio X (grezzo) / gyro X (raw)", "giroscopio Y (grezzo) / gyro Y (raw)", "giroscopio Z (grezzo) / gyro Z (raw)",
                "campo X (grezzo) / mag X (raw)", "campo Y (grezzo) / mag Y (raw)", "campo Z (grezzo) / mag Z (raw)", "plasma (grezzo / raw)", "PHD (grezzo / raw)", "dosimetro (grezzo) / dosimeter (raw)",
                "T giroscopio (grezzo) / gyro T (raw)", "T magnetometro (grezzo) / mag T (raw)", "LPPA (grezzo / raw)", "corrente bus (grezza) / bus current (raw)", "tensione bus (grezza) / bus voltage (raw)", "uptime")),
            new("NAV,", "GPS", Raw("settimana GPS / GPS week", "tempo GPS / GPS time").Concat(Position("X")).Concat(Position("Y")).Concat(Position("Z"))
                .Concat(Raw("velocita' X (grezza) / velocity X (raw)", "velocita' Y (grezza) / velocity Y (raw)", "velocita' Z (grezza) / velocity Z (raw)", "satelliti (grezzo) / satellites (raw)", "DOP (grezzo / raw)",
                    "corrente antenna (grezza) / antenna current (raw)", "tensione (grezza) / voltage (raw)", "SNR max (grezzo / raw)")).ToArray()),
        };

        private static readonly Layout[] Kostka =
        {
            new("OBC,", "computer di bordo / OBC", new[] { new TF("stato sistema / system status"), new TF("modo operativo / operating mode"), new TF("carico CPU / CPU load", 1, "%"), new TF("uptime dal reset / since reset", 1, "s"),
                new TF("uptime totale / total", 1, "s"), new TF("ora di bordo (Unix) / on-board time (Unix)"), new TF("ultimo errore / last error"), new TF("T MCU", 0.01, "C"), new TF("T esterna / external", 0.01, "C"), new TF("reset") }),
            new("EPS,", "alimentazione / power supply", new[] { new TF("uptime dal reset / since reset", 1, "s"), new TF("uptime totale / total", 1, "s"), new TF("reset") }.Concat(Raw(
                "T scheda (grezza) / board T (raw)", "T batteria (grezza) / battery T (raw)", "carica batteria (grezza) / battery charge (raw)", "batteria in ingresso (grezza) / battery in (raw)",
                "batteria in uscita (grezza) / battery out (raw)", "non regolata (grezza) / unregulated (raw)", "canale 1 / channel 1", "canale 2 / channel 2", "canale 3 / channel 3", "canale 4 / channel 4", "canale 5 / channel 5",
                "canale 6 / channel 6", "watchdog di terra / ground watchdog")).ToArray()),
            new("SOL,", "pannelli solari / solar panels", new[] { new TF("T X+", 0.01, "C"), new TF("T X-", 0.01, "C"), new TF("T Y+", 0.01, "C"), new TF("T Y-", 0.01, "C"), new TF("T Z+", 0.01, "C") }.Concat(Raw(
                "tensione X+ (grezza) / voltage X+ (raw)", "tensione X- (grezza) / voltage X- (raw)", "tensione Y+ (grezza) / voltage Y+ (raw)", "tensione Y- (grezza) / voltage Y- (raw)", "tensione Z+ (grezza) / voltage Z+ (raw)")).ToArray()),
            new("ATR,", "ricevitore / receiver", new[] { new TF("uptime dal reset / since reset", 1, "s"), new TF("uptime totale / total", 1, "s"), new TF("reset"), new TF("RSSI (grezzo / raw)"), new TF("RX pacchetti / RX count"),
                new TF("T MCU", 0.01, "C"), new TF("T scheda / board", 0.01, "C") }),
            new("IMU,", "sensori di assetto / attitude sensors", new[] { "accelerometro X / accelerometer X", "accelerometro Y / accelerometer Y", "accelerometro Z / accelerometer Z", "giroscopio X / gyro X", "giroscopio Y / gyro Y",
                "giroscopio Z / gyro Z", "campo X / mag X", "campo Y / mag Y", "campo Z / mag Z" }.Select(n => new TF(n, 0.01)).Append(new TF("T", 0.01, "C")).ToArray()),
        };

        // MARINA (OM9MAR): same radio and solar-panel frames, its own computer, power and sensor frames (layout from marina.ksy, checked on real frames of December 2026)
        private static readonly Layout[] Marina =
        {
            new("OBC,", "computer di bordo / OBC", new[] { new TF("uptime dal reset / since reset", 1, "s"), new TF("uptime totale / total", 1, "s"), new TF("ora di bordo (Unix) / on-board time (Unix)"), new TF("memoria libera / free memory"),
                new TF("memoria libera minima / minimum free memory"), new TF("slot di avvio / boot slot"), new TF("tentativi di avvio consentiti / boot attempts allowed"), new TF("avvii totali / lifetime boots"), new TF("causa ultimo reset / reset cause", Text: true) }),
            new("PSU,", "alimentazione / power supply", new[] { new TF("reset"), new TF("uptime dal reset / since reset", 1, "s"), new TF("uptime totale / total", 1, "s"), new TF("batteria / battery", 0.001, "V"), new TF("T batteria / battery", 0.01, "C"),
                new TF("corrente in ingresso (grezza) / input current (raw)"), new TF("corrente in uscita (grezza) / output current (raw)"), new TF("canali attivi (bit 0-6) / channels on", Hex: true), new TF("stato sistema / system state"),
                new TF("watchdog di terra / ground watchdog"), new TF("modo riscaldatore / heater mode") }),
            new("MGS,", "sensori di assetto / attitude sensors", new[] { new TF("T magnetometro / mag", 0.01, "C") }.Concat(Raw("campo X (grezzo) / mag X (raw)", "campo Y (grezzo) / mag Y (raw)", "campo Z (grezzo) / mag Z (raw)"))
                .Append(new TF("T IMU", 0.01, "C")).Concat(Raw("accelerometro X (grezzo) / accelerometer X (raw)", "accelerometro Y (grezzo) / accelerometer Y (raw)", "accelerometro Z (grezzo) / accelerometer Z (raw)",
                "giroscopio X (grezzo) / gyro X (raw)", "giroscopio Y (grezzo) / gyro Y (raw)", "giroscopio Z (grezzo) / gyro Z (raw)")).ToArray()),
        };

        /// <summary>The telemetry lines of a text beacon, or an empty list when the sender or the layout is not known.</summary>
        public static IReadOnlyList<string> Describe(string src, byte[] info)
        {
            if (!Callsigns.Contains(src, StringComparer.OrdinalIgnoreCase)) return Array.Empty<string>();
            var text = Encoding.Latin1.GetString(info).TrimEnd('\0', '\r', '\n', ' ');
            var own = src.ToUpperInvariant() switch { "OK0LSR" => Lasarsat, "OK0KST" => Kostka, "OM9MAR" => Marina, _ => Array.Empty<Layout>() };
            var l = own.Concat(Layouts).FirstOrDefault(x => text.StartsWith(x.Prefix, StringComparison.Ordinal)); if (l == null) return Array.Empty<string>();
            var parts = text.Split(',');
            var vals = parts.Skip(1).ToArray();                       // the first field is the beacon tag
            var fields = l.Fields; var lines = new List<string> { "    [" + src + " · " + l.Title + "]" };
            for (var i = 0; i < fields.Length && i < vals.Length; i++)
            {
                var f = fields[i]; var v = vals[i].Trim();
                if (f.Text) { lines.Add("    " + f.Name + " = " + v); continue; }
                double d;
                if (f.Hex) { try { d = Convert.ToInt32(v, 16); } catch { continue; } lines.Add("    " + f.Name + " = 0x" + ((int)d).ToString("X2", CultureInfo.InvariantCulture)); continue; }
                if (!double.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out d)) continue;
                if (f.Signed32 && d > int.MaxValue) d -= 4294967296.0;
                if (d == -32768) { lines.Add("    " + f.Name + " = " + Loc.T("non disponibile", "not available")); continue; }
                lines.Add("    " + f.Name + " = " + (d * f.Scale).ToString("0.###", CultureInfo.InvariantCulture) + (f.Unit.Length > 0 ? " " + f.Unit : ""));
            }
            return lines;
        }
    }
}
