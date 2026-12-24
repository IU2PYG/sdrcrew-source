using System;
using System.Threading.Tasks;
using System.Windows;
using SDRCrew.Desktop.Controls;
using SDRCrew.Web;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Infrastructure
{
    // The EiBi shortwave schedule has a file for each season (summer from the last Sunday of March, winter from the last Sunday of October). At startup, if the
    // season in force is not the one the program's copy belongs to, or EiBi corrected the file since, ask whether to download it; nothing is downloaded without a "yes". A "no" is
    // remembered for that season or correction (the Shortwave tab has a button for later); a file that is not published yet, or no connection, is asked again the next day.
    public static class EibiUpdateCheck
    {
        /// <summary>Call once after the main window is up. Fire and forget; never throws.</summary>
        public static async Task RunAsync(Window? owner)
        {
            try
            {
                if (EibiUpdater.TriedToday()) return;
                var offer = await EibiUpdater.CheckAsync();
                if (offer == null || EibiUpdater.Declined(offer.Id)) return;
                await AskAndDownloadAsync(owner, offer, remember: true);
            }
            catch (Exception ex) { AppLog.Write("EiBi", "startup check: " + ex.Message); }
        }

        /// <summary>The button of the Shortwave tab: checks and asks even if the user said no before.</summary>
        public static async Task RunManualAsync(Window? owner)
        {
            var title = Loc.T("Elenco onde corte", "Shortwave schedule");
            try
            {
                var offer = await EibiUpdater.CheckAsync();
                if (offer == null)
                {
                    AppMessageBox.Show(owner, Loc.T("L'elenco delle onde corte è già aggiornato.", "The shortwave schedule is already up to date."),
                        title, MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                await AskAndDownloadAsync(owner, offer, remember: false);
            }
            catch (Exception ex)
            {
                AppLog.Write("EiBi", "manual update: " + ex.Message);
                AppMessageBox.Show(owner, Loc.T("Non riesco a scaricare l'elenco (", "Cannot download the schedule (") + ex.Message + ")", title, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private static async Task AskAndDownloadAsync(Window? owner, EibiUpdater.Offer offer, bool remember)
        {
            var season = offer.Season;
            var name = season.ToUpperInvariant();
            var kind = season[0] == 'b' ? Loc.T("invernale", "winter") : Loc.T("estiva", "summer");
            var have = (EibiUpdater.BestFile().Season ?? "?").ToUpperInvariant();
            var text = offer.NewSeason
                ? Loc.T(
                    $"Dal {EibiUpdater.SeasonStart(season):d MMMM yyyy} è in vigore la stagione {kind} {name} degli orari delle stazioni a onde corte, ma il tuo elenco è ancora quello {have}: " +
                    $"molte stazioni hanno cambiato frequenze e orari.\n\nScarico il nuovo elenco da eibispace.de (circa 0,5 MB)? Serve la connessione a Internet.",
                    $"Since {EibiUpdater.SeasonStart(season):d MMMM yyyy} the {kind} season {name} of the shortwave station schedules is in force, but your list is still {have}: " +
                    $"many stations changed frequencies and times.\n\nDownload the new list from eibispace.de (about 0.5 MB)? An Internet connection is needed.")
                : Loc.T(
                    $"EiBi ha aggiornato l'elenco {name} delle stazioni a onde corte il {offer.Published:d MMMM yyyy}: il tuo è più vecchio.\n\nScarico il nuovo elenco da eibispace.de (circa 0,5 MB)?",
                    $"EiBi updated the {name} shortwave station schedule on {offer.Published:d MMMM yyyy}: yours is older.\n\nDownload the new list from eibispace.de (about 0.5 MB)?");
            var title = Loc.T("Elenco onde corte", "Shortwave schedule");
            if (AppMessageBox.Show(owner, text, title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                if (remember) EibiUpdater.Decline(offer.Id);
                return;
            }
            AppLog.Write("EiBi", $"download of sked-{season}.csv");
            var error = await EibiUpdater.DownloadAsync(season);
            if (error != null)
            {
                EibiUpdater.MarkTried();
                AppLog.Write("EiBi", "download failed: " + error);
                AppMessageBox.Show(owner, error, title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (App.Services.GetService(typeof(ShortwaveScheduleTable)) is ShortwaveScheduleTable table) table.Reload();
            AppMessageBox.Show(owner, Loc.T($"Elenco della stagione {name} scaricato. La scheda «Onde corte» lo usa subito.", $"Season {name} schedule downloaded. The \"Shortwave\" tab uses it right away."),
                title, MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
}
