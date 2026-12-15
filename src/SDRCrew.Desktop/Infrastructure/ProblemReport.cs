using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Web;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Dab;
using Res = SDRCrew.Desktop.Resources;
using SDRCrew.Desktop.Controls;

namespace SDRCrew.Desktop.Infrastructure
{
    // "Segnala un problema": one click sends the author a technical report - app version, Windows, the dongles seen, and the
    // rolling log the modules keep in memory (AppLog, plus the last DAB tuning run). No callsign, no location, no audio.
    //
    // The report goes to a Google Form that accepts a single text answer (the app posts to its public endpoint, so the
    // user needs no account); a copy is always kept in %AppData%\SDRCrew\logs. If the upload fails (no internet) the user
    // is shown the file and a mail already addressed to the author, to attach it by hand.
    public static class ProblemReport
    {
        private const string FormUrl = "https://docs.google.com/forms/d/e/1FAIpQLSdnLwshb89FMTL0dNth4Mr4B2B2mOjbIj1FKabl3qzGuCoTAw/formResponse";
        private const string FormField = "entry.243327029";
        // Google answers HTTP 413 above ~32 000 characters (measured 2026-10-07: 30 000 ok, 35 000 refused), whatever the
        // documented answer limit says. A real session log is far bigger than a test one, so the report is always trimmed.
        private const int FormMaxChars = 28000;
        private const int FormRetryChars = 9000;   // second attempt if the first is refused as too large
        private static bool _sending;

        /// <summary>Command for XAML buttons: CommandParameter is the module name shown in the report.</summary>
        public static System.Windows.Input.ICommand SendCommand { get; } = new RelayCommand(p => _ = SendAsync(p as string ?? "?"));

        /// <param name="module">Short name shown at the top of the report ("DAB", "AIS", "Info"...).</param>
        /// <param name="status">What the user sees on screen right now (setup status, last error...), may be empty.</param>
        /// <param name="devices">Dongles already enumerated by the caller; enumerated here when null.</param>
        /// <param name="extra">Module-specific header lines.</param>
        public static async Task SendAsync(string module, string status = "", IEnumerable<DeviceInfo>? devices = null, IEnumerable<string>? extra = null)
        {
            if (_sending) return;
            _sending = true;
            try
            {
                devices ??= await EnumerateDevicesAsync();
                var report = Build(module, status, devices, extra);

                string? path = null;
                try
                {
                    var dir = Path.Combine(SDRCrew.Web.Services.Rtl433.Rtl433SettingsStore.AppDataDir, "logs");
                    Directory.CreateDirectory(dir);
                    path = Path.Combine(dir, $"segnalazione-{module.ToLowerInvariant()}-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
                    File.WriteAllText(path, report, new UTF8Encoding(true));
                }
                catch { path = null; }

                // Too long: keep the start (system, dongle, module header) and the end (the latest events), drop the middle.
                var sent = false;
                var reason = "";
                foreach (var limit in new[] { FormMaxChars, FormRetryChars })
                {
                    var payload = Trim(report, limit);
                    (sent, reason) = await Task.Run(() => PostAsync(payload));
                    if (sent) break;
                    AppLog.Write("Segnalazione", $"invio con {payload.Length} caratteri non riuscito: {reason}");
                    if (!reason.Contains("413")) break;   // only "too large" is worth a shorter second try
                }

                var owner = Application.Current?.MainWindow;
                if (sent)
                {
                    AppMessageBox.Show(owner, Res.Strings.Report_Sent, "SDRCrew", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                // Offline fallback: folder + pre-addressed mail.
                if (path != null) { try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\""); } catch { } }
                try
                {
                    var subject = Uri.EscapeDataString(string.Format(CultureInfo.InvariantCulture, Res.Strings.Report_MailSubject, module));
                    var body = Uri.EscapeDataString(string.Format(CultureInfo.InvariantCulture, Res.Strings.Report_MailBody, module, path == null ? "-" : Path.GetFileName(path), status));
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo($"{ContactInfo.EmailMailto}?subject={subject}&body={body}") { UseShellExecute = true });
                }
                catch { }
                AppMessageBox.Show(owner, string.Format(CultureInfo.InvariantCulture, Res.Strings.Report_Dialog, path ?? "-", ContactInfo.Email) + "\n\n(" + reason + ")",
                    "SDRCrew", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            finally { _sending = false; }
        }

        /// <summary>The full report text without sending it (used by the opt-in SDRplay telemetry).</summary>
        public static async Task<string> BuildTextAsync(string module, string status = "") => Build(module, status, await EnumerateDevicesAsync(), null);

        // Keeps the start (system, dongle, module header) and the end (the latest events), drops the middle.
        private static string Trim(string report, int limit) =>
            report.Length <= limit ? report : report[..(limit / 4)] + "\n[... parte centrale omessa ...]\n" + report[^(limit - limit / 4)..];

        // Returns (ok, reason): the reason is the HTTP status or the exception, so a failure is never silent.
        /// <summary>
        /// "Segnala un bug o un'idea": a short, genuinely anonymous note - just the user's own words plus
        /// enough context (version, OS, language) to be actionable, deliberately NOT the full rolling log
        /// SendAsync attaches (that can contain tuned frequencies, callsigns heard, etc., which isn't in
        /// the spirit of "anonymous"). Same Google Form endpoint, so no second inbox to check.
        /// </summary>
        public static async Task<bool> SendFeedbackAsync(string kind, string message)
        {
            var ver = System.Reflection.Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                is [System.Reflection.AssemblyInformationalVersionAttribute iv, ..] ? iv.InformationalVersion.Split('+')[0] : "?";
            var sb = new StringBuilder();
            sb.AppendLine($"SDRCrew - segnalazione anonima ({kind})");
            sb.AppendLine($"Versione:      {ver}");
            sb.AppendLine($"Sistema:       {System.Runtime.InteropServices.RuntimeInformation.OSDescription} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})");
            sb.AppendLine($"Lingua app:    {Loc.Chosen.Name}");
            sb.AppendLine();
            sb.AppendLine(message);
            var (sent, _) = await Task.Run(() => PostAsync(sb.ToString()));
            return sent;
        }

        private static async Task<(bool, string)> PostAsync(string payload)
        {
            try
            {
                using var http = new HttpClient(new HttpClientHandler { UseProxy = true, DefaultProxyCredentials = System.Net.CredentialCache.DefaultCredentials }) { Timeout = TimeSpan.FromSeconds(25) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew-report/1.4");
                using var content = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>(FormField, payload) });
                using var response = await http.PostAsync(FormUrl, content);
                return (response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
            }
            catch (Exception ex) { return (false, ex.GetType().Name + ": " + ex.Message); }
        }

        private static async Task<IReadOnlyList<DeviceInfo>> EnumerateDevicesAsync()
        {
            try
            {
                var enumerator = App.Services.GetRequiredService<DeviceEnumerator>();
                var busy = RtlTcpHub.Instance.HeldDevices.ToHashSet();
                var task = enumerator.EnumerateAsync(busy);
                if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10))) == task) return (await task).ToList();
            }
            catch { }
            return Array.Empty<DeviceInfo>();
        }

        private static string Build(string module, string status, IEnumerable<DeviceInfo> devices, IEnumerable<string>? extra)
        {
            var sb = new StringBuilder();
            var ver = System.Reflection.Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                is [System.Reflection.AssemblyInformationalVersionAttribute iv, ..] ? iv.InformationalVersion.Split('+')[0] : "?";
            sb.AppendLine($"SDRCrew - segnalazione ({module})");
            sb.AppendLine($"Versione:      {ver}");
            sb.AppendLine($"Sistema:       {System.Runtime.InteropServices.RuntimeInformation.OSDescription} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})");
            sb.AppendLine($"Lingua app:    {Loc.Chosen.Name}");
            sb.AppendLine($"Data:          {DateTime.Now:yyyy-MM-dd HH:mm:ss} (UTC{DateTimeOffset.Now:zzz})");
            if (!string.IsNullOrWhiteSpace(status)) sb.AppendLine($"Stato visto:   {status}");
            if (extra != null) foreach (var line in extra) sb.AppendLine(line);
            sb.AppendLine("Dongle:");
            var any = false;
            foreach (var d in devices)
            {
                any = true;
                sb.AppendLine($"  #{d.Index} {d.Name}  utilizzabile={d.Usable}{(d.ActiveModule != null ? "  in uso da " + d.ActiveModule : "")}");
            }
            if (!any) sb.AppendLine("  (nessuno rilevato)");

            if (DabSetupLog.HasLog)
            {
                sb.AppendLine();
                sb.AppendLine("=== Ultima sintonizzazione DAB ===");
                sb.Append(DabSetupLog.GetText());
            }
            sb.AppendLine();
            sb.AppendLine("=== Registro dell'app (dall'avvio) ===");
            sb.Append(AppLog.GetText());
            return sb.ToString();
        }
    }
}
