using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Online;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Desktop.Infrastructure
{
    public sealed class SwlSettings
    {
        public string User { get; set; } = "";
        public string Password { get; set; } = "";          // protected with the Windows account of the user (DPAPI), never in clear
        public bool SendAutomatically { get; set; } = true;
        public bool FromDecodes { get; set; }
        public int PerDay { get; set; } = 30;                // automatic reports a day, 0 = no limit
        public List<string> ExcludedContinents { get; set; } = new();
        public string CqZones { get; set; } = "";            // empty = every zone
    }

    /// <summary>The listener's eQSL tool: keeps the reports, sends the pending ones to eQSL.cc one at a time and,
    /// when asked to, writes a report for each new station decoded by the user's own receiver.</summary>
    public static class SwlService
    {
        private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(30) };
        private static readonly SemaphoreSlim Sending = new(1, 1);
        private static SwlLog? _log;
        private static SwlSettings? _settings;
        private static bool _badLogin;

        public static SwlLog Log => _log ??= new SwlLog();
        public static SwlSettings Settings => _settings ??= Load();

        /// <summary>Raised with a line to show under the list.</summary>
        public static event Action<string>? Status;

        private static string FilePath => Path.Combine(Rtl433SettingsStore.AppDataDir, "swl_settings.json");

        private static SwlSettings Load()
        {
            try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<SwlSettings>(File.ReadAllText(FilePath)) ?? new(); }
            catch { }
            return new();
        }

        public static void Save()
        {
            try { File.WriteAllText(FilePath, JsonSerializer.Serialize(Settings)); } catch { }
        }

        public static void SetAccount(string user, string password)
        {
            Settings.User = user.Trim();
            Settings.Password = password.Length == 0 ? "" : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser));
            _badLogin = false;
            Save();
        }

        public static string Password
        {
            get
            {
                try { return Settings.Password.Length == 0 ? "" : Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(Settings.Password), null, DataProtectionScope.CurrentUser)); }
                catch { return ""; }
            }
        }

        public static bool HasAccount => Settings.User.Length > 0 && Settings.Password.Length > 0;

        /// <summary>Sends the pending reports if the automatic sending is on.</summary>
        public static void SendIfAutomatic()
        {
            if (Settings.SendAutomatically && !_badLogin) _ = SendPendingAsync();
        }

        public static async Task SendPendingAsync(bool askedByUser = false)
        {
            if (!HasAccount) { Status?.Invoke(Loc.T("Scrivi utente e password di eQSL.cc per inviare.", "Enter your eQSL.cc user and password to send.")); return; }
            if (askedByUser) _badLogin = false;
            if (!await Sending.WaitAsync(0)) return;
            try
            {
                var sent = 0;
                while (!_badLogin && Log.All().FindLast(r => r.Status == SwlStatus.Pending) is { } report)
                {
                    if (sent > 0) await Task.Delay(5000);   // one record at a time, without pressing on the server
                    var answer = await Eqsl.SendAsync(Client, Settings.User, Password, report);
                    if (answer.Outcome == EqslOutcome.BadLogin)
                    {
                        _badLogin = true;   // no retries with a wrong password until the user saves it again
                        Status?.Invoke(Loc.T("eQSL.cc non riconosce utente e password: controllali e salva di nuovo.", "eQSL.cc does not accept the user and password: check them and save again."));
                        break;
                    }
                    if (answer.Outcome == EqslOutcome.Unavailable) { Status?.Invoke(answer.Text); break; }
                    report.Status = answer.Outcome == EqslOutcome.Rejected ? SwlStatus.Rejected : SwlStatus.Sent;
                    report.Answer = answer.Text;
                    Log.Update();
                    Status?.Invoke(report.Call + ": " + answer.Text);
                    sent++;
                }
            }
            finally { Sending.Release(); }
        }

        /// <summary>Called for every message decoded from the user's own receiver (never for a remote one).</summary>
        public static void OnDecoded(DigitalLogEntry e)
        {
            if (!Settings.FromDecodes || e.Callsign is not { } call || e.Band == null) return;
            var mode = e.Mode.StartsWith("JS8", StringComparison.Ordinal) ? "JS8" : e.Mode;
            if (mode == "WSPR") return;   // a beacon, not a contact
            if (!SwlZoneFilter.Allows(call, Settings.ExcludedContinents, Settings.CqZones)) return;
            var words = e.Message.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var first = words.Length > 1 ? words[0].Trim('<', '>') : "";
            var working = !first.Equals(call, StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(first, @"^[A-Z0-9/]{3,13}$") && Regex.IsMatch(first, @"\d") && Regex.IsMatch(first, "[A-Z]") ? first : "";
            var report = new SwlReport
            {
                Utc = e.UtcTime,
                Mhz = e.Mhz + e.AudioHz / 1e6,
                Mode = mode,
                Call = call,
                Working = working,
                Rst = (e.SnrDb >= 0 ? "+" : "-") + Math.Abs(e.SnrDb).ToString("00"),
                Note = "SNR " + e.SnrDb + " dB",
            };
            if (Log.AddAutomatic(report, Settings.PerDay)) SendIfAutomatic();
        }
    }
}
