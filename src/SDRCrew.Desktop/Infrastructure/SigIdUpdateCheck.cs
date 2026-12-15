using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using SDRCrew.Desktop.Controls;
using SDRCrew.Web;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Rtl433;
using SDRCrew.Web.Services.SigId;

namespace SDRCrew.Desktop.Infrastructure
{
    // At startup: if the Artemis signal database is installed and the official release list has a newer version, ask whether to
    // download it. Nothing is downloaded without a "yes". A "no" is remembered per version, so the same version is not asked again.
    // Offline or rate-limited: silent.
    public static class SigIdUpdateCheck
    {
        private static string DeclinedPath => Path.Combine(Rtl433SettingsStore.AppDataDir, "sigid-declined.txt");

        private static int Declined()
        {
            try { return File.Exists(DeclinedPath) && int.TryParse(File.ReadAllText(DeclinedPath).Trim(), out var v) ? v : 0; }
            catch { return 0; }
        }

        private static void Decline(int version)
        {
            try { Directory.CreateDirectory(Rtl433SettingsStore.AppDataDir); File.WriteAllText(DeclinedPath, version.ToString()); } catch { }
        }

        /// <summary>Call once after the main window is up. Fire and forget; never throws.</summary>
        public static async Task RunAsync(Window? owner)
        {
            try
            {
                var f = SigIdDatabase.InstalledFolder();
                if (f == null) return;   // no database installed: the user never asked for Artemis, nothing to update
                int have = int.TryParse(Path.GetFileName(f).AsSpan(1), out var n) ? n : 0;

                var rel = await SigIdDownloader.GetLatestAsync();
                if (rel.Version <= have || rel.Version <= Declined()) return;

                var text = Loc.T(
                    $"È disponibile un aggiornamento del database dei segnali Artemis: versione {rel.Version} (tu hai la {have}).\n" +
                    $"Il download è di circa {Math.Max(1, rel.Size / 1048576)} MB, verificato con SHA-256.\n\nVuoi aggiornarlo ora?",
                    $"An update of the Artemis signal database is available: version {rel.Version} (you have {have}).\n" +
                    $"The download is about {Math.Max(1, rel.Size / 1048576)} MB, checked with SHA-256.\n\nDo you want to update it now?");
                var r = AppMessageBox.Show(owner, text, Loc.T("Database Artemis", "Artemis database"), MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (r != MessageBoxResult.Yes) { Decline(rel.Version); return; }

                AppLog.Write("Artemis", $"updating database v{have} -> v{rel.Version}");
                await SigIdDownloader.InstallAsync(rel);
                SigIdService.Reload();
                AppMessageBox.Show(owner,
                    Loc.T($"Database Artemis aggiornato alla versione {rel.Version}. Riapri la scheda «Identifica segnale» per usarlo.",
                          $"Artemis database updated to version {rel.Version}. Reopen the \"Identify signal\" tab to use it."),
                    Loc.T("Database Artemis", "Artemis database"), MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                AppLog.Write("Artemis", "startup update check: " + ex.Message);   // offline / rate limit / download error
            }
        }
    }
}
