using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Desktop.Infrastructure
{
    // Technical logs for every kind of receiver (RTL-SDR, SDRplay, Airspy, HackRF, Perseus), in EVERY build. Announced once, together
    // with "Aiutaci a crescere" (see HelpUsDialog), with the box ticked by default (the user can untick it); the answer lives in
    // %AppData%\SDRCrew\telemetry.json and can be changed in Impostazioni. Normal releases send only the text log (receiver models, settings,
    // errors); the I/Q snippets go out from test (alpha) builds only. While a receiver is streaming the app uploads (to the project's own Cloudflare counter, tools/stats-worker) the technical log of the session and a short
    // I/Q snippet of what the modules receive (SDRplay: also one straight from the hardware), so the author can see how each receiver and
    // each decoder behaves. The log lists tuned frequencies, levels and module messages (how many sensors were heard, ...); the I/Q is a
    // fraction of a second. Windows user name, PC name and receiver serial numbers are taken out first (LogRedactor). No audio, no callsign.
    public static class HardwareTelemetry
    {
        private const int CurrentScope = 2;   // 1 = SDRplay only (the first question), 2 = every receiver
        private const string Endpoint = "https://sdrcrew-stats.juri-botta.workers.dev/diag";
        private static readonly string FilePath = Path.Combine(Rtl433SettingsStore.AppDataDir, "telemetry.json");
        private static readonly string OldFilePath = Path.Combine(Rtl433SettingsStore.AppDataDir, "sdrplay-telemetry.json");
        private static readonly object Lock = new();
        private static Data? _data;
        private static readonly string Session = Guid.NewGuid().ToString("N");
        private static int _uploadsScheduled;
        private static bool _armed;

        private sealed class Data
        {
            public bool? Consent { get; set; }
            public string Id { get; set; } = "";
            public int Scope { get; set; }
            /// <summary>Answer given to the old SDRplay-only question: only used to pre-tick the box when the wider question is asked.</summary>
            public bool? PreviousConsent { get; set; }
        }

        private static Data Get()
        {
            lock (Lock)
            {
                if (_data != null) return _data;
                try { if (File.Exists(FilePath)) _data = JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath)); } catch { }
                if (_data == null)
                {
                    _data = new Data();
                    // the first version only covered SDRplay: keep its anonymous id, but ask again, since the scope is wider now
                    try
                    {
                        if (File.Exists(OldFilePath) && JsonSerializer.Deserialize<Data>(File.ReadAllText(OldFilePath)) is { } old)
                        { _data.Id = old.Id ?? ""; _data.PreviousConsent = old.Consent; }
                    }
                    catch { }
                }
                return _data;
            }
        }

        private static void Save()
        {
            lock (Lock)
            {
                try { Directory.CreateDirectory(Rtl433SettingsStore.AppDataDir); File.WriteAllText(FilePath, JsonSerializer.Serialize(_data ?? new Data())); } catch { }
            }
        }

        /// <summary>True for the test builds (3.4.0-alpha.N): the only ones that ask and send.</summary>
        public static bool IsAlphaBuild
        {
            get
            {
                if (UpdateService.AlphaChannel) return true;
                var v = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
                return v.Contains("-alpha", StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>The question has not been answered for the current scope (never asked, or only the old SDRplay-only one).</summary>
        public static bool NeedsAnswer => (Get().Consent == null || Get().Scope < CurrentScope);

        /// <summary>What to pre-tick in the question: the previous answer, if there was one.</summary>
        public static bool PrefillYes => Get().Consent ?? Get().PreviousConsent ?? true;   // on by default: the dialog says so and the box can be unticked

        public static bool Enabled
        {
            get => Get().Consent == true && Get().Scope >= CurrentScope;
            set
            {
                lock (Lock)
                {
                    var d = Get(); d.Consent = value; d.Scope = CurrentScope;
                    if (value && d.Id.Length == 0) d.Id = Guid.NewGuid().ToString("N");
                }
                Save();
                HubDiag.Collect = value;
                if (value) Arm();
            }
        }

        public static string Description => Loc.T(
            "Per trovare e correggere gli errori con i vari ricevitori, mentre usi SDRCrew l'app invia al creatore, tramite il suo server e non a terzi, il registro tecnico della sessione:\n" +
            "  • versione del programma e di Windows, modelli dei ricevitori collegati e le loro impostazioni (frequenza, guadagni, frequenza di campionamento)\n" +
            "  • livelli del segnale, sovraccarichi, messaggi di errore dei moduli e quanti messaggi o sensori ricevono\n" +
            (IsAlphaBuild ? "  • un breve frammento di segnale radio (frazioni di secondo) per ricevitore (solo versioni di prova)\n" : "") +
            "Non vengono raccolti dati personali: prima dell'invio si tolgono il nome utente di Windows, il nome del PC e i numeri di serie. Non vengono inviati audio, nominativo, posizione o file. I dati sono cancellati dopo 30 giorni. L'invio è attivo di serie: puoi disattivarlo qui o in Impostazioni in qualsiasi momento.",
            "To find and fix errors with the various receivers, while you use SDRCrew the app sends the author, through his own server and not to third parties, the technical log of the session:\n" +
            "  • program and Windows version, models of the connected receivers and their settings (frequency, gains, sample rate)\n" +
            "  • signal levels, overloads, module error messages and how many messages or sensors they receive\n" +
            (IsAlphaBuild ? "  • a short snippet of radio signal (fractions of a second) per receiver (test versions only)\n" : "") +
            "No personal data is collected: before sending, the Windows user name, the PC name and the serial numbers are removed. No audio, callsign, location or files are sent. The data is deleted after 30 days. Sending is on by default: you can turn it off here or in Settings at any time.");

        /// <summary>Starts collecting and uploading if the user already agreed (the question itself is HelpUsDialog's job).</summary>
        public static void StartIfAgreed()
        {
            try { if (Enabled) { HubDiag.Collect = true; Arm(); } } catch { }
        }

        private static void Arm()
        {
            if (_armed) return;
            _armed = true;
            HubDiag.StreamStarted += label =>
            {
                if (!Enabled || Interlocked.Increment(ref _uploadsScheduled) > 1) return;   // one series of uploads per app run
                AppLog.Write("Telemetria", $"primo flusso della sessione: {label}");
                _ = Task.Run(async () =>
                {
                    foreach (var wait in IsAlphaBuild ? new[] { 100, 400, 900 } : new[] { 100, 800 })   // seconds after the start (test builds: three uploads, normal ones two)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(wait));
                        if (!Enabled) return;
                        await UploadLogAsync();
                    }
                });
            };
            HubDiag.SnippetReady += (kind, header, data) =>
            {
                if (!Enabled || !IsAlphaBuild) return;   // I/Q snippets: test builds only
                AppLog.Write("Telemetria", $"frammento {kind}: {data.Length} byte, {header}");
                _ = Task.Run(() => Post(kind, data, "application/octet-stream"));
            };
        }

        private static async Task UploadLogAsync()
        {
            try
            {
                var text = await ProblemReport.BuildTextAsync("Log tecnico (invio automatico)");
                if (text.Length > 1_500_000) text = text[..300_000] + "\n[... parte centrale omessa ...]\n" + text[^1_000_000..];
                await Post("log", Encoding.UTF8.GetBytes(LogRedactor.Redact(text)), "text/plain; charset=utf-8");
            }
            catch { }
        }

        private static async Task Post(string kind, byte[] body, string contentType)
        {
            try
            {
                var id = Get().Id;
                if (id.Length == 0) return;
                if (UpdateService.CurrentVersion == null) { AppLog.Write("Telemetria", $"invio {kind} saltato: build di sviluppo"); return; }
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
                using var content = new ByteArrayContent(body);
                content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
                using var resp = await http.PostAsync($"{Endpoint}?id={id}&session={Session}&kind={kind}", content);
                AppLog.Write("Telemetria", $"invio {kind}: HTTP {(int)resp.StatusCode}");
            }
            catch (Exception ex) { AppLog.Write("Telemetria", $"invio {kind} non riuscito: {ex.Message}"); }
        }
    }
}
