using System.Windows;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;

namespace SDRCrew.Desktop.Controls
{
    // The one "Aiutaci a crescere" question: the anonymous usage count and the technical logs of every receiver, two separate boxes
    // (different data) with one Confirm button. The usage count is ticked only if the user said yes before; the logs are ticked by default.
    public partial class HelpUsDialog : Window
    {
        public bool SendStats => StatsCheck.IsChecked == true;
        public bool SendLogs => LogsCheck.IsChecked == true;

        public HelpUsDialog(bool statsPrefill, bool logsPrefill)
        {
            InitializeComponent();
            Title = Loc.T("Aiutaci a crescere", "Help us grow");
            IntroText.Text = Loc.T(
                "SDRCrew è gratuito e lo sviluppo è di una sola persona. Per dimostrare ai produttori di hardware che il programma si sta diffondendo, e per correggere gli errori con i vari ricevitori, ci servono due tipi di dati. Non sono dati personali e sono separati: scegli tu. L'invio dei log tecnici è già spuntato: toglilo se non vuoi aiutarci.",
                "SDRCrew is free and built by a single person. To show hardware makers that the program is spreading, and to fix errors with the various receivers, we need two kinds of data. They are not personal data and they are separate: you choose. Sending the technical logs is already ticked: untick it if you prefer not to help.");
            StatsCheck.Content = Loc.T("Invia dati anonimi sull'uso del programma", "Send anonymous usage data");
            StatsDetail.Text = UsageStats.Description;
            LogsCheck.Content = Loc.T("Invia i log tecnici dei ricevitori (per correggere gli errori)", "Send the receivers' technical logs (to fix errors)");
            LogsDetail.Text = HardwareTelemetry.Description;
            Footer.Text = Loc.T("Puoi cambiare idea in qualsiasi momento in Impostazioni.",
                                "You can change your mind at any time in Settings.");
            OkButton.Content = Loc.T("Conferma", "Confirm");
            StatsCheck.IsChecked = statsPrefill;
            LogsCheck.IsChecked = logsPrefill;
            Loaded += (_, __) => OkButton.Focus();
        }

        private void Ok_Click(object sender, RoutedEventArgs e) { DialogResult = true; Close(); }
    }
}
