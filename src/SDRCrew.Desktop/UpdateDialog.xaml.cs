using System;
using System.Globalization;
using System.Windows;
using SDRCrew.Desktop.Infrastructure;
using Velopack;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop
{
    // Shown once at startup when UpdateService.CheckAsync() finds a newer version, and from the manual
    // "Controlla aggiornamenti" button. "Più tardi" just closes the dialog - nothing is downloaded, and
    // the same version will be offered again next launch (Velopack has no snooze/skip state of its own).
    public partial class UpdateDialog : Window
    {
        private readonly UpdateInfo _info;

        public UpdateDialog(UpdateInfo info)
        {
            InitializeComponent();
            _info = info;
            var version = info.TargetFullRelease.Version;
            TitleText.Text = Res.Strings.UpdateDialog_NewVersionAvailable;
            VersionText.Text = string.Format(CultureInfo.CurrentUICulture, Res.Strings.UpdateDialog_VersionFormat,
                version, UpdateService.CurrentVersion?.ToString() ?? Res.Strings.UpdateDialog_UnknownVersion);

            var notes = info.TargetFullRelease.NotesMarkdown;
            if (!string.IsNullOrWhiteSpace(notes))
            {
                NotesText.Text = notes;
                NotesBorder.Visibility = Visibility.Visible;
            }
        }

        private void Later_Click(object sender, RoutedEventArgs e) => Close();

        private async void Install_Click(object sender, RoutedEventArgs e)
        {
            InstallButton.IsEnabled = false;
            LaterButton.IsEnabled = false;
            ErrorText.Visibility = Visibility.Collapsed;
            ProgressPanel.Visibility = Visibility.Visible;
            try
            {
                await UpdateService.DownloadAsync(_info, pct =>
                    Dispatcher.Invoke(() => { ProgressBar.Value = pct; ProgressText.Text = string.Format(CultureInfo.CurrentUICulture, Res.Strings.UpdateDialog_Downloading, pct); }));
                ProgressText.Text = Res.Strings.UpdateDialog_Restarting;
                UpdateService.ApplyAndRestart(_info); // does not return: the process exits and the updated one relaunches
            }
            catch (Exception ex)
            {
                ProgressPanel.Visibility = Visibility.Collapsed;
                ErrorText.Text = string.Format(CultureInfo.CurrentUICulture, Res.Strings.UpdateDialog_UpdateFailedDialog, ex.Message);
                ErrorText.Visibility = Visibility.Visible;
                InstallButton.IsEnabled = true;
                LaterButton.IsEnabled = true;
            }
        }
    }
}
