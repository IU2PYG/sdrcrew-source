using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Binary telemetry beacons that need more than a flat field table (bit fields, packet headers):
    /// QUBE (Würzburg, CSP + COMPASS beacon), AEPEX (LASP, CCSDS space packet with the full software status) CP16/SAL-E (Cal Poly, AX.25 + IPv4/UDP + fixed binary block),
    /// BOTAN and SLEDGE.
    /// Layouts from the satnogs-decoders kaitai files, checked on real frames from the SatNOGS network
    /// (battery voltages, sun vector and quaternion lengths, dates).
    /// </summary>
    public static class SatBinaryBeacons
    {
        private static string Callsign(byte[] f, int at)
        {
            var c = new char[6];
            for (var k = 0; k < 6; k++) c[k] = (char)(f[at + k] >> 1);
            return new string(c).Trim();
        }

        private static string F(double v, string fmt = "0.###") => v.ToString(fmt, CultureInfo.InvariantCulture);

        private static void Add(List<string> l, string name, string value) => l.Add("    " + name + " = " + value);

        /// <summary>The telemetry lines of a QUBE, AEPEX or CP16 frame; empty for any other frame.</summary>
        public static IReadOnlyList<string> Describe(byte[] f)
        {
            if (f.Length < 24) return Array.Empty<string>();
            var dest = Callsign(f, 0); var src = Callsign(f, 7);
            if (src.StartsWith("DP2QU", StringComparison.Ordinal)) return Qube(f);
            if (src == "SPRITE") return Sprite(f);
            if (src == "KE5DTW") return Armadillo(f);
            if (src == "APX" || dest == "LASP" || dest == "APX") return Aepex(f);
            if (src == "KK6HIT") return Cp16(f);
            if (dest.StartsWith("JS1Y", StringComparison.Ordinal)) return Botan(f);
            if (dest == "ABCDEF" && src == "ESGS01") return Sledge(f);      // the default callsigns of EnduroSat radios
            return Array.Empty<string>();
        }

        // ---- BOTAN --------------------------------------------------------------------------------------

        private static IReadOnlyList<string> Botan(byte[] f)
        {
            // 86-byte housekeeping beacon: type 0x11 at 17, sequence number 19-21, header 0x33 at 22, big-endian values; no published conversion, so the sensors stay raw counts
            if (f.Length != 86 || f[17] != 0x11 || f[18] != 0xFF || f[22] != 0x33) return Array.Empty<string>();
            int U16(int o) => (f[o] << 8) | f[o + 1];
            string Words(int at, int n) => string.Join(" / ", Enumerable.Range(0, n).Select(k => U16(at + 2 * k).ToString(CultureInfo.InvariantCulture)));
            string Bytes(int at, int n) => string.Join(" / ", Enumerable.Range(at, n).Select(k => f[k].ToString(CultureInfo.InvariantCulture)));
            var raw = Loc.T("valori grezzi", "raw values");
            var l = new List<string> { "    [BOTAN · " + Loc.T("beacon di telemetria", "telemetry beacon") + "]" };
            Add(l, Loc.T("numero di sequenza", "sequence number"), ((f[19] << 16) | (f[20] << 8) | f[21]).ToString(CultureInfo.InvariantCulture));
            Add(l, Loc.T("tempo di bordo", "on-board time"), $"{U16(26)} {Loc.T("giorni", "days")} {f[25]:00}:{f[24]:00}:{f[23]:00}");
            Add(l, Loc.T("temperature facce", "face temperatures") + " +X/-X/+Y/-Y/+Z/-Z", Words(28, 6) + " (" + raw + ")");
            Add(l, Loc.T("tensioni pannelli", "panel voltages") + " -X/+Y/-Y/+Z/-Z", Words(43, 5) + " (" + raw + ")");
            Add(l, Loc.T("correnti pannelli", "panel currents") + " -X/+Y/-Y/+Z/-Z", Bytes(53, 5) + " (" + raw + ")");
            Add(l, Loc.T("batteria: temperatura / tensione / corrente", "battery: temperature / voltage / current"), $"{f[58]} / {f[59]} / {U16(60)} ({raw})");
            Add(l, Loc.T("riavvii del computer", "computer resets"), f[77].ToString(CultureInfo.InvariantCulture));
            Add(l, "RSSI", f[78] + " (" + raw + ")");
            Add(l, Loc.T("missione in corso / eseguite", "current mission / count"), f[83] + " / " + f[84]);
            return l;
        }

        // ---- SPRITE -------------------------------------------------------------------------------------

        private static IReadOnlyList<string> Sprite(byte[] f)
        {
            // CCSDS space packet (APID 1) after the AX.25 header: 6 primary + 6 secondary header bytes, then the software status block; all big-endian
            const int info = 16, s = info + 12;
            if (f.Length < s + 124 || f[info] != 0x08 || f[info + 1] != 0x01) return Array.Empty<string>();
            int U16(int o) => (f[o] << 8) | f[o + 1];
            uint U32(int o) => ((uint)f[o] << 24) | ((uint)f[o + 1] << 16) | ((uint)f[o + 2] << 8) | f[o + 3];
            var raw = Loc.T("valori grezzi", "raw values");
            string Mode(int v) => v switch { 0 => "PHOENIX", 1 => "SAFE", 2 => "NOMINAL", _ => v.ToString(CultureInfo.InvariantCulture) };
            string OnOff(int bit, byte v) => ((v >> bit) & 1) != 0 ? "1" : "0";
            var l = new List<string> { "    [SPRITE · " + Loc.T("stato del software di bordo", "on-board software status") + "]" };
            Add(l, Loc.T("tempo di bordo", "on-board time"), U32(info + 6).ToString(CultureInfo.InvariantCulture) + " s");
            Add(l, Loc.T("modo di sistema", "system mode"), Mode(f[s + 22]));
            Add(l, Loc.T("comandi: ricevuti / rifiutati / eseguiti", "commands: received / rejected / executed"), $"{U16(s)} / {U16(s + 4)} / {U16(s + 6)}");
            Add(l, Loc.T("tempo dall'ultimo pacchetto ricevuto", "time since the last packet received"), U32(s + 16).ToString(CultureInfo.InvariantCulture) + " s");
            Add(l, Loc.T("batteria viva", "battery alive"), f[s + 20] != 0 ? Loc.T("sì", "yes") : Loc.T("no", "no"));
            Add(l, Loc.T("alimentazioni accese", "power switches on") + " htr2/hvps/relay/det/deploy/sband/uhf/adcs", string.Join(" ", Enumerable.Range(0, 8).Select(k => OnOff(7 - k, f[s + 15]))));
            Add(l, Loc.T("temperatura radio UHF", "UHF radio temperature"), ((sbyte)f[s + 30]).ToString(CultureInfo.InvariantCulture) + " °C");
            Add(l, Loc.T("tensioni batterie 1 / 2", "battery 1 / 2 voltages"), $"{U16(s + 118)} / {U16(s + 120)} ({raw})");
            Add(l, Loc.T("tensione di bus", "bus voltage"), $"{U16(s + 92)} ({raw})");
            return l;
        }

        // ---- ARMADILLO ----------------------------------------------------------------------------------

        private static IReadOnlyList<string> Armadillo(byte[] f)
        {
            // 256-byte frame: 5 magic bytes, then little-endian fields; position in km and velocity in km/s, battery in mV, currents in mA
            const int p = 16 + 5;
            if (f.Length != 272 || f[16] != 0x08 || f[17] != 0x17) return Array.Empty<string>();
            uint U32(int o) => BitConverter.ToUInt32(f, o);
            float Fl(int o) => BitConverter.ToSingle(f, o);
            var l = new List<string> { "    [ARMADILLO · " + Loc.T("telemetria di bordo", "on-board telemetry") + "]" };
            Add(l, Loc.T("ora del giorno di bordo", "spacecraft time of day"), U32(p).ToString(CultureInfo.InvariantCulture) + " s");
            Add(l, Loc.T("tempo dall'ultimo riavvio", "time since last reboot"), U32(p + 4).ToString(CultureInfo.InvariantCulture) + " s");
            Add(l, Loc.T("posizione X/Y/Z", "position X/Y/Z"), $"{F(Fl(p + 12), "0.0")} / {F(Fl(p + 16), "0.0")} / {F(Fl(p + 20), "0.0")} km");
            Add(l, Loc.T("velocità X/Y/Z", "velocity X/Y/Z"), $"{F(Fl(p + 24), "0.00")} / {F(Fl(p + 28), "0.00")} / {F(Fl(p + 32), "0.00")} km/s");
            var pw = f[p + 36];
            Add(l, Loc.T("modo", "mode"), (pw & 1) != 0 ? Loc.T("basso consumo", "low power") : Loc.T("normale", "nominal"));
            Add(l, "GPS / ADC / " + Loc.T("antenna", "antenna") + " / PDD", string.Join(" ", new[] { 4, 3, 2, 1 }.Select(k => ((pw >> k) & 1).ToString(CultureInfo.InvariantCulture))));
            Add(l, Loc.T("batteria", "battery"), BitConverter.ToUInt16(f, p + 37).ToString(CultureInfo.InvariantCulture) + " mV");
            Add(l, Loc.T("corrente in ingresso / uscita", "input / output current"), $"{BitConverter.ToUInt16(f, p + 39)} / {BitConverter.ToUInt16(f, p + 41)} mA");
            Add(l, Loc.T("riavvii", "boot count"), U32(p + 43).ToString(CultureInfo.InvariantCulture));
            return l;
        }

        // ---- SLEDGE -------------------------------------------------------------------------------------

        private static IReadOnlyList<string> Sledge(byte[] f)
        {
            // the telemetry packet comes cut in blocks: 4 header bytes (bit 4 of the last = block), piece, offset and total length (big-endian)
            const int info = 16; var n = f.Length - info;
            if (n < 12 || (f[info + 3] & 0x10) == 0) return Array.Empty<string>();
            uint Be(int o) => ((uint)f[o] << 24) | ((uint)f[o + 1] << 16) | ((uint)f[o + 2] << 8) | f[o + 3];
            var off = Be(f.Length - 8); var total = Be(f.Length - 4); var body = f.AsSpan(info + 4, n - 12).ToArray();
            var l = new List<string>();
            if (off == 0 && body.Length >= 52 && ((body[0] << 8 | body[1]) & 0x7FF) == 0xF1)
            {
                var d = body.AsSpan(16).ToArray(); var ts = BitConverter.ToDouble(d, 0);
                l.Add("    [SLEDGE · " + Loc.T("alimentazione", "power system") + "]");
                if (ts > 1e9 && ts < 4e9) Add(l, Loc.T("data/ora bordo", "on-board time"), DateTimeOffset.FromUnixTimeSeconds((long)ts).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC");
                Add(l, Loc.T("canali accesi (1-9)", "channels on (1-9)"), string.Join(" ", Enumerable.Range(8, 9).Select(k => d[k] != 0 ? "1" : "0")));
                Add(l, Loc.T("correnti canali", "channel currents") + " 1-9", string.Join(" / ", Enumerable.Range(0, 9).Select(k => BitConverter.ToUInt16(d, 18 + 2 * k).ToString(CultureInfo.InvariantCulture))) + " (" + Loc.T("valori grezzi", "raw values") + ")");
            }
            else if (off == 65 && total == 136 && body.Length >= 62)
            {
                l.Add("    [SLEDGE · " + Loc.T("batterie e spiegamenti", "batteries and deployments") + "]");
                Add(l, Loc.T("tensione batteria 1", "battery 1 voltage"), F(BitConverter.ToSingle(body, 3), "0.00") + " V");
                Add(l, Loc.T("temperatura batteria 1", "battery 1 temperature"), F(BitConverter.ToInt16(body, 19) * 0.1, "0.0") + " °C");     // the second sensor of pack 1 always reads 344.8: left out
                Add(l, Loc.T("tensione batteria 2", "battery 2 voltage"), F(BitConverter.ToSingle(body, 39), "0.00") + " V");
                Add(l, Loc.T("temperature batteria 2", "battery 2 temperatures"), F(BitConverter.ToInt16(body, 55) * 0.1, "0.0") + " / " + F(BitConverter.ToInt16(body, 57) * 0.1, "0.0") + " °C");
                string Out(int o) => body[o] != 0 ? Loc.T("aperto", "deployed") : Loc.T("chiuso", "stowed");
                Add(l, Loc.T("antenna UHF / pannello 1 / pannello 2", "UHF antenna / panel 1 / panel 2"), Out(59) + " / " + Out(60) + " / " + Out(61));
            }
            return l;
        }

        // ---- QUBE ---------------------------------------------------------------------------------------

        private static IReadOnlyList<string> Qube(byte[] f)
        {
            // 14 address + control + PID, then 4 bytes CSP, 10 bytes COMPASS header (api at +8, payload size at +9)
            const int csp = 16, comp = csp + 4, body = comp + 10;
            if (f.Length < body + 53 + 6) return Array.Empty<string>();
            var api = f[comp + 8]; var size = f[comp + 9];
            if (api != 14 || size != 53 || f[body + 4] != 42) return Array.Empty<string>();      // 14 = beacon, header length 42
            var p = body + 11;                                                                       // the telemetry block follows the 11-byte beacon header
            ulong ts = 0; for (var k = 5; k >= 0; k--) ts = (ts << 8) | f[body + 5 + k];
            int S16(int o) => (short)(f[o] | (f[o + 1] << 8));
            uint U32(int o) => f[o] | ((uint)f[o + 1] << 8) | ((uint)f[o + 2] << 16) | ((uint)f[o + 3] << 24);
            var l = new List<string> { "    [QUBE · " + Loc.T("beacon di telemetria", "telemetry beacon") + "]" };
            try { Add(l, Loc.T("data/ora bordo", "on-board time"), DateTimeOffset.FromUnixTimeMilliseconds((long)ts).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC"); } catch { }
            Add(l, Loc.T("periodo beacon", "beacon period"), F(U32(p) / 1000.0) + " s");
            Add(l, "uptime", U32(p + 4) + " s");
            var fl = (f[p + 8] << 8) | f[p + 9];                                                     // 16 flag bits, most significant first
            bool B(int bit) => (fl & (0x8000 >> bit)) != 0;
            string OnOff(bool v) => v ? Loc.T("attivo", "active") : Loc.T("spento", "off");
            Add(l, "AOCS", OnOff(B(3)));
            Add(l, Loc.T("radio 2", "radio 2"), OnOff(B(4)));
            Add(l, Loc.T("percorso di potenza B", "power path B"), OnOff(B(5)));
            Add(l, Loc.T("percorso di potenza A", "power path A"), OnOff(B(6)));
            Add(l, Loc.T("MCU B", "MCU B"), OnOff(B(7)));
            Add(l, Loc.T("pannelli", "panels") + " -X/+X/-Y/+Y/-Z", string.Join(" ", new[] { B(10), B(11), B(12), B(13), B(14) }.Select(x => x ? "1" : "0")));
            Add(l, Loc.T("temperatura percorso A", "power path A temperature"), ((sbyte)f[p + 10]) + " °C");
            Add(l, Loc.T("carica batteria A", "battery A charge"), ((sbyte)f[p + 11]) + " %");
            Add(l, Loc.T("temperatura percorso B", "power path B temperature"), ((sbyte)f[p + 12]) + " °C");
            Add(l, Loc.T("carica batteria B", "battery B charge"), ((sbyte)f[p + 13]) + " %");
            Add(l, Loc.T("tensione A", "voltage A"), F(S16(p + 14) / 1000.0) + " V");
            Add(l, Loc.T("corrente A", "current A"), S16(p + 16) + " mA");
            Add(l, Loc.T("potenza A", "power A"), S16(p + 18) + " mW");
            Add(l, Loc.T("tensione B", "voltage B"), F(S16(p + 20) / 1000.0) + " V");
            Add(l, Loc.T("corrente B", "current B"), S16(p + 22) + " mA");
            Add(l, Loc.T("potenza B", "power B"), S16(p + 24) + " mW");
            Add(l, Loc.T("potenza totale", "total power"), (int)U32(p + 26) + " mW");
            Add(l, Loc.T("temperatura OBC", "OBC temperature"), ((sbyte)f[p + 30]) + " °C");
            Add(l, Loc.T("temperatura pannelli", "panel temperatures") + " +X/-X/+Y/-Y/-Z", string.Join(" / ", new[] { 31, 32, 33, 34, 35 }.Select(o => ((sbyte)f[p + o]).ToString(CultureInfo.InvariantCulture))) + " °C");
            Add(l, Loc.T("frequenza radio", "radio frequency"), F(U32(p + 36) / 1e6) + " MHz");
            Add(l, "SEU ROM / RAM", f[p + 40] + " / " + f[p + 41]);
            return l;
        }

        // ---- CP16 / SAL-E -------------------------------------------------------------------------------

        /// <summary>
        /// CP16 (SAL-E, Cal Poly): AX.25 UI frame, PID 0xCC (IPv4), 29 bytes of IPv4 + UDP header, then a fixed 194-byte big-endian block.
        /// Layout from the satnogs-decoders file cp16.ksy (facts only); checked on 79 real frames from the SatNOGS network: the block is exactly 194 bytes long in all of them,
        /// the beacon counter falls by one and the on-board clock by 8 s from frame to frame (they were listed newest first), the CPU time counters grow, and the
        /// heard-station list holds N6CP, the team's own ground station. The units of the analogue values (temperatures, voltages, currents) are not published:
        /// they are shown as raw counts. The packet counters of the radio are known to be wrongly filled by the satellite and are left out.
        /// </summary>
        private static IReadOnlyList<string> Cp16(byte[] f)
        {
            var at = 14; while (at < f.Length && (f[at - 1] & 1) == 0) at += 7;     // after the address field (repeaters extend it, the last address byte has bit 0 set)
            if (at + 2 > f.Length || f[at + 1] != 0xCC) return Array.Empty<string>();
            const int block = 194; var o = at + 2 + 29;
            if (f.Length < o + block) return Array.Empty<string>();
            var d = f; var b0 = o;
            int U1() => d[o++];
            int S1() => (sbyte)d[o++];
            int U2() { var v = (d[o] << 8) | d[o + 1]; o += 2; return v; }
            long U4() { var v = ((long)d[o] << 24) | ((long)d[o + 1] << 16) | ((long)d[o + 2] << 8) | d[o + 3]; o += 4; return v; }
            string Count(long v) => v.ToString(CultureInfo.InvariantCulture);
            var l = new List<string> { "    [CP16 SAL-E · " + Loc.T("beacon di telemetria (valori grezzi, unità non pubblicate)", "telemetry beacon (raw counts, units not published)") + "]" };
            Add(l, Loc.T("temperature schede (figlia A, payload 3,3 V, amplificatore RF)", "board temperatures (daughter A, payload 3.3 V, RF amplifier)"), U1() + " / " + U1() + " / " + U1());
            var pw = new[] { "Atmel", "bus 3,3 V", "payload 3,3 V", "payload 5 V", Loc.T("amplificatore RF", "RF amplifier") };
            foreach (var n in pw) { var i = U1(); var v = U1(); Add(l, Loc.T("alimentazione ", "power ") + n + " (" + Loc.T("corrente / tensione", "current / voltage") + ")", i + " / " + v); }
            foreach (var side in new[] { "-X", "+X", "-Y", "+Y" })
            {
                var cells = new List<string>(); for (var k = 0; k < 3; k++) { var v = U1(); var i = S1(); cells.Add(v + "/" + i); }
                var t = U1();
                Add(l, Loc.T("pannello ", "panel ") + side + " (" + Loc.T("celle V/I, temperatura", "cells V/I, temperature") + ")", string.Join("  ", cells) + ", " + t + (side == "-Y" ? Loc.T("  (celle 3 non valide, errore del satellite)", "  (cell 3 invalid, a satellite bug)") : ""));
            }
            Add(l, Loc.T("temperatura -Z", "-Z temperature"), Count(U1()));
            var user = U4(); var nice = U4(); var sys = U4(); var idle = U4();
            Add(l, Loc.T("tempo CPU utente / nice / sistema / inattivo", "CPU time user / nice / system / idle"), user + " / " + nice + " / " + sys + " / " + idle);
            var procs = U2(); o += 4;                                                        // running / blocked: values that do not look like counts, not shown
            Add(l, Loc.T("processi", "processes"), Count(procs));
            var memFree = U4(); var memBuf = U4(); var memCached = U4(); var vmTotal = U4(); var vmUsed = U4();
            Add(l, Loc.T("memoria libera / buffer / cache", "memory free / buffers / cache"), memFree + " / " + memBuf + " / " + memCached + " kB");
            Add(l, "vmalloc " + Loc.T("totale / usato", "total / used"), vmTotal + " / " + vmUsed);
            string Space(long raw) => (raw & 0x7FFFFFFF) + ((raw & 0x80000000L) != 0 ? " kB" : " B");
            Add(l, Loc.T("spazio libero dati / scheda SD", "free space data / SD card"), Space(U4()) + " / " + Space(U4()));
            var loBytes = U4(); var loPackets = U2(); var nand = U4();
            Add(l, Loc.T("traffico interno (lo)", "internal traffic (lo)"), loBytes + " B, " + loPackets + " " + Loc.T("pacchetti", "packets"));
            Add(l, Loc.T("cancellazioni NAND", "NAND erasures"), Count(nand));
            Add(l, Loc.T("carico CPU 1 / 5 / 15 min (grezzo)", "CPU load 1 / 5 / 15 min (raw)"), U2() + " / " + U2() + " / " + U2());
            Add(l, Loc.T("contatore beacon", "beacon counter"), Count(U2()));
            var rtc = U4(); var boot = U4();
            try { Add(l, Loc.T("orologio di bordo", "on-board clock"), DateTimeOffset.FromUnixTimeSeconds(rtc).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC" + (rtc < 1_700_000_000 ? Loc.T("  (non sincronizzato)", "  (not synchronised)") : "")); } catch { }
            if (boot != 0) Add(l, "boot", Count(boot));
            Add(l, Loc.T("contatore lunga durata", "long-duration counter"), Count(U2()));
            o += 8;                                                                          // radio packet and byte counters: wrongly filled by the satellite
            var heard = new List<string>();
            for (var k = 0; k < 3; k++)
            {
                var call = new string(Enumerable.Range(0, 6).Select(j => (char)d[o + j]).ToArray()).Trim('\0', ' '); var ssid = d[o + 6]; o += 8; var lastRx = U4();
                if (call.Length > 0) heard.Add(call + (ssid == 0 ? "" : "-" + (ssid >= 0x41 ? ssid - 0x41 : ssid - 0x30)) + " (" + lastRx + ")");
            }
            Add(l, Loc.T("stazioni sentite dal satellite (ultima ricezione)", "stations heard by the satellite (last reception)"), heard.Count == 0 ? "-" : string.Join(", ", heard));
            var carp = new[] { U1(), U1(), U1(), U1() }; var ev = U2(); var latch = U2(); var tin = U1(); var tex = U1();
            Add(l, "CARP 3,3 V / 1,8 V (V, I)", carp[0] + "," + carp[1] + " / " + carp[2] + "," + carp[3]);
            Add(l, Loc.T("CARP eventi / latch-up", "CARP events / latch-ups"), ev + " / " + latch);
            Add(l, Loc.T("PIB temperatura interna / esterna", "PIB temperature inside / outside"), tin + " / " + tex);
            o += 8;                                                                          // OWL block: configuration, last command, RSSI, SNR and four free bytes
            Add(l, "IMU " + Loc.T("accelerazione x y z", "acceleration x y z"), S1() + " " + S1() + " " + S1());
            Add(l, "IMU " + Loc.T("giroscopio x y z", "gyroscope x y z"), S1() + " " + S1() + " " + S1());
            Add(l, "IMU " + Loc.T("magnetometro x y z", "magnetometer x y z"), S1() + " " + S1() + " " + S1());
            Add(l, Loc.T("foto / miniature", "pictures / thumbnails"), U2() + " / " + U1());
            return l;
        }

        // ---- AEPEX --------------------------------------------------------------------------------------

        private sealed record AepexField(string Type, int Offset, double Scale, double Add, string It, string En, string Unit);

        private static AepexField new_(string t, int o, double s, double a, string it, string en, string u) => new(t, o, s, a, it, en, u);

        private static readonly AepexField[] AepexFields = BuildAepex();

        private static AepexField[] BuildAepex() => new[]
        {
            new_("U16", 0, 1.0, 0.0, "comandi ricevuti", "commands received", ""),
            new_("U16", 6, 1.0, 0.0, "comandi eseguiti", "commands accepted", ""),
            new_("U16", 4, 1.0, 0.0, "comandi rifiutati", "commands rejected", ""),
            new_("U16", 2, 1.0, 0.0, "comandi con formato errato", "bad-format commands", ""),
            new_("U32", 16, 1.0, 0.0, "tempo dall'ultimo pacchetto ricevuto", "time since last packet received", "s"),
            new_("U16", 24, 0.07324219, -50.0, "temperatura amplificatore banda S", "S-band amplifier temperature", "°C"),
            new_("U16", 26, 4e-05, 0.0, "corrente amplificatore banda S", "S-band amplifier current", "A"),
            new_("S8", 30, 2.0, 0.0, "temperatura UHF", "UHF temperature", "°C"),
            new_("U16", 90, 0.0088623, 0.0, "tensione bus", "bus voltage", "V"),
            new_("U16", 92, 0.0016113, 0.0, "rail 3,3 V", "3.3 V rail", "V"),
            new_("U16", 94, 0.00080566, 0.0, "rail 2,5 V", "2.5 V rail", "V"),
            new_("U16", 96, 0.00080566, 0.0, "rail 1,8 V", "1.8 V rail", "V"),
            new_("U16", 98, 0.00080566, 0.0, "rail 1,0 V", "1.0 V rail", "V"),
            new_("U16", 110, 0.0096592, 0.0, "pannello solare 1, tensione", "solar array 1 voltage", "V"),
            new_("U16", 112, 0.0020142, 0.0, "pannello solare 1, corrente", "solar array 1 current", "A"),
            new_("U16", 114, 0.0096592, 0.0, "pannello solare 2, tensione", "solar array 2 voltage", "V"),
            new_("U16", 116, 0.0020142, 0.0, "pannello solare 2, corrente", "solar array 2 current", "A"),
            new_("U16", 118, 0.0088623, 0.0, "batteria 1, tensione", "battery 1 voltage", "V"),
            new_("U16", 124, 0.0088623, 0.0, "EPS, tensione bus", "EPS bus voltage", "V"),
            new_("U16", 126, 0.0012207, 0.0, "EPS, corrente bus", "EPS bus current", "A"),
            new_("U16", 128, 0.0088623, 0.0, "XACT (assetto), tensione", "XACT (attitude) voltage", "V"),
            new_("U16", 130, 0.0020142, 0.0, "XACT (assetto), corrente", "XACT (attitude) current", "A"),
            new_("U16", 132, 0.0088623, 0.0, "radio UHF, tensione", "UHF radio voltage", "V"),
            new_("U16", 134, 0.0020142, 0.0, "radio UHF, corrente", "UHF radio current", "A"),
            new_("U16", 136, 0.0088623, 0.0, "banda S, tensione", "S-band voltage", "V"),
            new_("U16", 138, 0.0020142, 0.0, "banda S, corrente", "S-band current", "A"),
            new_("S8", 165, 0.8, 0.0, "temperatura rivelatore ADCS", "ADCS detector temperature", "°C"),
            new_("S16", 166, 0.005, 0.0, "temperatura motore ruota 1", "wheel 1 motor temperature", "°C"),
            new_("S16", 168, 0.005, 0.0, "temperatura motore ruota 2", "wheel 2 motor temperature", "°C"),
            new_("S16", 170, 0.005, 0.0, "temperatura motore ruota 3", "wheel 3 motor temperature", "°C"),
            new_("S16", 176, 0.0001, 0.0, "vettore sole X", "sun vector X", ""),
            new_("S16", 178, 0.0001, 0.0, "vettore sole Y", "sun vector Y", ""),
            new_("S16", 180, 0.0001, 0.0, "vettore sole Z", "sun vector Z", ""),
            new_("S16", 182, 0.4, 0.0, "velocità ruota 1", "wheel 1 speed", "rpm"),
            new_("S16", 184, 0.4, 0.0, "velocità ruota 2", "wheel 2 speed", "rpm"),
            new_("S16", 186, 0.4, 0.0, "velocità ruota 3", "wheel 3 speed", "rpm"),
            new_("S32", 188, 5e-09, 0.0, "velocità angolare X", "body rate X", "rad/s"),
            new_("S32", 192, 5e-09, 0.0, "velocità angolare Y", "body rate Y", "rad/s"),
            new_("S32", 196, 5e-09, 0.0, "velocità angolare Z", "body rate Z", "rad/s"),
            new_("S32", 200, 5e-10, 0.0, "quaternione q1", "quaternion q1", ""),
            new_("S32", 204, 5e-10, 0.0, "quaternione q2", "quaternion q2", ""),
            new_("S32", 208, 5e-10, 0.0, "quaternione q3", "quaternion q3", ""),
            new_("S32", 212, 5e-10, 0.0, "quaternione q4", "quaternion q4", ""),
            new_("U32", 216, 1.0, 0.0, "tempo dall'avvio della missione", "mission elapsed time", "s"),
        };

        private static IReadOnlyList<string> Aepex(byte[] f)
        {
            // 14 address + control + PID, 6 bytes CCSDS primary header, 6 bytes secondary (time), then 232 bytes of status
            const int pri = 16, sec = pri + 6, d = sec + 6;
            if (f.Length < d + 232) return Array.Empty<string>();
            var apid = ((f[pri] & 3) << 8) | f[pri + 1];
            if (apid != 1) return Array.Empty<string>();                                             // only APID 1, the software status packet
            bool Bit(int absBit) => (f[d + absBit / 8] & (0x80 >> (absBit % 8))) != 0;
            string OnOff(bool v) => v ? Loc.T("acceso", "on") : Loc.T("spento", "off");
            string Arm(bool v) => v ? Loc.T("armato", "armed") : "off";

            var l = new List<string> { "    [AEPEX · " + Loc.T("stato del software di bordo", "flight software status") + "]" };
            var secs = ((uint)f[sec] << 24) | ((uint)f[sec + 1] << 16) | ((uint)f[sec + 2] << 8) | f[sec + 3];
            Add(l, Loc.T("tempo di bordo (secondi)", "on-board time (seconds)"), secs.ToString(CultureInfo.InvariantCulture));
            var m = f[d + 22];
            Add(l, Loc.T("modo di sistema", "system mode"), m == 0 ? "PHOENIX" : m == 1 ? "SAFE" : m == 2 ? "NOMINAL" : m.ToString(CultureInfo.InvariantCulture));
            Add(l, "ADCS / UHF / " + Loc.T("banda S", "S-band"), OnOff(Bit(127)) + " / " + OnOff(Bit(126)) + " / " + OnOff(Bit(125)));
            Add(l, Loc.T("strumenti 1-4", "instruments 1-4"), OnOff(Bit(124)) + " " + OnOff(Bit(123)) + " " + OnOff(Bit(122)) + " " + OnOff(Bit(121)));
            Add(l, Loc.T("armo comandi UHF / sequenze / debug", "command arm UHF / sequences / debug"), Arm(Bit(117)) + " / " + Arm(Bit(118)) + " / " + Arm(Bit(119)));
            Add(l, Loc.T("batteria 0", "battery 0"), Bit(167) ? Loc.T("viva", "alive") : Loc.T("morta", "dead"));
            foreach (var x in AepexFields)
            {
                long raw;
                switch (x.Type)
                {
                    case "U8": raw = f[d + x.Offset]; break;
                    case "S8": raw = (sbyte)f[d + x.Offset]; break;
                    case "U16": raw = (f[d + x.Offset] << 8) | f[d + x.Offset + 1]; break;
                    case "S16": raw = (short)((f[d + x.Offset] << 8) | f[d + x.Offset + 1]); break;
                    case "U32": raw = ((long)f[d + x.Offset] << 24) | ((long)f[d + x.Offset + 1] << 16) | ((long)f[d + x.Offset + 2] << 8) | f[d + x.Offset + 3]; break;
                    default: raw = (int)(((uint)f[d + x.Offset] << 24) | ((uint)f[d + x.Offset + 1] << 16) | ((uint)f[d + x.Offset + 2] << 8) | f[d + x.Offset + 3]); break;
                }
                Add(l, Loc.T(x.It, x.En), F(raw * x.Scale + x.Add, x.Scale < 0.001 ? "0.#####" : "0.###") + (x.Unit.Length > 0 ? " " + x.Unit : ""));
            }
            // the CDH / EPS temperature conversions published for this satellite give about -200 °C on the real frames, so only the raw count is shown
            Add(l, Loc.T("temperatura CDH / EPS (conteggi grezzi)", "CDH / EPS temperature (raw counts)"), ((f[d + 106] << 8) | f[d + 107]) + " / " + ((f[d + 120] << 8) | f[d + 121]));
            return l;
        }
    }
}
