using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Settings
{
    /// <summary>
    /// "Diagnostica": the facts about this computer and the load of the program, in a text the user can copy and send. The measure of the
    /// load (a few seconds) tells apart a computer that is simply slow from a program that is drawing too much. Nothing here is sent
    /// anywhere by the program and nothing personal is included (no names, no position, no keys, no frequencies).
    /// </summary>
    public partial class DiagnosticsWindow : Window
    {
        private bool _busy;

        public DiagnosticsWindow()
        {
            InitializeComponent();
            Title = Loc.T("Diagnostica", "Diagnostics");
            Intro.Text = Loc.T("Qui trovi i dati del tuo computer e quanto lavora il programma: se qualcosa va a scatti, premi «Copia» e incolla il testo nella mail. Il programma non lo invia da solo e non contiene nomi, posizione, chiavi o frequenze.",
                "Here are the facts about your computer and how hard the program works: if something stutters, press 'Copy' and paste the text in your email. The program does not send it by itself and it contains no names, position, keys or frequencies.");
            CopyButton.Content = Loc.T("Copia", "Copy"); MeasureButton.Content = Loc.T("Misura di nuovo (4 s)", "Measure again (4 s)"); SaveButton.Content = Loc.T("Salva in un file…", "Save to a file…");
            Loaded += async (_, _) => await RefreshAsync();
        }

        private async Task RefreshAsync()
        {
            if (_busy) return; _busy = true; MeasureButton.IsEnabled = false;
            try
            {
                ReportBox.Text = Loc.T("Sto misurando (4 secondi): lascia il programma come stava quando va a scatti…", "Measuring (4 seconds): leave the program as it was when it stutters…");
                var frames = 0; EventHandler counter = (_, _) => frames++; CompositionTarget.Rendering += counter;
                string load;
                try { load = await SystemDiagnostics.LoadAsync(4000); } finally { CompositionTarget.Rendering -= counter; }
                var sb = new StringBuilder();
                sb.AppendLine("=== SDRCrew · diagnostica ===");
                sb.AppendLine($"Data               {DateTime.Now:yyyy-MM-dd HH:mm} (UTC{DateTimeOffset.Now:zzz})");
                sb.Append(await Task.Run(() => SystemDiagnostics.Basic(string.IsNullOrEmpty(AppInfo.Version) ? "?" : AppInfo.Version)));
                sb.AppendLine($"Lingua del programma {Loc.Chosen.Name}");
                sb.AppendLine();
                sb.AppendLine("Interfaccia");
                var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX * 100;
                sb.AppendLine($"  Schermo          {SystemParameters.PrimaryScreenWidth:0}x{SystemParameters.PrimaryScreenHeight:0} (scala {dpi:0}%)");
                sb.AppendLine($"  Disegno scelto   {(RenderModeSettings.WantsHardware ? "scheda video (accelerato)" : "processore (software, predefinito)")}");
                sb.AppendLine($"  In uso ora       {(RenderOptions.ProcessRenderMode == System.Windows.Interop.RenderMode.SoftwareOnly ? "solo software" : "con scheda video se possibile")}, livello grafico {RenderCapability.Tier >> 16}");
                sb.AppendLine($"  Immagini al s    {frames / 4.0:0.0} (su 4 s; senza attività visibile può essere basso senza problemi)");
                sb.AppendLine();
                sb.Append(load);
                sb.AppendLine();
                sb.AppendLine("Ricevitori");
                var any = false;
                try
                {
                    var enumerator = App.Services.GetRequiredService<DeviceEnumerator>();
                    var task = enumerator.EnumerateAsync(RtlTcpHub.Instance.HeldDevices.ToHashSet());
                    if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(8))) == task)
                        foreach (var d in await task) { any = true; sb.AppendLine($"  #{d.Index} {d.Name}  utilizzabile={d.Usable}{(d.ActiveModule != null ? "  in uso da " + d.ActiveModule : "")}"); }
                }
                catch (Exception) { }
                if (!any) sb.AppendLine("  (nessuno rilevato)");
                ReportBox.Text = sb.ToString(); Msg.Text = "";
            }
            finally { _busy = false; MeasureButton.IsEnabled = true; }
        }

        private void Copy_Click(object sender, RoutedEventArgs e)
        {
            try { Clipboard.SetText(ReportBox.Text); Msg.Text = Loc.T("Copiato: incollalo nella mail.", "Copied: paste it in your email."); }
            catch (Exception) { Msg.Text = Loc.T("Appunti non disponibili: salva in un file.", "Clipboard not available: save to a file."); }
        }

        private async void Measure_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dlg = new Microsoft.Win32.SaveFileDialog { FileName = $"sdrcrew-diagnostica-{DateTime.Now:yyyyMMdd-HHmm}.txt", Filter = "Text|*.txt" };
                if (dlg.ShowDialog(this) == true) { File.WriteAllText(dlg.FileName, ReportBox.Text, new UTF8Encoding(false)); Msg.Text = Loc.T("Salvato.", "Saved."); }
            }
            catch (Exception ex) { Msg.Text = ex.Message; }
        }
    }
}
