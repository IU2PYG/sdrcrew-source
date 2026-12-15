using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Desktop.Controls;
using SDRCrew.Web;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Desktop.Infrastructure
{
    // Anonymous usage count, strictly opt-in. The first time the app opens it asks once ("Aiutaci a crescere"), listing every
    // value that would be sent; the answer lives in %AppData%\SDRCrew\usage-stats.json and can be changed any time in Impostazioni.
    // With consent, at most one small POST a day goes to the project's counter (see tools/stats-worker). Nothing else is sent: no
    // callsign, no location, no audio, no IP address stored (the country is read by the counter from the connection and only the
    // two letters are kept). Dev builds (not installed by Velopack) never send, so the author's own runs do not inflate the count.
    public static class UsageStats
    {
        private const string Endpoint = "https://sdrcrew-stats.juri-botta.workers.dev/ping";
        private static readonly string FilePath = Path.Combine(Rtl433SettingsStore.AppDataDir, "usage-stats.json");
        private static readonly object Lock = new();
        private static Data? _data;

        private sealed class Data
        {
            public bool? Consent { get; set; }          // null = not asked yet
            public string Id { get; set; } = "";        // random, made on this PC, tied to nothing else
            public string LastSent { get; set; } = "";  // yyyy-MM-dd (UTC) of the last successful ping
        }

        private static Data Get()
        {
            lock (Lock)
            {
                if (_data != null) return _data;
                try { if (File.Exists(FilePath)) _data = JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath)); }
                catch { /* corrupt file: ask again */ }
                return _data ??= new Data();
            }
        }

        private static void Save()
        {
            lock (Lock)
            {
                try
                {
                    Directory.CreateDirectory(Rtl433SettingsStore.AppDataDir);
                    File.WriteAllText(FilePath, JsonSerializer.Serialize(_data ?? new Data()));
                }
                catch { /* best effort */ }
            }
        }

        public static bool HasAnswered => Get().Consent != null;

        public static bool Enabled
        {
            get => Get().Consent == true;
            set
            {
                lock (Lock)
                {
                    var d = Get();
                    d.Consent = value;
                    if (value && d.Id.Length == 0) d.Id = Guid.NewGuid().ToString("N");
                    if (!value) d.Id = "";   // opting out forgets the identifier too
                }
                Save();
            }
        }

        /// <summary>The list of what is sent, shown in the question and next to the switch in Impostazioni.</summary>
        public static string Description => Loc.T(
            "Se accetti, una volta al giorno SDRCrew invia un messaggio anonimo con:\n" +
            "  • un codice casuale generato su questo PC (non contiene nome, nominativo o dati del computer)\n" +
            "  • la versione di SDRCrew\n" +
            "  • la lingua scelta (es. italiano, inglese, francese)\n" +
            "  • il paese delle impostazioni di Windows (due lettere, es. IT)\n" +
            "  • il modello degli SDR collegati (es. RTL-SDR, Airspy), senza numero di serie\n" +
            "Il paese di connessione è letto dal contatore e non viene salvato l'indirizzo IP. " +
            "Non viene inviato nient'altro: niente nominativo, posizione, audio o file.",
            "If you agree, once a day SDRCrew sends an anonymous message with:\n" +
            "  • a random code generated on this PC (it holds no name, callsign or computer data)\n" +
            "  • the SDRCrew version\n" +
            "  • the chosen language (e.g. Italian, English, French)\n" +
            "  • the country from the Windows settings (two letters, e.g. IT)\n" +
            "  • the model of the connected SDRs (e.g. RTL-SDR, Airspy), without serial number\n" +
            "The connection country is read by the counter and the IP address is not stored. " +
            "Nothing else is sent: no callsign, location, audio or files.");

        /// <summary>Asks once, on the first launch after this feature exists. Call on the UI thread with the main window up.</summary>
        public static void AskIfNeeded(Window? owner)
        {
            if (HasAnswered) return;
            var text = Loc.T(
                "SDRCrew è gratuito e lo sviluppo è di una sola persona. Per dimostrare ai produttori di hardware che il " +
                "programma si sta diffondendo, e ottenere sconti e collaborazioni per supportare i loro apparecchi, ci serve sapere " +
                "quante persone lo usano.\n\n",
                "SDRCrew is free and built by a single person. To show hardware makers that the program is spreading, and to get " +
                "discounts and collaborations for supporting their devices, we need to know how many people use it.\n\n")
                + Description + "\n\n"
                + Loc.T("Puoi cambiare idea in qualsiasi momento in Impostazioni.\n\nVuoi aiutarci a crescere inviando questi dati anonimi?",
                        "You can change your mind at any time in Settings.\n\nWould you like to help us grow by sending this anonymous data?");
            var r = AppMessageBox.Show(owner, text, Loc.T("Aiutaci a crescere", "Help us grow"), MessageBoxButton.YesNo, MessageBoxImage.Question);
            Enabled = r == MessageBoxResult.Yes;
        }

        /// <summary>Device names can carry the unit's serial number ("RTL-SDR, SN: 00000001", "SDRplay RSP1A 2205012345"): it is
        /// removed before sending, only the model goes out.</summary>
        public static string StripSerial(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            var t = System.Text.RegularExpressions.Regex.Replace(name, @"[,;·(]*\s*(SN|S/N|serial)\s*[:=#]?\s*[0-9A-Za-z\-]+\)?", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            t = System.Text.RegularExpressions.Regex.Replace(t, @"(?<![A-Za-z0-9])(?=[0-9A-Fa-f]*[0-9])[0-9A-Fa-f]{6,}(?![A-Za-z0-9])", "");
            t = System.Text.RegularExpressions.Regex.Replace(t, @"[\s·,;:]+(?=\)|$)|\(\s*\)", "");
            return System.Text.RegularExpressions.Regex.Replace(t, @"\s{2,}", " ").Trim(' ', '·', ',', ';', '-');
        }

        /// <summary>Sends today's ping when allowed and due. Never throws, never blocks the UI.</summary>
        public static async Task SendIfDueAsync()
        {
            try
            {
                var d = Get();
                if (d.Consent != true || d.Id.Length == 0) return;
                if (UpdateService.CurrentVersion == null) return;   // dev build
                var today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (d.LastSent == today) return;

                var devices = new List<string>();
                try
                {
                    var enumerator = App.Services.GetRequiredService<DeviceEnumerator>();
                    var task = enumerator.EnumerateAsync(RtlTcpHub.Instance.HeldDevices.ToHashSet());
                    if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10))) == task)
                        devices = (await task).Select(x => StripSerial(x.Name)).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().Take(8).ToList();
                }
                catch { /* no list: send without */ }

                string region;
                try { region = RegionInfo.CurrentRegion.TwoLetterISORegionName; } catch { region = ""; }
                var json = JsonSerializer.Serialize(new
                {
                    id = d.Id,
                    version = UpdateService.CurrentVersion.ToString(),
                    lang = LanguageSettings.Load(),
                    region,
                    devices,
                });
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                using var resp = await http.PostAsync(Endpoint, new StringContent(json, Encoding.UTF8, "application/json"));
                if (!resp.IsSuccessStatusCode) return;
                lock (Lock) Get().LastSent = today;
                Save();
            }
            catch { /* offline or counter down: try again at next launch */ }
        }
    }
}
