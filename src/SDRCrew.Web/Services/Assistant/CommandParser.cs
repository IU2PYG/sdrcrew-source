using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using SDRCrew.Web.Models;

namespace SDRCrew.Web.Services.Assistant
{
    public enum CommandKind { None, Tune, Start, Stop, Identify, Help, Watch, Unwatch }

    /// <summary>What a typed sentence asks the SDR tab to do. <see cref="Note"/> says what was understood (or why not), in the user's language.</summary>
    public sealed record VoiceCommand(CommandKind Kind, long FrequencyHz, DemodMode? Mode, string Note);

    /// <summary>
    /// The command box of the SDR tab: «ascolta 118.1», «sintonizza 145.500 fm», «tune 7.074 usb», «cerca segnali sui 2 metri», «avvia», «ferma», «identifica».
    /// Plain rules in Italian and English: no model and no network, so what it does is always the same and always visible.
    /// </summary>
    public static class CommandParser
    {
        private static readonly (string[] Words, double Mhz, DemodMode Mode, string It, string En)[] Bands =
        {
            (new[] { "160 metri", "160m", "160 m", "160 meters", "160 metres" }, 1.85, DemodMode.Lsb, "160 metri", "160 m"),
            (new[] { "80 metri", "80m", "80 m", "80 meters", "80 metres" }, 3.65, DemodMode.Lsb, "80 metri", "80 m"),
            (new[] { "40 metri", "40m", "40 m", "40 meters", "40 metres" }, 7.10, DemodMode.Lsb, "40 metri", "40 m"),
            (new[] { "30 metri", "30m", "30 m", "30 meters", "30 metres" }, 10.12, DemodMode.Cw, "30 metri", "30 m"),
            (new[] { "20 metri", "20m", "20 m", "20 meters", "20 metres" }, 14.20, DemodMode.Usb, "20 metri", "20 m"),
            (new[] { "17 metri", "17m", "17 m", "17 meters", "17 metres" }, 18.12, DemodMode.Usb, "17 metri", "17 m"),
            (new[] { "15 metri", "15m", "15 m", "15 meters", "15 metres" }, 21.20, DemodMode.Usb, "15 metri", "15 m"),
            (new[] { "10 metri", "10m", "10 m", "10 meters", "10 metres" }, 28.40, DemodMode.Usb, "10 metri", "10 m"),
            (new[] { "6 metri", "6m", "6 m", "6 meters", "6 metres" }, 50.20, DemodMode.Usb, "6 metri", "6 m"),
            (new[] { "2 metri", "2m", "2 m", "2 meters", "2 metres", "2 meter" }, 145.00, DemodMode.Nfm, "2 metri", "2 m"),
            (new[] { "70 cm", "70cm", "70 centimetri", "70 centimeters" }, 433.50, DemodMode.Nfm, "70 cm", "70 cm"),
            (new[] { "banda aerea", "aeronautica", "airband", "air band", "aviation" }, 125.00, DemodMode.Am, "banda aeronautica", "airband"),
            (new[] { "marina", "marittima", "marine", "vhf marine" }, 156.80, DemodMode.Nfm, "VHF marina", "marine VHF"),
            (new[] { "banda cittadina", "citizen band" }, 27.185, DemodMode.Nfm, "banda cittadina", "CB"),
            (new[] { "fm broadcast", "radio fm", "banda fm" }, 100.00, DemodMode.Wfm, "radio FM", "FM radio"),
        };

        private static readonly Regex Number = new(@"(?<![\w.])(\d{1,4}(?:[.,]\d{1,6})?)\s*(ghz|gigahertz|mhz|m[ée]gahertz|megahertz|khz|kilohertz|hz|hertz|m[ée]ga|mega|k)?(?![\w])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static VoiceCommand Parse(string text)
        {
            var t = PortugueseNormalize(SpanishNormalize(GermanNormalize(FrenchNormalize((text ?? "").Trim().ToLowerInvariant()))));
            if (t.Length == 0) return new(CommandKind.None, 0, null, "");
            if (Regex.IsMatch(t, @"^(aiuto|help|\?|comandi|commands|aide|commandes|hilfe|befehle|ayuda|comandos|ajuda)$")) return new(CommandKind.Help, 0, null,
                Loc.T("Esempi: «ascolta 118.1 am», «sintonizza 145.500 fm», «tune 7.074 usb», «cerca segnali sui 2 metri», «avvia», «ferma», «identifica».",
                      "Examples: \"tune 118.1 am\", \"listen 145.500 fm\", \"tune 7.074 usb\", \"search the 2 meter band\", \"start\", \"stop\", \"identify\"."));
            if (Regex.IsMatch(t, @"\b(identifica|identify|identifie|identifier|identifiziere|identifizieren|erkenne|bestimme|identificar|identifique|reconoce|reconhece|reconhecer)\b")) return new(CommandKind.Identify, 0, null, Loc.T("Misuro il segnale e lo cerco nell'archivio.", "Measuring the signal and looking it up in the database."));

            // alerts: «avvisami se parla qualcuno», «notify me when there is a signal»
            if (Regex.IsMatch(t, @"\b(non avvisarmi|smetti di avvisare|stop alert|don't notify|do not notify|annulla l'avviso|ne m'avertis pas|arr[êe]te d'avertir|annule l'alerte|benachrichtige mich nicht|keine benachrichtigung|keine warnung mehr|warnung aus|no me avises|no me notifiques|deja de avisar|cancela el aviso|quita la alerta|n[ãa]o me avise|n[ãa]o me notifique|pare de avisar|cancele o aviso)\b")) return new(CommandKind.Unwatch, 0, null, Loc.T("Avviso spento.", "Alert off."));
            if (Regex.IsMatch(t, @"\b(avvisami|avvertimi|notificami|fammi sapere|alert me|notify me|let me know|avertis-moi|pr[ée]viens-moi|alerte-moi|notifie-moi|fais-moi savoir|benachrichtige mich|benachrichtigen sie mich|sag mir bescheid|sagen sie mir bescheid|gib mir bescheid|warne mich|alarmiere mich|av[ií]same|notif[ií]came|al[ée]rtame|hazme saber|h[áa]zmelo saber|avise-me|me avise|notifique-me|me notifique|alerte-me|me alerte|me informe|me avisa)\b"))
            {
                var m0 = Number.Match(t);
                return new(CommandKind.Watch, m0.Success ? ParseHz(m0) : 0, null,
                    Loc.T("Ti avviso con una notifica quando lo squelch si apre su questa frequenza (imposta lo squelch sopra zero, altrimenti scatta di continuo).", "I will send a notification when the squelch opens on this frequency (set the squelch above zero, otherwise it triggers all the time)."));
            }

            // an explicit mode word
            DemodMode? mode = null;
            if (Regex.IsMatch(t, @"\b(wfm|fm largo|wide fm|broadcast|breites fm|breitband fm|fm ancha|fm larga)\b")) mode = DemodMode.Wfm;
            else if (Regex.IsMatch(t, @"\b(nfm|fm stretta|narrow fm|schmales fm|schmalband fm|fm estrecha|fm estreita)\b")) mode = DemodMode.Nfm;
            else if (Regex.IsMatch(t, @"\busb\b")) mode = DemodMode.Usb;
            else if (Regex.IsMatch(t, @"\blsb\b")) mode = DemodMode.Lsb;
            else if (Regex.IsMatch(t, @"\b(cw|morse)\b")) mode = DemodMode.Cw;
            else if (Regex.IsMatch(t, @"\bam\b")) mode = DemodMode.Am;
            else if (Regex.IsMatch(t, @"\bfm\b")) mode = DemodMode.Nfm;

            // a named band
            foreach (var b in Bands)
                if (b.Words.Any(w => Regex.IsMatch(t, @"(?<![\w])" + Regex.Escape(w) + @"(?![\w])")))
                    return new(CommandKind.Tune, (long)Math.Round(b.Mhz * 1e6), mode == DemodMode.Nfm && b.Mode == DemodMode.Wfm && !Regex.IsMatch(t, @"\b(nfm|fm stretta|narrow fm|schmales fm|schmalband fm|fm estrecha|fm estreita)\b") ? b.Mode : mode ?? b.Mode,
                        Loc.T($"Sintonizzo il centro della banda {b.It} ({b.Mhz:0.###} MHz): da qui puoi cercare i segnali con lo spettro.", $"Tuning the middle of the {b.En} band ({b.Mhz:0.###} MHz): look for signals on the spectrum from here."));

            // a frequency
            foreach (Match m in Number.Matches(t))
            {
                if (!double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) continue;
                var unit = NormUnit(m.Groups[2].Value);
                double hz;
                if (unit == "ghz") hz = v * 1e9;
                else if (unit == "mhz") hz = v * 1e6;
                else if (unit == "khz") hz = v * 1e3;
                else if (unit == "hz") hz = v;
                else if (v >= 1_000_000) hz = v;              // already in Hz
                else if (v >= 1000) hz = v * 1e3;             // 7074 -> kHz
                else hz = v * 1e6;                            // 118.1 -> MHz
                if (hz < 10_000 || hz > 2_000_000_000) continue;
                var f = (long)Math.Round(hz);
                var md = mode ?? DefaultMode(f);
                return new(CommandKind.Tune, f, md, Loc.T($"Sintonizzo {f / 1e6:0.######} MHz in {md.ToString().ToUpperInvariant()}.", $"Tuning {f / 1e6:0.######} MHz in {md.ToString().ToUpperInvariant()}."));
            }

            if (Regex.IsMatch(t, @"\b(avvia|start|accendi|parti|play|d[ée]marre|d[ée]marrer|lance|allume|commence|starte|starten|beginne|einschalten|schalte ein|los|inicia|iniciar|enciende|empieza|comienza|arranca|reproduce|comece|come[çc]ar|ligue|liga|toque)\b")) return new(CommandKind.Start, 0, null, Loc.T("Avvio la ricezione.", "Starting reception."));
            if (Regex.IsMatch(t, @"\b(ferma|stop|spegni|basta|pause|arr[êe]te|arr[êe]ter|stoppe|[ée]teins|termine|stopp|stoppe|anhalten|beende|ausschalten|schalte aus|mach aus|para|parar|det[ée]n|detener|apaga|termina|pausa|pare|desligue|desliga|termine)\b")) return new(CommandKind.Stop, 0, null, Loc.T("Fermo la ricezione.", "Stopping reception."));
            return new(CommandKind.None, 0, null, Loc.T("Non ho capito. Scrivi «aiuto» per gli esempi.", "I did not understand. Type \"help\" for examples."));
        }

        /// <summary>The unit word as one of ghz / mhz / khz / hz (or "" when there is none).</summary>
        private static string NormUnit(string u) => u.ToLowerInvariant() switch
        {
            "ghz" or "gigahertz" => "ghz",
            "mhz" or "mégahertz" or "megahertz" or "méga" or "mega" => "mhz",
            "khz" or "kilohertz" or "k" => "khz",
            "hz" or "hertz" => "hz",
            _ => "",
        };

        /// <summary>French words rewritten into the forms the rules above already know ("40 mètres" -> "40 meters", "bande aviation" -> "airband"...).</summary>
        private static string FrenchNormalize(string t)
        {
            t = Regex.Replace(t, @"(\d)\s*centim[eè]tres?\b", "$1 centimeters");
            t = Regex.Replace(t, @"(\d)\s*m[eè]tres?\b", "$1 meters");
            t = Regex.Replace(t, @"\b(bande\s+)?(a[eé]ronautique|a[eé]ro|aviation)\b", "airband");
            t = Regex.Replace(t, @"\bbande\s+(cb|citoyenne|civile)\b", "citizen band");
            t = Regex.Replace(t, @"\bfm\s+large\b", "wide fm");
            t = Regex.Replace(t, @"\b(fm\s+[ée]troite?|bande\s+[ée]troite)\b", "narrow fm");
            return t;
        }

        /// <summary>German words rewritten into the forms the rules above already know ("40 Meter" -> "40 meters", "Flugfunk" -> "airband"...).</summary>
        private static string GermanNormalize(string t)
        {
            t = Regex.Replace(t, @"(\d)\s*(zentimeter|centimeter)\b", "$1 centimeters");
            t = Regex.Replace(t, @"(\d)\s*(meter|metern)\s*-?\s*band\b", "$1 meters");
            t = Regex.Replace(t, @"(\d)\s*(meter|metern)\b", "$1 meters");
            t = Regex.Replace(t, @"\b(flugfunk|flugband|luftfahrt|luftfahrtband|flugbereich)\b", "airband");
            t = Regex.Replace(t, @"\b(seefunk|marinefunk|marineband|vhf seefunk)\b", "marine");
            t = Regex.Replace(t, @"\b(cb-funk|cb funk|jedermannfunk|jedermann funk|cb-band)\b", "citizen band");
            t = Regex.Replace(t, @"\b(ukw-radio|ukw radio|ukw-band|ukw band|rundfunk)\b", "radio fm");
            return t;
        }


        /// <summary>Spanish words rewritten into the forms the rules above already know ("40 metros" -> "40 meters", "banda aérea" -> "airband"...).</summary>
        private static string SpanishNormalize(string t)
        {
            t = Regex.Replace(t, @"(\d)\s*cent[ií]metros?\b", "$1 centimeters");
            t = Regex.Replace(t, @"(\d)\s*metros?\b", "$1 meters");
            t = Regex.Replace(t, @"\b(banda\s+)?(a[eé]rea|aeron[aá]utica|aeron[aá]utico|aviaci[oó]n)\b", "airband");
            t = Regex.Replace(t, @"\b(banda\s+marina|vhf\s+marino|banda\s+mar[ií]tima|marina)\b", "marine");
            t = Regex.Replace(t, @"\b(banda\s+ciudadana|banda\s+civil)\b", "citizen band");
            t = Regex.Replace(t, @"\b(radio\s+fm|banda\s+fm|radiodifusi[oó]n|fm\s+comercial)\b", "radio fm");
            return t;
        }

        /// <summary>Portuguese words rewritten into the forms the rules above already know ("40 metros" -> "40 meters", "faixa do cidadão" -> "citizen band"...).</summary>
        private static string PortugueseNormalize(string t)
        {
            t = Regex.Replace(t, @"(\d)\s*cent[ií]metros?\b", "$1 centimeters");
            t = Regex.Replace(t, @"(\d)\s*metros?\b", "$1 meters");
            t = Regex.Replace(t, @"\b(banda\s+|faixa\s+)?(a[eé]rea|aeron[aá]utica|aeron[aá]utico|avia[cç][aã]o)\b", "airband");
            t = Regex.Replace(t, @"\b((banda|faixa)\s+mar[ií]tima|vhf\s+mar[ií]timo|mar[ií]timo|marinha)\b", "marine");
            t = Regex.Replace(t, @"\b((faixa|banda)\s+(do\s+)?cidad[aã]o|faixa\s+cidad[aã]|r[aá]dio\s+px|px)\b", "citizen band");
            t = Regex.Replace(t, @"\b(r[aá]dio\s+fm|faixa\s+fm|radiodifus[aã]o|fm\s+comercial)\b", "radio fm");
            return t;
        }

        private static long ParseHz(Match m)
        {
            if (!double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return 0;
            var unit = NormUnit(m.Groups[2].Value);
            var hz = unit == "ghz" ? v * 1e9 : unit == "mhz" ? v * 1e6 : unit == "khz" ? v * 1e3 : unit == "hz" ? v : v >= 1_000_000 ? v : v >= 1000 ? v * 1e3 : v * 1e6;
            return hz < 10_000 || hz > 2_000_000_000 ? 0 : (long)Math.Round(hz);
        }

        /// <summary>The usual mode for a frequency when none is named: broadcast FM, airband AM, HF upper/lower sideband by the 10 MHz rule, VHF/UHF narrow FM.</summary>
        public static DemodMode DefaultMode(long hz) =>
            hz >= 87_500_000 && hz <= 108_000_000 ? DemodMode.Wfm
            : hz >= 118_000_000 && hz <= 137_000_000 ? DemodMode.Am
            : hz < 1_800_000 ? DemodMode.Am
            : hz < 10_000_000 ? DemodMode.Lsb
            : hz < 30_000_000 ? DemodMode.Usb
            : DemodMode.Nfm;
    }
}
