using System.Linq;
using System.Windows;
using System.Windows.Media;
using SDRCrew.Desktop.Infrastructure;

namespace SDRCrew.Desktop.Views.Settings
{
    // General app settings - reached from the gear button in MainWindow's header. Currently just
    // language; add further sections here (not back in the header bar) as they come up.
    public partial class SettingsDialog : Window
    {
        private void LocBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            var t = LocBox.Text.Trim();
            if (t.Length == 0 || SDRCrew.Web.Services.MaidenheadLocator.TryParse(t, out _, out _)) SDRCrew.Web.Services.StationLocator.Set(t);
            UpdateLocInfo();
        }

        private void CallBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            var t = CallBox.Text.Trim();
            if (t.Length == 0 || SDRCrew.Web.Services.StationCallsign.IsValid(t)) SDRCrew.Web.Services.StationCallsign.Set(t);
            UpdateCallInfo();
        }

        private void UpdateCallInfo()
        {
            if (CallInfo == null) return;
            var t = CallBox.Text.Trim();
            if (t.Length == 0) CallInfo.Text = SDRCrew.Web.Loc.T("Es. IU2PYG. Serve ai modi digitali (FT8, FT4, FT2): un messaggio che comincia col tuo nominativo si legge piu' facilmente.", "E.g. IU2PYG. Used by the digital modes (FT8, FT4, FT2): a message that starts with your call is easier to read.");
            else if (SDRCrew.Web.Services.StationCallsign.IsValid(t)) CallInfo.Text = SDRCrew.Web.Loc.T("Salvato: i modi digitali lo usano come informazione a priori.", "Saved: the digital modes use it as a-priori information.");
            else CallInfo.Text = SDRCrew.Web.Loc.T("Nominativo non valido (serve ad es. IU2PYG o IU2PYG/P).", "Invalid call sign (use e.g. IU2PYG or IU2PYG/P).");
        }

        private void UpdateLocInfo()
        {
            if (LocInfo == null) return;
            var t = LocBox.Text.Trim();
            if (t.Length == 0) { LocInfo.Text = SDRCrew.Web.Loc.T("Es. JN45QR (6 caratteri) o 45.51, 9.21. Vale per tutto il programma: Digitale, Satelliti, Sonde, ADS-B, Mappa.", "E.g. JN45QR (6 characters) or 45.51, 9.21. Used by the whole program: Digital, Satellites, Sondes, ADS-B, Map."); return; }
            if (SDRCrew.Web.Services.MaidenheadLocator.TryParse(t, out var lat, out var lon))
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                LocInfo.Text = string.Format(inv, "{0:0.0000}° {1}, {2:0.0000}° {3}", System.Math.Abs(lat), lat >= 0 ? "N" : "S", System.Math.Abs(lon), lon >= 0 ? "E" : "W")
                    + "  ·  " + SDRCrew.Web.Loc.T("salvato, vale per tutto il programma", "saved, used by the whole program");
            }
            else LocInfo.Text = SDRCrew.Web.Loc.T("Locatore non valido (serve ad es. JN45QR).", "Invalid locator (use e.g. JN45QR).");
        }

        private void MapCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (MapCombo.SelectedIndex < 0) return;
            MapStyle.Set((MapStyleKind)MapCombo.SelectedIndex);
            UpdateMapInfo();
        }

        private void UpdateMapInfo()
        {
            MapInfo.Text = MapStyle.Current switch
            {
                MapStyleKind.Relief => SDRCrew.Web.Loc.T("Curve di livello e rilievo: utile per radiosonde e collegamenti in montagna. Zoom fino a 17.", "Contour lines and relief: handy for radiosondes and mountain paths. Zoom up to 17."),
                MapStyleKind.Satellite => SDRCrew.Web.Loc.T("Immagini satellitari Sentinel-2 (aggiornate al 2016, risoluzione 10 m): ottime per orientarsi, non per vedere le singole case. Zoom fino a 13.", "Sentinel-2 satellite imagery (as of 2016, 10 m resolution): good for orientation, not for single buildings. Zoom up to 13."),
                _ => SDRCrew.Web.Loc.T("Mappa stradale OpenStreetMap. Valgono per tutte le mappe del programma (ADS-B, Satelliti, Mappa). Google Maps non è utilizzabile: le sue condizioni vietano l'uso in un programma gratuito.", "OpenStreetMap road map. Applies to every map in the program (ADS-B, Satellites, Map). Google Maps cannot be used: its terms forbid use in a free program."),
            };
        }

        public SettingsDialog()
        {
            InitializeComponent();
            MapTitle.Text = SDRCrew.Web.Loc.T("Mappe", "Maps");
            MapCombo.Items.Add(SDRCrew.Web.Loc.T("Stradale (OpenStreetMap)", "Road (OpenStreetMap)"));
            MapCombo.Items.Add(SDRCrew.Web.Loc.T("Rilievo (OpenTopoMap)", "Relief (OpenTopoMap)"));
            MapCombo.Items.Add(SDRCrew.Web.Loc.T("Satellitare (Sentinel-2)", "Satellite (Sentinel-2)"));
            MapCombo.SelectedIndex = (int)MapStyle.Current;
            UpdateMapInfo();
            HighlightCurrent();
            HighlightTheme();
            LocTitle.Text = SDRCrew.Web.Loc.T("Il mio locatore", "My locator");
            LocBox.Text = SDRCrew.Web.Services.StationLocator.Value;
            UpdateLocInfo();
            CallTitle.Text = SDRCrew.Web.Loc.T("Il mio nominativo", "My call sign");
            CallBox.Text = SDRCrew.Web.Services.StationCallsign.Value;
            UpdateCallInfo();
            RemoteTitle.Text = SDRCrew.Web.Loc.T("Ascolto da telefono", "Listen from your phone");
            RemoteCheck.Content = SDRCrew.Web.Loc.T("Permetti l'ascolto da telefono (browser)", "Allow listening from a phone (browser)");
            RemoteSilenceCheck.Content = SDRCrew.Web.Loc.T("Silenzia il PC mentre è collegato un telefono", "Keep the PC silent while a phone is connected");
            TunnelCheck.Content = SDRCrew.Web.Loc.T("Raggiungibile anche da fuori casa (tunnel Cloudflare)", "Reachable from outside home too (Cloudflare tunnel)");
            TunnelCopy.Content = SDRCrew.Web.Loc.T("Copia l'indirizzo", "Copy the address");
            ShowRemote();
            RemoteTunnel.Changed += OnTunnelChanged;
            Closed += (_, __) => RemoteTunnel.Changed -= OnTunnelChanged;
            AiTitle.Text = SDRCrew.Web.Loc.T("Intelligenza artificiale", "Artificial intelligence");
            AiCheckButton.Content = SDRCrew.Web.Loc.T("Cerca modelli aggiornati", "Check for updated models");
            AiInfo.Text = SDRCrew.Web.Loc.T("I modelli girano sul tuo PC, senza internet e senza mandare audio a nessuno. Quando ne esiste uno migliore (addestrato con gli esempi che gli utenti hanno consegnato) lo scarichi da qui, con il controllo SHA-256.",
                                            "The models run on your PC, offline, and no audio is sent to anyone. When a better one exists (trained with the examples users handed in) you download it from here, SHA-256 checked.");
            ShowAi();
            PerfTitle.Text = SDRCrew.Web.Loc.T("Prestazioni", "Performance");
            PerfCheck.Content = SDRCrew.Web.Loc.T("Grafica accelerata dalla scheda video (alleggerisce il processore)", "Graphics accelerated by the video card (lightens the processor)");
            PerfCheck.IsChecked = RenderModeSettings.WantsHardware;
            DiagButton.Content = SDRCrew.Web.Loc.T("Diagnostica: dati del mio PC e carico del programma…", "Diagnostics: my PC's data and the program's load…");
            PerfInfo.Text = SDRCrew.Web.Loc.T(
                "Di serie il programma disegna con il processore, che funziona su tutti i computer ma lo impegna molto. Attivando questa opzione lo spettro e la cascata passano alla scheda video: serve riavviare. Se dopo il riavvio le finestre restano bianche o nere, riapri il programma tenendo premuto Maiusc: parte in modalità sicura e puoi togliere la spunta.",
                "By default the program draws with the processor, which works on every computer but keeps it busy. With this option the spectrum and the waterfall go to the video card: restart to apply. If after the restart the windows stay blank, start the program again holding Shift: it starts in safe mode and you can clear the box.");
            StatsTitle.Text =SDRCrew.Web.Loc.T("Aiutaci a crescere", "Help us grow");
            StatsCheck.Content = SDRCrew.Web.Loc.T("Invia dati anonimi sull'uso del programma", "Send anonymous usage data");
            StatsDetail.Text = UsageStats.Description;
            StatsCheck.IsChecked = UsageStats.Enabled;
            SdrplayCheck.Content = SDRCrew.Web.Loc.T("Invia i log tecnici dei ricevitori (per correggere gli errori)", "Send the receivers' technical logs (to fix errors)");
            SdrplayDetail.Text = HardwareTelemetry.Description;
            SdrplayCheck.IsChecked = HardwareTelemetry.Enabled;
            AlphaTitle.Text = SDRCrew.Web.Loc.T("Versioni di prova (collaudatori)", "Test versions (testers)");
            AlphaCheck.Content = SDRCrew.Web.Loc.T("Ricevi anche gli aggiornamenti alfa", "Also receive alpha updates");
            AlphaDetail.Text = SDRCrew.Web.Loc.T("Le versioni alfa arrivano prima e hanno funzioni nuove non ancora verificate: possono avere difetti. Se le attivi riceverai anche quelle; togli la spunta per tornare alle sole versioni normali (l'aggiornamento successivo normale sostituirà l'alfa).",
                                                 "Alpha versions arrive first and carry new functions that are not verified yet: they can have defects. With this on you also receive them; untick it to go back to normal releases only (the next normal release replaces the alpha).");
            AlphaCheck.IsChecked = SDRCrew.Desktop.Infrastructure.UpdateService.AlphaChannel;
            AlphaKeyLabel.Text = SDRCrew.Web.Loc.T("Chiave collaudatore", "Tester key");
            AlphaKeyBox.Password = SDRCrew.Desktop.Infrastructure.AlphaBuildKey.Encoded.Length > 0 ? "" : SDRCrew.Desktop.Infrastructure.UpdateService.AlphaKey;   // an alpha installer already carries its key
            AlphaKeyHint.Text = SDRCrew.Web.Loc.T("Se hai installato un'alfa ricevuta da me la chiave è già dentro e non devi inserire nulla. Altrimenti te la dà chi cura le versioni alfa.", "If you installed an alpha I sent you, the key is already inside and you need not enter anything. Otherwise it is given to you by whoever runs the alpha versions.");
        }

        private void ShowRemote()
        {
            var on = RemoteListen.Enabled;
            RemoteCheck.IsChecked = on;
            RemoteSilenceCheck.IsChecked = RemoteListen.SilencePc;
            RemoteSilenceCheck.IsEnabled = on;
            TunnelCheck.IsChecked = RemoteListen.TunnelWanted;
            TunnelCheck.IsEnabled = on;
            TunnelCopy.Visibility = Visibility.Collapsed;
            if (!on) { RemoteInfo.Text = SDRCrew.Web.Loc.T("Spento. Attivalo per ascoltare dal telefono, sulla stessa Wi-Fi o, con il tunnel, da ovunque.", "Off. Turn it on to listen from your phone, on the same Wi-Fi or, with the tunnel, from anywhere."); return; }
            var addr = string.Join("\n", RemoteListen.Addresses());
            var text = SDRCrew.Web.Loc.T("Apri sul telefono (stessa Wi-Fi):\n", "Open on your phone (same Wi-Fi):\n") + addr + "\n" +
                SDRCrew.Web.Loc.T("Codice di accesso: ", "Access code: ") + RemoteListen.Code +
                (RemoteListen.IsRunning ? "" : "\n" + SDRCrew.Web.Loc.T("Non si avvia: la porta potrebbe essere occupata.", "Could not start: the port may be in use."));
            if (RemoteListen.TunnelWanted)
            {
                text += "\n\n" + (RemoteTunnel.Url.Length > 0
                    ? SDRCrew.Web.Loc.T("Da ovunque, con internet:\n", "From anywhere, over the internet:\n") + RemoteTunnel.Url + "\n" +
                      SDRCrew.Web.Loc.T("L'indirizzo cambia ogni volta che il programma (o il tunnel) riparte: copialo sul telefono e usa lo stesso codice. Il traffico passa dalla rete di Cloudflare.",
                                        "The address changes whenever the program (or the tunnel) restarts: copy it to your phone and use the same code. The traffic goes through Cloudflare's network.")
                    : (RemoteTunnel.Status.Length > 0 ? RemoteTunnel.Status : SDRCrew.Web.Loc.T("Preparo il tunnel…", "Preparing the tunnel…")));
                TunnelCopy.Visibility = RemoteTunnel.Url.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            RemoteInfo.Text = text;
        }

        private void OnTunnelChanged() => Dispatcher.BeginInvoke(new System.Action(ShowRemote));

        private async void Tunnel_Click(object sender, RoutedEventArgs e)
        {
            var on = TunnelCheck.IsChecked == true;
            if (on)
            {
                var needsDownload = !RemoteTunnel.Installed;
                var q = SDRCrew.Web.Loc.T(
                    "Il tunnel rende la pagina raggiungibile da internet, anche da fuori casa, senza aprire porte sul router. Usa il servizio gratuito di Cloudflare: il traffico (audio e comandi) passa dalla loro rete, e chi conosce l'indirizzo ha comunque bisogno del codice di accesso.\n\n" +
                    (needsDownload ? "Serve scaricare il programma cloudflared (circa 55 MB) dal sito ufficiale di Cloudflare; ne controllo l'impronta SHA-256.\n\n" : "") + "Vuoi attivarlo?",
                    "The tunnel makes the page reachable from the internet, also away from home, without opening router ports. It uses Cloudflare's free service: the traffic (audio and commands) passes through their network, and anyone who knows the address still needs the access code.\n\n" +
                    (needsDownload ? "It needs the cloudflared program (about 55 MB) from Cloudflare's official site; I check its SHA-256.\n\n" : "") + "Turn it on?");
                if (SDRCrew.Desktop.Controls.AppMessageBox.Show(this, q, SDRCrew.Web.Loc.T("Da fuori casa", "From outside home"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                { TunnelCheck.IsChecked = false; return; }
            }
            await RemoteListen.SetTunnelAsync(on);
            ShowRemote();
        }

        private void TunnelCopy_Click(object sender, RoutedEventArgs e)
        {
            try { Clipboard.SetText(RemoteTunnel.Url); TunnelCopy.Content = SDRCrew.Web.Loc.T("Copiato", "Copied"); } catch { }
        }

        private async void Remote_Click(object sender, RoutedEventArgs e)
        {
            await RemoteListen.SetEnabledAsync(RemoteCheck.IsChecked == true);
            ShowRemote();
        }

        private void RemoteSilence_Click(object sender, RoutedEventArgs e) => RemoteListen.SilencePc = RemoteSilenceCheck.IsChecked == true;

        private void ShowAi() =>
            AiList.Text = string.Join("\n", SDRCrew.Web.Services.Neural.ModelHub.Describe()
                .Select(m => "• " + SDRCrew.Web.Loc.T(m.TitleIt, m.TitleEn) + " — " + SDRCrew.Web.Loc.T(m.RoleIt, m.RoleEn) + "  [" + m.Status + "]"));

        private async void AiCheck_Click(object sender, RoutedEventArgs e)
        {
            AiCheckButton.IsEnabled = false;
            try
            {
                var ups = await SDRCrew.Web.Services.Neural.ModelHub.CheckAsync(throwOnError: false);
                if (ups.Count == 0) { AiInfo.Text = SDRCrew.Web.Loc.T("Nessun modello più recente disponibile.", "No newer model available."); return; }
                foreach (var u in ups)
                {
                    AiInfo.Text = SDRCrew.Web.Loc.T($"Scarico «{u.Id}» v{u.Version}…", $"Downloading \"{u.Id}\" v{u.Version}…");
                    await SDRCrew.Web.Services.Neural.ModelHub.InstallAsync(u);
                }
                SDRCrew.Web.Services.SigId.SignalClassifier.Reload();
                AiInfo.Text = SDRCrew.Web.Loc.T("Modelli aggiornati. Il riconoscimento dei segnali li usa subito; il CW neurale al prossimo avvio.", "Models updated. Signal recognition uses them at once; the neural CW at the next start.");
                ShowAi();
            }
            catch (System.Exception ex) { AiInfo.Text = ex.Message; }
            finally { AiCheckButton.IsEnabled = true; }
        }

        private void Diag_Click(object sender, RoutedEventArgs e) => new DiagnosticsWindow { Owner = this }.Show();

        private void Perf_Click(object sender, RoutedEventArgs e)
        {
            RenderModeSettings.WantsHardware = PerfCheck.IsChecked == true;
            RestartNote.Visibility = Visibility.Visible;
        }

        private void Sdrplay_Click(object sender, RoutedEventArgs e) => HardwareTelemetry.Enabled = SdrplayCheck.IsChecked == true;
        private void Stats_Click(object sender, RoutedEventArgs e) => UsageStats.Enabled = StatsCheck.IsChecked == true;
        private void AlphaKey_Changed(object sender, RoutedEventArgs e) => SDRCrew.Desktop.Infrastructure.UpdateService.AlphaKey = AlphaKeyBox.Password;
        private void Alpha_Click(object sender, RoutedEventArgs e) => SDRCrew.Desktop.Infrastructure.UpdateService.AlphaChannel = AlphaCheck.IsChecked == true;

        private void HighlightTheme()
        {
            var current = ThemeSettings.Load();
            var accent = (Brush)FindResource("AccentBrush");
            foreach (var (button, key) in new[] { (ThemeDarkButton, "dark"), (ThemeLightButton, "light"), (ThemeSystemButton, "system") })
            {
                button.BorderBrush = current == key ? accent : (Brush)FindResource("BorderBrush2");
                button.BorderThickness = current == key ? new Thickness(2) : new Thickness(1);
            }
        }

        private void ThemeDark_Click(object sender, RoutedEventArgs e) => ChooseTheme("dark");
        private void ThemeLight_Click(object sender, RoutedEventArgs e) => ChooseTheme("light");
        private void ThemeSystem_Click(object sender, RoutedEventArgs e) => ChooseTheme("system");

        // applied at once: no restart (see ThemeSettings)
        private void ChooseTheme(string theme)
        {
            ThemeSettings.Save(theme);
            ThemeSettings.Apply(theme);
            HighlightTheme();
            HighlightCurrent();
        }

        private readonly System.Collections.Generic.Dictionary<string, System.Windows.Controls.Button> _langButtons = new();

        // One button per language of AppLanguages.All; built once, then only the border is updated.
        private void HighlightCurrent()
        {
            if (_langButtons.Count == 0)
            {
                foreach (var lang in AppLanguages.All)
                {
                    var code = lang.Code;
                    var button = new System.Windows.Controls.Button
                    {
                        Style = (Style)FindResource("GhostButton"),
                        Padding = new Thickness(20, 14, 20, 14),
                        Margin = new Thickness(0, 0, 12, 10),
                        MinWidth = 140,
                        Content = new System.Windows.Controls.StackPanel
                        {
                            HorizontalAlignment = HorizontalAlignment.Center,
                            Children =
                            {
                                new System.Windows.Controls.Viewbox { Width = 36, Height = 24, Margin = new Thickness(0, 0, 0, 6), Child = AppLanguages.Flag(code) },
                                new System.Windows.Controls.TextBlock { Text = lang.NativeName, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center },
                            },
                        },
                    };
                    button.Click += (_, _) => Choose(code);
                    _langButtons[code] = button;
                    LangPanel.Children.Add(button);
                }
            }
            var current = LanguageSettings.Load();
            var accent = (Brush)FindResource("AccentBrush");
            foreach (var (code, button) in _langButtons)
            {
                button.BorderBrush = code == current ? accent : (Brush)FindResource("BorderBrush2");
                button.BorderThickness = code == current ? new Thickness(2) : new Thickness(1);
            }
        }

        private void Choose(string language)
        {
            if (language == LanguageSettings.Load()) return;
            LanguageSettings.Save(language);
            HighlightCurrent();
            RestartNote.Visibility = Visibility.Visible;
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
    }
}
