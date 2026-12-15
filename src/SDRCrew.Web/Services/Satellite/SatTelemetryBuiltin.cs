using System.Collections.Generic;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Telemetry layouts that come with the program. Each one was written from the satellite team's public description and checked against at least one
    /// real frame (values in a believable range); the comment on each entry says which. Offsets count from the first byte of the AX.25 information field.
    /// </summary>
    internal static class SatTelemetryBuiltin
    {
        private static SatTelemetry.Field F(string name, int off, string type, double scale = 1, string unit = "", double add = 0) => new() { Name = name, Offset = off, Type = type, Scale = scale, Unit = unit, Add = add };

        private static SatTelemetry.Field P(string name, int off, string type, double[] poly, string unit) => new() { Name = name, Offset = off, Type = type, Poly = poly, Unit = unit };
        private static List<SatTelemetry.Field> Many(string fmt, int baseOff, int count, int step, string type, double scale, string unit)
        { var l = new List<SatTelemetry.Field>(); for (var i = 0; i < count; i++) l.Add(F(string.Format(fmt, i), baseOff + i * step, type, scale, unit)); return l; }

        private static List<SatTelemetry.Field> Foresail1pEps()
        {
            const int B = 25;   // Skylink header (1 + 6 identity + flags + sequence + extension length + 5 extension) + 6-byte PUS header + 3 service bytes
            var l = new List<SatTelemetry.Field> { F("ora / time (UNIX)", B, "u32be", 1, "s"), F("uptime PCDU", B + 4, "u32le", 1, "s"), F("avvii PCDU / PCDU boots", B + 8, "u8"), F("avvii BB / BB boots", B + 9, "u8"), F("avvii APR / APR boots", B + 10, "u8"),
                F("stato sottosistemi / subsystem state", B + 14, "u16le"), F("PWM riscaldatore / heater PWM", B + 16, "u16le") };
            string[] names = { "APR X corrente / current", "APR Y corrente / current", "APR X tensione / voltage", "APR Y tensione / voltage", "MPP X corrente / current", "MPP X tensione / voltage", "MPP Y corrente / current", "MPP Y tensione / voltage",
                "batteria tensione / battery voltage", "batteria cella bassa / lower cell", "linea carico / payload rail", "linea OBC-ADCS / rail", "linea UHF / rail" };
            string[] units = { "mA", "mA", "mV", "mV", "mA", "mV", "mA", "mV", "mV", "mV", "mV", "mV", "mV" };
            for (var i = 0; i < names.Length; i++) l.Add(F(names[i], B + 18 + 2 * i, "i16le", 1, units[i]));
            string[] temps = { "T MCU PCDU", "T MCU BB", "T MCU APR", "T batteria / battery", "T pannello X- / panel", "T pannello X+ / panel", "T pannello Y- / panel", "T pannello Y+ / panel" };
            for (var i = 0; i < temps.Length; i++) l.Add(F(temps[i], B + 18 + 2 * (13 + i), "i16le", 0.1, "C"));
            l.Add(F("batteria corrente / battery current", B + 18 + 2 * 21, "i16le", 1, "mA")); l.Add(F("batteria corrente min", B + 18 + 2 * 22, "i16le", 1, "mA")); l.Add(F("batteria corrente max", B + 18 + 2 * 23, "i16le", 1, "mA"));
            string[] loads = { "PATE", "PB batt", "PB 3V6", "CAM", "MAG", "OBC", "UHF", "ADCS" };
            for (var i = 0; i < loads.Length; i++) { l.Add(F("corrente / current " + loads[i], B + 18 + 2 * (24 + i), "i16le", 1, "mA")); l.Add(F("corrente max / peak " + loads[i], B + 18 + 2 * (40 + i), "i16le", 1, "mA")); }
            return l;
        }

        private static List<SatTelemetry.Field> Gomx3()
        {
            var l = new List<SatTelemetry.Field> { F("EPS ora UNIX / UNIX time", 5, "u32be", 1, "s") };
            l.AddRange(Many("EPS Vboost {0}", 9, 3, 2, "u16be", 0.001, "V"));
            l.Add(F("EPS V batteria / battery", 15, "u16be", 0.001, "V"));
            l.AddRange(Many("EPS I uscita / out {0}", 17, 7, 2, "u16be", 1, "mA"));
            l.AddRange(Many("EPS I ingresso / in {0}", 31, 3, 2, "u16be", 1, "mA"));
            l.Add(F("EPS I sole / sun", 37, "u16be", 1, "mA")); l.Add(F("EPS I sistema / system", 39, "u16be", 1, "mA"));
            l.AddRange(Many("EPS T {0}", 41, 6, 2, "i16be", 1, "C")); l.Add(F("EPS modo batteria / battery mode", 53, "u8"));
            l.Add(F("COM ora / time", 54, "u32be", 1, "s")); l.Add(F("COM T scheda / board", 58, "i16be", 0.1, "C")); l.Add(F("COM T PA", 60, "i16be", 0.1, "C"));
            l.Add(F("COM RSSI ultimo / last", 62, "i16be", 1, "dBm")); l.Add(F("COM RSSI fondo / background", 66, "i16be", 1, "dBm"));
            l.Add(F("OBC ora / time", 68, "u32be", 1, "s")); l.AddRange(Many("OBC T {0}", 78, 2, 2, "i16be", 0.1, "C"));
            l.Add(F("ADCS ora / time", 82, "u32be", 1, "s")); l.AddRange(Many("ADCS T {0}", 98, 2, 2, "i16be", 0.1, "C"));
            l.Add(F("ADS-B ora / time", 102, "u32be", 1, "s")); l.Add(F("ADS-B ultimo ICAO / last ICAO (decimale)", 120, "u32be"));
            l.Add(F("ADS-B latitudine / latitude", 124, "f32be", 1, "deg")); l.Add(F("ADS-B longitudine / longitude (0-360)", 128, "f32be", 1, "deg"));
            l.Add(F("ADS-B quota / altitude", 132, "u32be", 1, "ft")); l.Add(F("ADS-B ora ultimo aereo / last aircraft time", 136, "u32be", 1, "s"));
            return l;
        }

        private static List<SatTelemetry.Field> Koyo()
        {
            const double I = 0.001221001, V = 0.004880429, Vb = 0.0004880429;
            double[] p1 = { 91.394, -0.08949, 3.55e-5, -6.26e-9, 1.89e-13 }, p2 = { 87.1751343, -0.0786252941, 2.72861362e-5, -4.02689014e-9 };
            const int B = 12;   // 6-byte CCSDS primary header + 6-byte secondary header
            var l = new List<SatTelemetry.Field> { F("ora OBC / OBC time", B + 0, "u32le", 1, "s") };
            for (var k = 0; k < 4; k++) l.Add(F($"pannello {k} corrente / panel {k} current", B + 4 + 2 * k, "u16le", I, "A"));
            for (var k = 0; k < 4; k++) l.Add(F($"pannello {k} tensione / panel {k} voltage", B + 12 + 2 * k, "u16le", V, "V"));
            l.Add(F("CDH 3,3 V corrente / current", B + 20, "u16le", I, "A")); l.Add(F("CDH 3,3 V tensione / voltage", B + 22, "u16le", V, "V"));
            l.Add(F("regolatore corrente / regulator current", B + 24, "u16le", I, "A")); l.Add(F("regolatore tensione / regulator voltage", B + 26, "u16le", V, "V"));
            l.Add(F("radio corrente / comm current", B + 28, "u16le", I, "A")); l.Add(F("radio tensione / comm voltage", B + 30, "u16le", V, "V"));
            l.Add(F("batteria scarica corrente / discharge current", B + 32, "u16le", I, "A")); l.Add(F("batteria scarica tensione / discharge voltage", B + 34, "u16le", Vb, "V"));
            l.Add(F("batteria carica corrente / charge current", B + 36, "u16le", I, "A")); l.Add(F("batteria carica tensione / charge voltage", B + 38, "u16le", Vb, "V"));
            for (var k = 0; k < 4; k++) l.Add(P($"T pannello {k} / panel {k}", B + 44 + 2 * k, "u16le", p1, "C"));
            l.Add(P("T termistore batteria 1 / battery thermistor 1", B + 52, "u16le", p2, "C")); l.Add(P("T termistore batteria 2 / battery thermistor 2", B + 54, "u16le", p2, "C"));
            l.Add(P("T CDH", B + 56, "u16le", p1, "C")); l.Add(P("T EPS", B + 58, "u16le", p1, "C"));
            l.Add(F("contatore avvii / boot counter", B + 102, "u32le")); l.Add(F("comandi accettati / commands accepted", B + 107, "u32le")); l.Add(F("comandi rifiutati / commands rejected", B + 111, "u32le"));
            l.Add(F("RTC secondi / RTC seconds", B + 211, "u32le", 1, "s"));
            return l;
        }

        public static readonly List<SatTelemetry.Format> All = new()
        {
            // GOMX-3 (GomSpace AX100, CSP source 1, destination 10, port 30, beacon type 0): real frames, every sub-system clock equal (May 2016), temperatures -5..-8 C,
            // an ADS-B aircraft over Spain at 28700 ft with its time one second before the beacon
            new() { Kind = "csp", Name = "GOMX-3", MinLength = 140, Matches = new() { new() { Offset = 0, Value = 0x82 }, new() { Offset = 1, Value = 0xA7 }, new() { Offset = 2, Value = 0x80 }, new() { Offset = 4, Value = 0 } }, Fields = Gomx3() },
            // VZLUSat-2 (AX100, command byte 0x56 = "V" after the CSP header): real frames, TX counter rising 1788, 1789, 1790, PA 28.3 C; the battery and solar fields read 0 in these frames
            new() { Kind = "csp", Name = "VZLUSat-2", MinLength = 43, Matches = new() { new() { Offset = 4, Value = 0x56 } }, Fields = new()
            {
                F("ora OBC / OBC time", 13, "u32be", 1, "s"), F("avvii / boot count", 17, "u32be"), F("causa reset / reset cause", 21, "u32be"),
                F("EPS V batteria / battery (grezzo / raw)", 25, "u16be"), F("EPS I sole / sun (grezzo / raw)", 27, "u16be"), F("EPS I sistema / system (grezzo / raw)", 29, "u16be"),
                F("EPS T batteria / battery (grezzo / raw)", 31, "i16be"), F("radio T PA", 33, "i16be", 0.1, "C"), F("radio trasmissioni / TX count", 35, "u32be"), F("radio ricezioni / RX count", 39, "u32be"),
            } },
            // Koyo (AX.25 9600 baud, CCSDS packet with APID 1): real frames, CDH rail 3.30 V, battery 8.1 V, on-board clock still at the year 2000; the two battery thermistor curves give absurd values in these frames (sensor not read), left as published
            new() { Name = "Koyo", MinLength = 247, Matches = new() { new() { Offset = 0, Value = 0x08 }, new() { Offset = 1, Value = 0x01 } }, Fields = Koyo() },
            // EntrySat (AX.25, CCSDS/PUS packet: service 3 subservice 25, SID 6 = EPS housekeeping): layout from the SatNOGS decoder description, checked on the example frame of its test suite
            // (clock 603 ... s, battery byte 241, counter fields coherent); the team publishes no scale for the single-byte values, so they are shown raw
            new() { Name = "EntrySat", MinLength = 34, Matches = new() { new() { Offset = 4, Value = 0x08 }, new() { Offset = 5, Value = 0x01 }, new() { Offset = 11, Value = 0x03 }, new() { Offset = 18, Value = 0x06 } }, Fields = new()
            {
                F("APID/packet id", 4, "u16be"), F("contatore sequenza / sequence counter", 6, "u16be"), F("lunghezza pacchetto / packet length", 8, "u16be"), F("sottoservizio / subservice", 12, "u8"),
                F("ora di bordo / on-board clock", 13, "u32be", 1, "s"), F("modo / mode", 19, "u8"), F("EPS V batteria / battery (grezzo / raw)", 20, "u8"), F("EPS I batteria / battery current (grezzo / raw)", 21, "u8"),
                F("EPS I 3,3 V (grezzo / raw)", 22, "u8"), F("EPS I 5 V (grezzo / raw)", 23, "u8"), F("T radio / TRX (grezzo / raw)", 24, "u8"), F("T EPS (grezzo / raw)", 25, "u8"), F("T batteria / battery (grezzo / raw)", 26, "u8"),
                F("stato frame / frame status", 29, "u8"), F("ora / time", 30, "u32le", 1, "s"),
            } },
            // UmKA-1 (RS40S, 57172, GMSK 9600, Sputnix packet container: 8-byte headers type/skip/skip/length, little endian; layout from the public SatNOGS decoder description): checked on real frames of 2026-12-01
            // (UHF clock = observation time, uptime +30 s per frame, 9600 bit/s, UHF 8.0 V and battery 7.99 V agree); the battery temperature unit (values 12..731 look like tenths of a degree) is shown raw
            new() { Callsign = "RS40S", MinLength = 87, Matches = new() { new() { Offset = 0, Value = 0x46 }, new() { Offset = 1, Value = 0x42 }, new() { Offset = 33, Value = 0x21 }, new() { Offset = 34, Value = 0xDE } }, Fields = new()
            {
                F("T PA UHF", 8, "i8", 1, "C"), F("T UHF", 9, "i8", 1, "C"), F("RSSI ricezione / rx (grezzo / raw)", 10, "u8"), F("RSSI libero / idle (grezzo / raw)", 11, "u8"),
                F("potenza diretta / forward (grezzo / raw)", 12, "i8"), F("potenza riflessa / back (grezzo / raw)", 13, "i8"), F("riavvii UHF / UHF reboots", 14, "u8"), F("ora UHF / UHF time (UNIX)", 16, "u32le", 1, "s"),
                F("uptime UHF", 20, "u32le", 1, "s"), F("velocita' rx / rx bitrate", 24, "u32le", 1, "bit/s"), F("corrente UHF / UHF current", 28, "u16le", 1, "mA"), F("tensione UHF / UHF voltage", 30, "u16le", 0.001, "V"),
                F("pannello 1 tensione / panel 1 voltage", 41, "u16le", 0.001, "V"), F("pannello 2 tensione / panel 2 voltage", 43, "u16le", 0.001, "V"), F("pannello 3 tensione / panel 3 voltage", 45, "u16le", 0.001, "V"),
                F("pannello 1 corrente / panel 1 current", 47, "u16le", 1, "mA"), F("pannello 2 corrente / panel 2 current", 49, "u16le", 1, "mA"), F("pannello 3 corrente / panel 3 current", 51, "u16le", 1, "mA"),
                F("batteria corrente / battery current", 53, "i16le", 1, "mA"),
                F("T batteria 1 / battery 1 (grezzo / raw)", 63, "i16le"), F("T batteria 2 / battery 2 (grezzo / raw)", 65, "i16le"), F("T batteria 3 / battery 3 (grezzo / raw)", 67, "i16le"), F("T batteria 4 / battery 4 (grezzo / raw)", 69, "i16le"),
                F("batteria tensione / battery voltage", 75, "u16le", 0.001, "V"), F("contatore telemetria PS / PS telemetry id", 77, "u32le"), F("riavvii PS / PS reboots", 85, "u8"),
            } },
            // FramSat-1 (NTNU Orbit, 98914, GFSK 9600, raw frame: 6-byte transport header 85 00 85 00 00 CF, then "FS1.0"; big endian; layout from the team's MIT decoder): checked on 3 real frames of 2026-12-01 (uptime rises 1 s per s,
            // 129 telecommands, battery 8.2 V). The field the README calls reboot count reads 0x9DE5.. and rises slowly: not a reboot count, left out. RSSI units unknown (raw)
            new() { Kind = "csp", Name = "FramSat-1", MinLength = 25, Matches = new() { new() { Offset = 6, Value = 0x46 }, new() { Offset = 7, Value = 0x53 }, new() { Offset = 8, Value = 0x31 }, new() { Offset = 9, Value = 0x2E }, new() { Offset = 10, Value = 0x30 } }, Fields = new()
            {
                F("numero beacon / beacon id", 11, "u8"), F("modo (1 normale, 2 LEOP) / mode", 12, "u8"), F("RSSI (grezzo / raw)", 13, "u8"), F("telecomandi ricevuti / telecommands", 14, "u16be"), F("flag EPS / EPS flags", 16, "u8"),
                F("batteria / battery", 19, "u16be", 0.001, "V"), F("uptime", 21, "u32be", 1, "s"),
            } },
            // Foresail-1p (66778, GMSK 9600, Skylink frame from OH2F1S, PUS service 3 subservice 3 = EPS housekeeping, extension length 5; layout from the public SatNOGS decoder description): checked on one real frame of 2026-11-04
            // (clock = observation time, battery 8.02 V with lower cell 3.99 V, rails 3.7 V, MCU 1.4..15.6 C, panels -12..-8 C, OBC 90 mA, UHF 49 mA idle with a 896 mA transmit peak). Panel order X-,X+,Y-,Y+ is as published, not checked; the UHF and OBC housekeeping are not included
            new() { Kind = "csp", Name = "Foresail-1p EPS", MinLength = 139, Matches = new() { new() { Offset = 0, Value = 0x66 }, new() { Offset = 1, Value = 0x4F }, new() { Offset = 2, Value = 0x48 }, new() { Offset = 3, Value = 0x32 }, new() { Offset = 4, Value = 0x46 }, new() { Offset = 5, Value = 0x31 }, new() { Offset = 6, Value = 0x53 }, new() { Offset = 10, Value = 5 }, new() { Offset = 23, Value = 3 }, new() { Offset = 24, Value = 3 } }, Fields = Foresail1pEps() },
            // Foresail-1p OBC housekeeping (PUS service 3 subservice 2, extension length 5; layout from the public SatNOGS decoder description): one real frame of 2026-10-10 (clock = observation time, uptime 541483 s,
            // temperature 1.7 C); heap/CPU/file-system fields and the arbiter counters are shown as published, not checked against anything else
            new() { Kind = "csp", Name = "Foresail-1p OBC", MinLength = 47, Matches = new() { new() { Offset = 0, Value = 0x66 }, new() { Offset = 1, Value = 0x4F }, new() { Offset = 2, Value = 0x48 }, new() { Offset = 3, Value = 0x32 }, new() { Offset = 4, Value = 0x46 }, new() { Offset = 5, Value = 0x31 }, new() { Offset = 6, Value = 0x53 }, new() { Offset = 10, Value = 5 }, new() { Offset = 23, Value = 3 }, new() { Offset = 24, Value = 2 } }, Fields = new()
            {
                F("ora / time (UNIX)", 25, "u32be", 1, "s"), F("lato OBC / OBC side", 29, "u8"), F("modo FDIR / FDIR mode", 30, "u8"), F("watchdog", 31, "u16le"), F("scheduler", 33, "u8"), F("revisione software / sw revision", 34, "u8"),
                F("uptime OBC", 35, "u32le", 1, "s"), F("heap", 39, "u8", 0.392, "%"), F("CPU", 40, "u8", 0.392, "%"), F("file system libero / free", 41, "u16le"), F("uptime arbitro / arbiter uptime", 43, "u16le"),
                F("eta' / age", 45, "u16le"), F("avvii / boots", 47, "u16le"), F("T OBC", 49, "i16le", 0.1, "C"),
            } },
            // Foresail-1p UHF radio housekeeping (PUS service 3 subservice 4 in the flight frames, extension length 5; layout from the mission's interface control document V2 2026-02-23, whose "TM(3,5)" numbering
            // is swapped against the real frames): checked on one real frame of 2026-09-26 (uptime 550356 s, 9600 bit/s both ways, 250 ms windows, TX counter far above RX as expected). The two background-RSSI
            // values do not give believable levels with the document's calibration and the hardware boot counters look odd: both are shown raw
            new() { Kind = "csp", Name = "Foresail-1p UHF", MinLength = 85, Matches = new() { new() { Offset = 0, Value = 0x66 }, new() { Offset = 1, Value = 0x4F }, new() { Offset = 2, Value = 0x48 }, new() { Offset = 3, Value = 0x32 }, new() { Offset = 4, Value = 0x46 }, new() { Offset = 5, Value = 0x31 }, new() { Offset = 6, Value = 0x53 }, new() { Offset = 10, Value = 5 }, new() { Offset = 23, Value = 3 }, new() { Offset = 24, Value = 4 } }, Fields = new()
            {
                F("ora / time (UNIX)", 25, "u32be", 1, "s"), F("uptime radio", 29, "u32le", 1, "s"), F("avvii / boots", 33, "u16le"), F("contatore FDIR / FDIR counter", 35, "u8"), F("reset watchdog", 36, "u8"), F("errori memoria / MBE", 37, "u8"),
                F("errori bus: sync", 38, "u8"), F("errori bus: lunghezza / length", 39, "u8"), F("errori bus: CRC", 40, "u8"), F("timeout bus", 41, "u8"),
                F("frame trasmessi / TX frames", 42, "u32le"), F("frame ricevuti / RX frames", 46, "u32le"), F("frame HAM trasmessi / TX HAM", 50, "u32le"), F("frame HAM ricevuti / RX HAM", 54, "u32le"),
                F("avvii hardware lato A (grezzo / raw)", 58, "u16le"), F("avvii hardware lato B (grezzo / raw)", 60, "u16le"), F("lato attivo (0 A, 1 B) / side", 62, "u8"),
                F("velocita' RX (1 = GMSK 9600)", 63, "u8"), F("velocita' TX (1 = GMSK 9600)", 64, "u8"), F("finestra del satellite / my window", 65, "i32le", 1, "ms"), F("finestra di terra / peer window", 69, "i32le", 1, "ms"),
                F("T MCU radio", 73, "i16le", 0.1, "C"), F("T amplificatore / PA", 75, "i16le", 0.1, "C"), F("RSSI fondo (grezzo / raw)", 77, "i16le"), F("RSSI fondo max (grezzo / raw)", 79, "i16le"),
                F("RSSI ultimo frame / last", 81, "i16le", 1, "dBm", -111), F("scarto di frequenza / frequency offset", 83, "i16le", 19.07, "Hz"),
            } },
            // Foresail-1p ADCS housekeeping (PUS service 3 subservice 5 in the flight frames, extension length 5; first part of the layout in the mission's interface control document V2 2026-02-23, whose table is
            // partly garbled in the published PDF, so only the clear part is read): checked on 5 real frames of 2026-10/11 (MJD matches the observation date, orbit radius 6880 km = about 500 km altitude, speed 7.61 km/s).
            // The compressed attitude quaternion is shown raw
            new() { Kind = "csp", Name = "Foresail-1p ADCS", MinLength = 70, Matches = new() { new() { Offset = 0, Value = 0x66 }, new() { Offset = 1, Value = 0x4F }, new() { Offset = 2, Value = 0x48 }, new() { Offset = 3, Value = 0x32 }, new() { Offset = 4, Value = 0x46 }, new() { Offset = 5, Value = 0x31 }, new() { Offset = 6, Value = 0x53 }, new() { Offset = 10, Value = 5 }, new() { Offset = 23, Value = 3 }, new() { Offset = 24, Value = 5 } }, Fields = new()
            {
                F("ora / time (UNIX)", 25, "u32be", 1, "s"), F("determinazione (0 off, 1 Triad, 2 FLAE, 3 Kalman, 4 Kalman dx) / determination", 29, "u8"), F("controllo (0 off, 1 Bdot, 2 Ruiter, 3 PD) / control", 30, "u8"),
                F("MJD dell'ADCS / ADCS MJD", 31, "f32le"), F("posizione X / position X (ECI)", 35, "f32le", 1, "km"), F("posizione Y / position Y", 39, "f32le", 1, "km"), F("posizione Z / position Z", 43, "f32le", 1, "km"),
                F("velocita' X / velocity X", 47, "f32le", 1, "km/s"), F("velocita' Y / velocity Y", 51, "f32le", 1, "km/s"), F("velocita' Z / velocity Z", 55, "f32le", 1, "km/s"),
                F("quaternione compresso (grezzo) / compressed quaternion (raw)", 59, "u32le"), F("quaternione, resto (grezzo) / overflow (raw)", 63, "u8"),
                F("velocita' angolare beccheggio / pitch rate", 64, "i16le", 1, "mrad/s"), F("velocita' angolare imbardata / yaw rate", 66, "i16le", 1, "mrad/s"), F("velocita' angolare rollio / roll rate", 68, "i16le", 1, "mrad/s"),
            } },
            // Lucky-7 (OK0SAT, 44406, GFSK 4800, raw 35-byte payload with no AX.25 header, "OK0SATLUCKY7" inside; layout from the public SatNOGS decoder description; the satellite re-entered on 2024-12-16):
            // checked on 6 real frames of its last day (mission counter 21407..35873 s, battery 3.64 V, MCU 50 C, 1.2 V rail 1.28 V). The 3.3 V rail reads 3.50 V with the 0.02 V step, a little high: shown as published
            new() { Kind = "csp", Name = "Lucky-7", MinLength = 35, Matches = new() { new() { Offset = 6, Value = 0x4F }, new() { Offset = 7, Value = 0x4B }, new() { Offset = 8, Value = 0x30 }, new() { Offset = 9, Value = 0x53 }, new() { Offset = 10, Value = 0x41 }, new() { Offset = 11, Value = 0x54 } }, Fields = new()
            {
                F("OBC (0x0080 = ridondante / redundant)", 0, "i16le"), F("contatore di missione / mission counter", 2, "u32be", 1, "s"), F("reset totali / total resets", 18, "u16be"), F("reset di scambio / swap resets", 20, "u16be"),
                F("batteria / battery", 22, "u8", 0.02, "V"), F("T MCU", 23, "i8", 1, "C"), F("T PA", 24, "i8", 1, "C"), F("corrente processore / processor current", 25, "u8", 1, "mA"),
                F("linea 3,3 V / rail", 26, "u8", 0.02, "V"), F("linea 1,2 V / rail", 27, "u8", 0.02, "V"),
                F("giroscopio X (2001 = spento) / gyro X", 28, "i16be", 1, "deg/s"), F("giroscopio Y / gyro Y", 30, "i16be", 1, "deg/s"), F("giroscopio Z / gyro Z", 32, "i16be", 1, "deg/s"), F("filo di sgancio / burnwire", 34, "u8"),
            } },
            // FrontierSat / CTS-SAT-1 (69015, GomSpace AX100 mode 5, raw CSP with no AX.25, beacon of 134 bytes: CSP header, type 1, "CTS1"; layout from the public SatNOGS decoder description of the team's radio packet document):
            // checked on a real frame of 2026-12-01 (beacon counter 3752, battery 15138 mV = 76 %, OBC 35.25 C, battery temperature 26.9 C; the same counter and clocks advance exactly across beacons of one pass).
            // The UNIX time in milliseconds and the free-text message are not shown
            new() { Kind = "csp", Name = "FrontierSat", MinLength = 82, Matches = new() { new() { Offset = 4, Value = 1 }, new() { Offset = 5, Value = 0x43 }, new() { Offset = 6, Value = 0x54 }, new() { Offset = 7, Value = 0x53 }, new() { Offset = 8, Value = 0x31 } }, Fields = new()
            {
                F("antenna attiva / active antenna", 9, "u8"), F("commutatore RF / RF switch mode", 10, "u8"), F("uptime OBC", 11, "u32le", 0.001, "s"), F("dall'ultimo uplink / since last uplink", 15, "u32le", 0.001, "s"),
                F("comandi in coda / queued", 29, "u16le"), F("comandi in attesa / pending", 31, "u16le"), F("contatore beacon / beacon count", 33, "u32le"), F("modo EPS / EPS mode", 37, "u8"), F("uptime EPS", 39, "u32le", 1, "s"),
                F("batteria / battery", 45, "u16le", 0.001, "V"), F("batteria carica / charge", 47, "u8", 1, "%"), F("T batteria 1 / battery 1", 50, "i16le", 0.01, "C"),
                F("potenza PCU ingresso / in", 60, "i32le", 0.01, "W"), F("potenza PCU uscita / out", 64, "i32le", 0.01, "W"), F("T OBC", 76, "i32le", 0.01, "C"), F("causa riavvio / reboot cause", 80, "u8"), F("stato operativo / op state", 81, "u8"),
            } },
            // UWE-4 (DP0UWH, 43880, 9600 baud AX.25 UI with the COMPASS header, housekeeping API 14; layout from the public SatNOGS decoder description): checked on a real frame of 2026-12-01 (uptime 172613 s,
            // battery A 3956 mV 69 %, battery B 4096 mV 83 %, frequency field 435600 kHz = the downlink). The satellite's UNIX time reads about 20 minutes before the observation, so it is not shown; the CRC is not checked
            new() { Callsign = "DP0UWH", MinLength = 56, Matches = new() { new() { Offset = 8, Value = 14 }, new() { Offset = 9, Value = 46 } }, Fields = new()
            {
                F("uptime", 27, "u32le", 1, "s"), F("T batteria A / battery A", 33, "i8", 1, "C"), F("carica batteria A / SoC A", 34, "i8", 1, "%"), F("T batteria B / battery B", 35, "i8", 1, "C"), F("carica batteria B / SoC B", 36, "i8", 1, "%"),
                F("corrente A / current A", 37, "i16le", 1, "mA"), F("tensione A / voltage A", 39, "i16le", 0.001, "V"), F("corrente B / current B", 41, "i16le", 1, "mA"), F("tensione B / voltage B", 43, "i16le", 0.001, "V"),
                F("potenza / power", 45, "i16le", 1, "mW"), F("T OBC", 47, "i8", 1, "C"), F("T pannello +X / panel +X", 48, "i8", 1, "C"), F("T pannello -X", 49, "i8", 1, "C"), F("T pannello +Y", 50, "i8", 1, "C"),
                F("T pannello -Y", 51, "i8", 1, "C"), F("T pannello +Z", 52, "i8", 1, "C"), F("T pannello -Z", 53, "i8", 1, "C"), F("frequenza / frequency", 54, "u16le", 1, "kHz", 400000),
            } },
            // KNACKSAT-2 (HS0K, 67683, 9600 baud AX.25 UI, beacon marked "BCN"; layout from the SatNOGS decoder description, MIT): checked on 12 real frames of 2026-12-01 (battery Vout/Vin 8.35 V, four battery
            // temperatures 33.5..33.8 C, heater counter 365 constant). There is no clock or counter in the frame; the solar-panel (MPPT) values are left out because many are zero or noise
            new() { Callsign = "HS0K", MinLength = 139, Matches = new() { new() { Offset = 0, Value = 0 }, new() { Offset = 1, Value = 0 } }, Fields = new()
            {
                F("contatore riscaldatore batteria / battery heater count", 105, "u16le"), F("T batteria 1 / battery 1", 107, "f32le", 1, "C"), F("T batteria 2", 111, "f32le", 1, "C"), F("T batteria 3", 115, "f32le", 1, "C"), F("T batteria 4", 119, "f32le", 1, "C"),
                F("batteria tensione uscita / output voltage", 123, "f32le", 1, "V"), F("batteria corrente uscita / output current", 127, "f32le", 1, "A"), F("batteria tensione ingresso / input voltage", 131, "f32le", 1, "V"), F("batteria corrente ingresso / input current", 135, "f32le", 1, "A"),
            } },
            // ERMINAZ-2 (101098 and 101095, raw CCSDS telemetry frame with no AX.25, space packet APID 300 = basic telemetry, big endian; layout from the public SatNOGS decoder description): checked on real frames of 2026-12-01
            // (battery 3.72 V, 98 %, temperature 22 C; the uptime rises exactly 60 s between two frames 60 s apart, the master frame counter by 1). Radio counters and the reset cause did not read believably and are left out
            new() { Kind = "csp", Name = "ERMINAZ-2", MinLength = 62, Matches = new() { new() { Offset = 4, Value = 0x18 }, new() { Offset = 6, Value = 0x01 }, new() { Offset = 7, Value = 0x2C } }, Fields = new()
            {
                F("contatore frame principale / master frame counter", 2, "u8"), F("corrente / current", 12, "i16be", 1, "mA"), F("tensione batteria / battery voltage", 14, "u16be", 0.001, "V"), F("T sensore / die", 18, "i8", 1, "C"), F("T", 19, "i8", 1, "C"),
                F("carica batteria / state of charge", 41, "u8", 1, "%"), F("T MCU", 42, "i8", 1, "C"), F("uptime", 58, "u32be", 1, "s"),
            } },
            // GRBBeta (60237, Technical University of Kosice; raw CSP packet with no AX.25, 79 bytes: 4-byte big-endian CSP header 0x859D4900 = source 2 port 9, then little-endian power-supply housekeeping, last 4 bytes CRC32; layout from the public
            // SatNOGS decoder description, which gives no units): checked on 21 real frames of 2026-12-09/10 (the difference total uptime minus uptime since reset is the same in every frame, 58750639 s; the uptime rises 15 s between frames 15 s apart;
            // battery 16.5 V, panels 8.5-9.1 V and 0.4-1.2 A in sun against about 1 V in eclipse). Voltages, currents and powers are read as mV, mA and mW; the two temperatures are raw numbers because their scale does not read believably;
            // the RTC is 0 (no GPS time) in every frame seen. The UHF/VHF text beacons ("U,...") of the same satellite are plain AX.25 text and are not decoded here
            new() { Kind = "csp", Name = "GRBBeta PSU", MinLength = 79, Matches = new() { new() { Offset = 0, Value = 0x85 }, new() { Offset = 1, Value = 0x9D }, new() { Offset = 2, Value = 0x49 }, new() { Offset = 3, Value = 0x00 } }, Fields = new()
            {
                F("ora RTC / RTC time (UNIX, 0 = nessun GPS)", 4, "u32le", 1, "s"), F("uptime dal reset / since reset", 8, "u32le", 1, "s"), F("uptime totale / total", 12, "u32le", 1, "s"), F("reset MCU / MCU resets", 16, "u32le"), F("causa ultimo reset / last reset source", 20, "u16le"),
                F("pacchetti ricevuti / packets received", 22, "u32le"), F("errori PSU / PSU errors", 26, "u32le"),
                F("pannello 1 tensione / PV1 voltage", 30, "u16le", 0.001, "V"), F("pannello 2 tensione / PV2 voltage", 32, "u16le", 0.001, "V"), F("pannello 3 tensione / PV3 voltage", 34, "u16le", 0.001, "V"),
                F("pannello 1 corrente / PV1 current", 36, "u16le", 1, "mA"), F("pannello 2 corrente / PV2 current", 38, "u16le", 1, "mA"), F("pannello 3 corrente / PV3 current", 40, "u16le", 1, "mA"),
                F("pannello 1 potenza / PV1 power", 42, "u16le", 1, "mW"), F("pannello 2 potenza / PV2 power", 44, "u16le", 1, "mW"), F("pannello 3 potenza / PV3 power", 46, "u16le", 1, "mW"),
                F("MPPT attivi (bit 0-2) / MPPT on", 48, "u8"), F("canali attivi (bit 1-6) / channels on", 49, "u8"), F("stato sistema / system state", 50, "u8"),
                F("uscita 1 corrente / output 1 current", 51, "u16le", 1, "mA"), F("uscita 2 corrente", 53, "u16le", 1, "mA"), F("uscita 3 corrente", 55, "u16le", 1, "mA"), F("uscita 4 corrente", 57, "u16le", 1, "mA"), F("uscita 5 corrente", 59, "u16le", 1, "mA"), F("uscita 6 corrente", 61, "u16le", 1, "mA"),
                F("uscita batteria non regolata corrente / unregulated battery output", 63, "u16le", 1, "mA"),
                F("batteria tensione / battery voltage", 65, "u16le", 0.001, "V"), F("batteria corrente carica / charge current", 67, "u16le", 1, "mA"), F("batteria corrente scarica / discharge current", 69, "u16le", 1, "mA"),
                F("T batteria (valore grezzo, scala ignota) / battery temperature (raw)", 71, "u16le"), F("T sistema (valore grezzo, scala ignota) / system temperature (raw)", 73, "u16le"),
            } },
            // CubeBel-2 (57175, BSU, AX.25 UI from EU11S, little endian; 25-byte radio-board beacon at the start of every frame, layout from the public SatNOGS decoder description): checked on 40 real frames of 2026-12-09 (the uptime counts
            // milliseconds and rises exactly 20000 between beacons 20 s apart, the TX counter by 1, bus 4.15 V). The power amplifier temperature is a raw number (scale unknown). The motherboard telemetry that follows in some frames is not decoded: its values did not read believably
            new() { Callsign = "EU11S", Name = "CubeBel-2", MinLength = 25, Fields = new()
            {
                F("tipo beacon / beacon id", 0, "u8"), F("uptime", 1, "u32le", 0.001, "s"), F("tensione bus / bus voltage", 5, "u16le", 0.001, "V"), F("reset totali / total resets", 7, "u8"), F("reset watchdog / watchdog resets", 8, "u8"),
                F("T amplificatore (valore grezzo, scala ignota) / PA temperature (raw)", 13, "u16le"), F("RX pacchetti totali / RX total", 20, "u8"), F("RX pacchetti validi / RX valid", 21, "u8"), F("TX potenza / TX power", 23, "i8", 1, "dBm"), F("TX contatore / TX count", 24, "u8"),
            } },
            // CatSat (60246, raw CSP beacons with no AX.25, type 1 "crit1", big endian; layout from the SatNOGS decoder description, the scales are inferred and not documented by the team): checked on 30+ frames of 2026-11-28
            // (the element clock equals the observation time within a second, boot count constant, battery 16 V, its current positive in sun and negative in eclipse). Temperatures of the OBC and the radio board are read as tenths of a degree
            new() { Kind = "csp", Name = "CatSat", MinLength = 74, Matches = new() { new() { Offset = 5, Value = 1 }, new() { Offset = 7, Value = 0x02 }, new() { Offset = 8, Value = 0x9A } }, Fields = new()
            {
                F("T MCU OBC (scala presunta / assumed)", 17, "i16be", 0.1, "C"), F("avvii OBC / OBC boots", 19, "u16be"), F("orologio OBC / OBC clock (UNIX)", 21, "u32be", 1, "s"), F("batteria BPX / BPX battery", 33, "u16be", 0.001, "V"), F("T BPX", 35, "i16be", 1, "C"),
                F("T scheda radio / radio board (scala presunta / assumed)", 49, "i16be", 0.1, "C"), F("modo batteria P60 / battery mode", 69, "u8"), F("batteria P60 / P60 battery", 70, "u16be", 0.001, "V"), F("corrente batteria P60 / battery current", 72, "i16be", 1, "mA"),
            } },
            // Spirone (66657, Sejong University, AX.25 UI with the same callsign twice, beacon marked "SPI>", big endian; layout from the SatNOGS decoder description, units not stated by the team): checked on real frames of 2026-11-30 and
            // 2026-12-01 (elapsed time rises as the wall clock does: +7286 s against +7292 s; battery 8.24 V, temperatures 14-22 C). Voltage and current are read as mV and mA; position and velocity are not filled in yet, and the satellite date is wrong
            new() { MinLength = 143, Matches = new() { new() { Offset = 4, Value = 0x53 }, new() { Offset = 5, Value = 0x50 }, new() { Offset = 6, Value = 0x49 }, new() { Offset = 7, Value = 0x3E } }, Name = "Spirone", Fields = new()
            {
                F("modo batteria (0 init, 1 sottotensione, 2 sicuro, 3 nominale, 4 pieno) / battery mode", 40, "u8"), F("batteria tensione (presunta mV) / battery voltage", 41, "u16be", 0.001, "V"), F("batteria corrente (presunta mA) / battery current", 43, "u16be", 1, "mA"),
                F("tempo trascorso / elapsed time", 124, "u32be", 1, "s"), F("T OBC 1", 133, "i8", 1, "C"), F("T OBC 2", 134, "i8", 1, "C"), F("T P31U 1", 135, "i8", 1, "C"), F("T P31U 2", 136, "i8", 1, "C"), F("T P31U 3", 137, "i8", 1, "C"), F("T P31U 4", 138, "i8", 1, "C"),
                F("T BP4 1", 139, "i8", 1, "C"), F("T BP4 2", 140, "i8", 1, "C"), F("T scheda AX100 / board", 141, "i8", 1, "C"), F("T PA AX100", 142, "i8", 1, "C"),
            } },
            // Sharjahsat-1 (A60UOS, 55104, AX.25 UI, "ESER" telemetry packet 0x50, little endian; the battery formulas are the ones in the team's description): checked on two real frames of 2026-11-30 (uptime 87789 s and 117239 s, the
            // difference 29450 s equals the satellite's own RTC difference; battery 8.01 V and 8.16 V agree with the EPS value; temperatures 10-15 C). The on-board UNIX time is half a year off and the first OBC voltage does not read the battery: both left out
            new() { Callsign = "A60UOS", MinLength = 75, Matches = new() { new() { Offset = 0, Value = 0x45 }, new() { Offset = 1, Value = 0x53 }, new() { Offset = 2, Value = 0x45 }, new() { Offset = 3, Value = 0x52 }, new() { Offset = 4, Value = 0x50 } }, Fields = new()
            {
                F("riavvii / restarts", 12, "u16le"), F("uptime", 15, "u32le", 1, "s"), F("batteria tensione / battery voltage", 55, "u16le", 0.008993, "V"), F("batteria corrente / battery current", 57, "i16le", 14.662757, "mA"),
                F("T scheda / board", 67, "u16le", 0.372434, "C", -273.15), F("T batteria 1 / battery 1", 69, "u16le", 0.3976, "C", -238.57), F("T batteria 2", 71, "u16le", 0.3976, "C", -238.57), F("T batteria 3", 73, "u16le", 0.3976, "C", -238.57),
            } },
            // CPSAT / CPSat1 (100956, Chosun University, AX.25 UI with the callsign CPSAT1 twice carrying a CCSDS packet, 10 beacon modes every 20 s selected by the byte at info offset 16; layout and scale factors from the team's public
            // telemetry tables): modes 2, 3, 4 and 5 checked on real frames of 2026-11-27 and 2026-12-01 (battery 8.19 V = last-known 8192 mV, charge 92 %, uptime counters monotonic and equal to the spacecraft clock minus the boot time,
            // boot count 25 -> 26 at the reboot of 2026-11-29). Modes 1, 6-10 are not read; open solar-array sensors (about 230 C) and the gyro/magnetometer values (no unit given) are left out. Battery current is read as mA (assumed)
            new() { Callsign = "CPSAT1", Name = "CPSAT BCN_COMMON", MinLength = 232, Matches = new() { new() { Offset = 0, Value = 0x09 }, new() { Offset = 1, Value = 0x03 }, new() { Offset = 16, Value = 2 } }, Fields = new()
            {
                F("contatore comandi / command count", 17, "u8"), F("contatore errori / error count", 18, "u8"), F("versione software / software version", 24, "u8"), F("contatore beacon / beacon frame", 28, "u8"),
                F("batteria tensione / battery voltage", 40, "u16le", 0.008993, "V"), F("batteria corrente (presunta mA) / battery current", 42, "u16le", 14.662757, "mA"), F("bus 5 V", 44, "u16le", 0.005865, "V"), F("bus 3,3 V / 3V3", 48, "u16le", 0.004311, "V"),
                F("uptime TRS", 96, "u32le", 1, "s"), F("uptime RCV", 100, "u32le", 1, "s"), F("modo batteria (1 critico, 2 sicuro, 3 normale) / battery mode", 144, "u8"), F("batteria ultima nota / last known", 148, "u16le", 1, "mV"), F("carica batteria / state of charge", 151, "u8", 1, "%"),
                F("eventi info / info events", 154, "u16le"), F("eventi errore / error events", 156, "u16le"), F("avvii / boot count", 228, "u32le"),
            } },
            new() { Callsign = "CPSAT1", Name = "CPSAT BCN_TEMP", MinLength = 111, Matches = new() { new() { Offset = 0, Value = 0x09 }, new() { Offset = 1, Value = 0x03 }, new() { Offset = 16, Value = 3 } }, Fields = new()
            {
                F("T scheda madre batteria / battery motherboard", 22, "u16le", 0.372434, "C", -273.15), F("T scheda madre EPS / EPS motherboard", 68, "u16le", 0.372434, "C", -273.15), F("T scheda figlia EPS / EPS daughterboard", 70, "u16le", 0.372434, "C", -273.15),
                F("T amplificatore / power amplifier", 74, "u16le", -0.07669, "C", 195.6307), F("T oscillatore locale / local oscillator", 76, "u16le", -0.07669, "C", 195.6307), F("T OBC", 78, "i16le", 0.1, "C"),
                F("T ICM", 108, "i16le", 0.00306, "C", 20), F("T MTM", 110, "u8", 0.784314, "C", -75),
            } },
            new() { Callsign = "CPSAT1", Name = "CPSAT BCN_EPS1", MinLength = 156, Matches = new() { new() { Offset = 0, Value = 0x09 }, new() { Offset = 1, Value = 0x03 }, new() { Offset = 16, Value = 4 } }, Fields = new()
            {
                F("BCR corrente uscita / BCR output current", 34, "u16le", 0.014662757, "A"), F("BCR tensione uscita / BCR output voltage", 36, "u16le", 0.008993157, "V"), F("bus 12 V", 44, "u16le", 0.01349, "V"),
                F("batteria tensione uscita / battery output voltage", 48, "u16le", 0.008978, "V"), F("bus 5 V", 52, "u16le", 0.005865, "V"), F("bus 3,3 V / 3V3", 56, "u16le", 0.004311, "V"), F("carica batteria / state of charge", 152, "u8", 1, "%"),
            } },
            new() { Callsign = "CPSAT1", Name = "CPSAT BCN_BAT", MinLength = 72, Matches = new() { new() { Offset = 0, Value = 0x09 }, new() { Offset = 1, Value = 0x03 }, new() { Offset = 16, Value = 5 } }, Fields = new()
            {
                F("batteria tensione / battery voltage", 32, "u16le", 0.008993, "V"), F("bus 5 V", 42, "u16le", 0.005865, "V"), F("bus 3,3 V / 3V3", 46, "u16le", 0.004311, "V"), F("T scheda madre / motherboard", 38, "u16le", 0.372434, "C", -273.15),
                F("T batteria 1 / battery 1", 48, "u16le", 0.3976, "C", -238.57), F("T batteria 2", 50, "u16le", 0.3976, "C", -238.57), F("T batteria 3", 52, "u16le", 0.3976, "C", -238.57), F("T batteria 4", 54, "u16le", 0.3976, "C", -238.57),
            } },
            // SCION-X / INSPIRESat 6 (69880, AX.25 UI BN0SCX, 256-byte info field, little endian; layout and scales from the team's public telemetry spreadsheet): checked ONLY on the team's ground-test reference frame, no real on-orbit frame
            // was available (SatNOGS has none usable). Cross-checks passed there (4 x 3.959 V = bus battery 15.78 V, rails 3.30 V and 6.98 V). Solar-panel temperatures (sentinels), state of charge (unknown scale) and the ADCS/X-band/payload blocks are left out
            new() { Callsign = "BN0SCX", Name = "SCION-X", MinLength = 190, Matches = new(), Fields = new()
            {
                F("ora OBC / OBC time (UNIX)", 3, "u32le", 1, "s"), F("modo (0 Phoenix, 1 Safe, 2 Charging, 3 Xband, 10 HyperSCAN, 11 CIP, 255 Reentry) / mode", 7, "u8"), F("riavvii software / FSW reboots", 9, "u16le"), F("comandi accettati / commands accepted", 11, "u16le"), F("comandi rifiutati / commands rejected", 13, "u16le"),
                F("batteria bus tensione / bus battery voltage", 162, "u16le", 0.001, "V"), F("batteria principale tensione / main battery voltage", 166, "u16le", 0.001, "V"), F("batteria principale corrente / main battery current", 168, "i16le", 0.001, "A"),
                F("T batteria 1 / battery 1", 172, "i8", 1, "C"), F("T batteria 2", 173, "i8", 1, "C"), F("T batteria 3", 174, "i8", 1, "C"), F("T scheda principale / main board", 180, "i8", 1, "C"), F("T scheda distribuzione / distribution board", 181, "i8", 1, "C"), F("T CDH 3V3", 182, "i8", 1, "C"),
                F("linea CDH 3,3 V / CDH rail", 183, "u16le", 0.001, "V"), F("linea UHF 7 V / UHF rail", 187, "u16le", 0.001, "V"),
            } },
            // Snuglite-I (SNUGLITE, 43784, GFSK, frames with plain ASCII callsigns "DS0DH" and no AX.25 shift, a CSP header and 32 trailing Reed-Solomon bytes; 214-byte "full" and 97-byte "simple" beacons, big endian; layout from the public
            // SatNOGS decoder description): checked on real frames of 2026-12-01 (firmware 7, clock 18:38:58 against the observation start 18:37:02, battery 8167 mV mode 3, quaternion norm 1.0000, 13 plausible temperatures).
            // Solar voltages/currents (unit unknown), gyro floats and the position (all 0xFF = no fix) are left out
            new() { Kind = "csp", Name = "Snuglite-I", MinLength = 214, Matches = new() { new() { Offset = 0, Value = 0x44 }, new() { Offset = 1, Value = 0x53 }, new() { Offset = 2, Value = 0x30 }, new() { Offset = 3, Value = 0x44 }, new() { Offset = 4, Value = 0x48 }, new() { Offset = 7, Value = 0x44 }, new() { Offset = 8, Value = 0x53 }, new() { Offset = 9, Value = 0x30 }, new() { Offset = 10, Value = 0x44 }, new() { Offset = 11, Value = 0x48 }, new() { Offset = 20, Value = 0x53 }, new() { Offset = 21, Value = 0x4E }, new() { Offset = 22, Value = 0x55 }, new() { Offset = 23, Value = 0x47 }, new() { Offset = 24, Value = 0x4C }, new() { Offset = 25, Value = 0x3E }, new() { Offset = 178, Value = 0x3C }, new() { Offset = 179, Value = 0x49 } }, Fields = new()
            {
                F("firmware", 26, "u8"), F("anno-2000 / year-2000", 27, "u8"), F("mese / month", 28, "u8"), F("giorno / day", 29, "u8"), F("ora / hour", 30, "u8"), F("minuto / minute", 31, "u8"), F("secondo / second", 32, "u8"), F("modo batteria / battery mode", 58, "u8"), F("batteria tensione / battery voltage", 59, "u16be", 0.001, "V"), F("batteria corrente / battery current", 61, "u16be", 1, "mA"),
                F("quaternione w / quaternion w", 88, "f32be"), F("quaternione x / quaternion x", 92, "f32be"), F("quaternione y / quaternion y", 96, "f32be"), F("quaternione z / quaternion z", 100, "f32be"), F("modo operativo (1 standby) / op mode", 157, "u8"),
                F("T +X", 162, "i8", 1, "C"), F("T +Y", 163, "i8", 1, "C"), F("T -X", 164, "i8", 1, "C"), F("T -Y", 165, "i8", 1, "C"), F("T -Z", 166, "i8", 1, "C"), F("T OBC 1", 167, "i8", 1, "C"), F("T OBC 2", 168, "i8", 1, "C"), F("T EPS 1", 169, "i8", 1, "C"), F("T EPS 2", 170, "i8", 1, "C"), F("T EPS 3", 171, "i8", 1, "C"), F("T EPS 4", 172, "i8", 1, "C"), F("T UHF 1", 173, "i8", 1, "C"), F("T UHF 2", 174, "i8", 1, "C"),
            } },
            new() { Kind = "csp", Name = "Snuglite-I (semplice / simple)", MinLength = 97, Matches = new() { new() { Offset = 0, Value = 0x44 }, new() { Offset = 1, Value = 0x53 }, new() { Offset = 2, Value = 0x30 }, new() { Offset = 3, Value = 0x44 }, new() { Offset = 4, Value = 0x48 }, new() { Offset = 7, Value = 0x44 }, new() { Offset = 8, Value = 0x53 }, new() { Offset = 9, Value = 0x30 }, new() { Offset = 10, Value = 0x44 }, new() { Offset = 11, Value = 0x48 }, new() { Offset = 20, Value = 0x53 }, new() { Offset = 21, Value = 0x4E }, new() { Offset = 22, Value = 0x55 }, new() { Offset = 23, Value = 0x47 }, new() { Offset = 24, Value = 0x4C }, new() { Offset = 25, Value = 0x3E }, new() { Offset = 61, Value = 0x3C }, new() { Offset = 62, Value = 0x49 } }, Fields = new()
            {
                F("firmware", 26, "u8"), F("anno-2000 / year-2000", 27, "u8"), F("mese / month", 28, "u8"), F("giorno / day", 29, "u8"), F("ora / hour", 30, "u8"), F("minuto / minute", 31, "u8"), F("secondo / second", 32, "u8"), F("modo batteria / battery mode", 58, "u8"), F("batteria tensione / battery voltage", 59, "u16be", 0.001, "V"),
            } },
            // Snuglite-III (DS0DH, SatNOGS id 98497, AX.25 UI plus CSP, "SNUGL3>" marker, big endian; layout from the public SatNOGS decoder description): checked on 7 real frames of 2026-12-01 (GPS time of week 232369000 ms = Tuesday
            // 16:32:49 exactly, orbit radius 6952 km, speed 7.66 km/s, battery 8148 mV). Positions are read as centimetres (my fit), quaternions and the sun flags are left out
            new() { Callsign = "DS0DH", Name = "Snuglite-III", MinLength = 192, Matches = new() { new() { Offset = 4, Value = 0x53 }, new() { Offset = 5, Value = 0x4E }, new() { Offset = 6, Value = 0x55 }, new() { Offset = 7, Value = 0x47 }, new() { Offset = 8, Value = 0x4C }, new() { Offset = 9, Value = 0x33 }, new() { Offset = 10, Value = 0x3E } }, Fields = new()
            {
                F("ultimo comando / last TC number", 11, "u8"), F("contatore comandi / TC counter", 12, "u8"), F("anno-2000 / year-2000", 13, "u8"), F("mese / month", 14, "u8"), F("giorno / day", 15, "u8"), F("ora / hour", 16, "u8"), F("minuto / minute", 17, "u8"), F("secondo / second", 18, "u8"), F("GPS ora della settimana / GPS time of week", 19, "i32be", 0.001, "s"),
                F("GPS frazione / GPS fraction", 23, "i32be", 1), F("flag posizione / position flag", 27, "u8"),
                F("posizione X / position X (ECEF)", 28, "i32be", 0.00001, "km"), F("posizione Y / position Y", 32, "i32be", 0.00001, "km"), F("posizione Z / position Z", 36, "i32be", 0.00001, "km"),
                F("velocita' X / velocity X", 40, "i32be", 0.00001, "km/s"), F("velocita' Y / velocity Y", 44, "i32be", 0.00001, "km/s"), F("velocita' Z / velocity Z", 48, "i32be", 0.00001, "km/s"),
                F("modo batteria / battery mode", 52, "u8"), F("batteria tensione / battery voltage", 53, "u16be", 0.001, "V"),
            } },
            // InnoSat16 (64878, AX.25 UI "BEACON" from RS92S7, 56-byte info, little endian; layout from the public SatNOGS decoder description): checked on 5 beacons of 2026-12-01 (two EPS units agree within 4 mV, 12.36 V battery,
            // boot counts constant, consumption 693-764 mA). Sensor value 0x7F = absent. The ADCS/radio tail does not read believably and is left out; there is no on-board clock
            new() { Callsign = "RS92S7", Name = "InnoSat16", MinLength = 33, Matches = new() { new() { Offset = 0, Value = 1 }, new() { Offset = 1, Value = 2 } }, Fields = new()
            {
                F("EPS1 modo / mode", 1, "u8"), F("EPS1 consumo / consumption", 2, "u16le", 1, "mA"), F("EPS1 corrente solare / solar current", 4, "u16le", 1, "mA"), F("EPS1 batteria / battery", 6, "u16le", 0.001, "V"), F("EPS1 T batteria / battery", 8, "i8", 1, "C"),
                F("EPS1 T pannello Y+ / panel", 9, "i8", 1, "C"), F("EPS1 T pannello Y-", 10, "i8", 1, "C"), F("EPS1 T pannello X+", 11, "i8", 1, "C"), F("EPS1 T pannello X-", 12, "i8", 1, "C"), F("EPS1 stato / status", 13, "u16le"), F("EPS1 avvii / boots", 15, "u16le"),
                F("EPS2 modo / mode", 17, "u8"), F("EPS2 consumo / consumption", 18, "u16le", 1, "mA"), F("EPS2 corrente solare / solar current", 20, "u16le", 1, "mA"), F("EPS2 batteria / battery", 22, "u16le", 0.001, "V"), F("EPS2 T batteria / battery", 24, "i8", 1, "C"),
                F("EPS2 stato / status", 29, "u16le"), F("EPS2 avvii / boots", 31, "u16le"),
            } },
            // GBSAT (KAIST GBSAT0, SatNOGS id 98243, AX.25 UI from GBSAT0 to KAIST0, 68-byte info, little endian; layout from the public SatNOGS decoder description, whose time epoch is WRONG: the seconds counter has an unknown
            // epoch, it only differs correctly between frames, so it is shown as a plain counter): checked on frames of 2026-11-20 and 11-23 (battery 15.78 V and 16.07 V, current -169 mA / +128 mA in sun, TX counter +1 per beacon)
            new() { Callsign = "GBSAT0", Name = "GBSAT", MinLength = 68, Matches = new() { new() { Offset = 1, Value = 0x11 }, new() { Offset = 2, Value = 0x01 }, new() { Offset = 3, Value = 0x50 } }, Fields = new()
            {
                F("contatore beacon / beacon counter", 0, "u8"), F("contatore secondi (epoca ignota) / seconds counter (unknown epoch)", 4, "u32le", 1, "s"),
                F("posizione X (0 = nessun fix) / position X (ECEF)", 8, "i32le"), F("posizione Y / position Y", 12, "i32le"), F("posizione Z / position Z", 16, "i32le"),
                F("modo 1 / mode 1", 20, "u8"), F("modo 2 / mode 2", 21, "u8"), F("modo 3 / mode 3", 22, "u8"), F("pagine registro stato / status-log pages", 29, "u16le"), F("pagine ispezione / inspection pages", 31, "u16le"),
                F("contatore TX / TX counter", 50, "u8"), F("potenza solare 1 / solar power 1", 53, "u8", 0.1, "W"), F("potenza solare 2", 54, "u8", 0.1, "W"), F("potenza solare 3", 55, "u8", 0.1, "W"), F("potenza solare 4", 56, "u8", 0.1, "W"),
                F("batteria tensione / battery voltage", 57, "u16le", 0.001, "V"), F("batteria corrente / battery current", 59, "i16le", 1, "mA"),
                F("T 1", 61, "i8", 1, "C"), F("T 2", 62, "i8", 1, "C"), F("T 3", 63, "i8", 1, "C"),
            } },
            // Geoscan-Edelveis (RS20S, 53385, FSK 9600; layout from the public SatNOGS decoder description): checked on 49 real SatNOGS frames of 2024-02-17/18 (clock matches the pass time,
            // battery 2.8-3.0 V per cell, panel current 0.002 A in eclipse to 0.24 A in sun, panel temperatures -7..+43 C); the Z+ sensor always reads -128 (not fitted)
            new() { Callsign = "RS20S", MinLength = 26, Fields = new()
            {
                F("ora OBC / OBC time (UNIX)", 0, "u32le", 1, "s"), F("corrente consumo / consumption current", 4, "u16le", 0.0000766, "A"), F("corrente pannelli / solar current", 6, "u16le", 0.00003076, "A"),
                F("batteria 1 / battery 1", 8, "u16le", 0.00006928, "V"), F("batteria 2 / battery 2", 10, "u16le", 0.00013856, "V"),
                F("T X+", 12, "i8", 1, "C"), F("T X-", 13, "i8", 1, "C"), F("T Y+", 14, "i8", 1, "C"), F("T Y-", 15, "i8", 1, "C"), F("T Z+ (non montato / not fitted)", 16, "i8", 1, "C"), F("T Z-", 17, "i8", 1, "C"),
                F("T cella 1 / cell 1", 18, "i8", 1, "C"), F("T cella 2 / cell 2", 19, "i8", 1, "C"),
                F("carico CPU / CPU load", 20, "u8", 0.390625, "%"), F("avvii OBC / OBC boots", 21, "u16le", 1, "", -7476), F("avvii COMM / COMM boots", 23, "u16le", 1, "", -1505), F("RSSI", 25, "i8", 1, "dBm", -99),
            } },
            // MySat-1 (A68MY): real frame, 42-byte info field: reset counter 22, UNIX time May 2019, 3.3 V rail, battery 8.3 V, temperatures 7..12 C
            new() { Callsign = "A68MY", MinLength = 42, Fields = new()
            {
                F("modo OBC / OBC mode", 5, "u8"), F("reset OBC / OBC resets", 6, "u32le"), F("uptime OBC", 10, "u32le", 1, "s"), F("avvii EPS / EPS boots", 15, "u32le"),
                F("ora UNIX / UNIX time", 21, "u32le", 1, "s"),
                F("T OBC", 25, "u8", 1, "C", -128), F("T scheda figlia / daughter board", 26, "u8", 1, "C", -128), F("T batteria / battery", 27, "u8", 1, "C", -128),
                F("T EPS", 28, "u8", 1, "C", -128), F("T antenne / antennas", 29, "u8", 1, "C", -128), F("T TRXVU", 30, "u8", 1, "C", -128), F("T ADCS", 31, "u8", 1, "C", -128),
                F("OBC 3,3 V", 32, "u8", 0.1, "V"), F("OBC 5 V", 33, "u8", 0.1, "V"), F("TRXVU", 34, "u8", 0.1, "V"), F("batteria / battery", 35, "u8", 0.1, "V"),
                F("corrente 5 V / 5 V current", 36, "u16le", 0.001, "A"), F("corrente pannelli / PV current", 38, "u16le", 0.001, "A"), F("corrente totale / total current", 40, "u16le", 0.001, "A"),
            } },
        };
    }
}
