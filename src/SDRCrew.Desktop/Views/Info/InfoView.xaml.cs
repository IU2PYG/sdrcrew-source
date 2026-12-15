using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using SDRCrew.Desktop.Controls;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Views.Info
{
    // Static "contatti e supporto" page - no ModuleManager/dongle involved. Links live in
    // Infrastructure/ContactInfo.cs; update the constants there, not this file, when the real
    // email/QRZ/donation links are ready.
    public partial class InfoView : UserControl
    {
        public InfoView()
        {
            InitializeComponent();
            RxTitle.Text = SDRCrew.Web.Loc.T("📡 Airspy, HackRF, SDRplay: perché non compaiono?", "📡 Airspy, HackRF, SDRplay: why do they not show up?");
            RxIntro.Text = SDRCrew.Web.Loc.T("Compaiono nell'elenco dei dongle (con numero 100 e oltre) solo se sono collegati e Windows li gestisce con il driver giusto. Il controllo dice cosa vede SoapySDR, cosa vede Windows sulla USB e con quale driver, e, per l'SDRplay, se l'API 3.15 è installata e il suo servizio risponde.",
                                             "They show up in the dongle list (numbered 100 and up) only when they are plugged in and Windows drives them with the right driver. The check says what SoapySDR sees, what Windows sees on USB and with which driver, and, for the SDRplay, whether API 3.15 is installed and its service answers.");
            RxCheckButton.Content = SDRCrew.Web.Loc.T("Controlla i ricevitori", "Check the receivers");
            // dev aid: SDRCREW_RXCHECK=1 runs the receivers check as soon as the tab is shown
            if (System.Environment.GetEnvironmentVariable("SDRCREW_RXCHECK") == "1") Loaded += (_, __) => OnCheckReceivers(this, new RoutedEventArgs());
        }

        private async void OnCheckReceivers(object sender, RoutedEventArgs e)
        {
            RxCheckButton.IsEnabled = false;
            RxResult.Visibility = Visibility.Visible;
            RxResult.Text = SDRCrew.Web.Loc.T("Controllo in corso…", "Checking…");
            try { RxResult.Text = await SDRCrew.Web.Services.Soapy.SoapyDiagnostics.RunAsync(); }
            catch (System.Exception ex) { RxResult.Text = ex.Message; }
            finally { RxCheckButton.IsEnabled = true; }
        }

        private void OnReportProblem(object sender, System.Windows.RoutedEventArgs e) =>
            _ = SDRCrew.Desktop.Infrastructure.ProblemReport.SendAsync("Info");

        private async void OnSendFeedback(object sender, RoutedEventArgs e)
        {
            var message = FeedbackText.Text.Trim();
            if (message.Length == 0)
            {
                AppMessageBox.Show(Window.GetWindow(this), Res.Strings.Info_FeedbackEmpty, "SDRCrew", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var kind = FeedbackKindCombo.SelectedIndex == 1 ? Res.Strings.Info_FeedbackKindRequest : Res.Strings.Info_FeedbackKindBug;
            FeedbackSendButton.IsEnabled = false;
            try
            {
                var sent = await SDRCrew.Desktop.Infrastructure.ProblemReport.SendFeedbackAsync(kind, message);
                var owner = Window.GetWindow(this);
                if (sent)
                {
                    FeedbackText.Text = "";
                    AppMessageBox.Show(owner, Res.Strings.Info_FeedbackSent, "SDRCrew", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    AppMessageBox.Show(owner, Res.Strings.Info_FeedbackFailed, "SDRCrew", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            finally { FeedbackSendButton.IsEnabled = true; }
        }

        private void OnRequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
            catch { /* best effort - e.g. no default browser/mail client configured */ }
            e.Handled = true;
        }
    }
}
