using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SDRCrew.Web;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Satellite;

namespace SDRCrew.Desktop.Views.Satellite
{
    // Antenna pointing for any satellite of the catalogue: where to aim from your locator (fixed for geostationary ones, updated every second for
    // the others), and a live signal meter with a tone whose pitch rises with the signal, to be followed by ear while turning the antenna.
    public sealed class PointingWindow : Window
    {
        private readonly SatelliteEngine _engine;
        private readonly ComboBox _sat;
        private readonly TextBox _position, _longitude, _frequency;
        private readonly TextBlock _longitudeLabel, _direction, _note, _level, _status;
        private readonly ProgressBar _meter;
        private readonly CheckBox _tone;
        private readonly Button _start;
        private readonly DispatcherTimer _timer;
        private CancellationTokenSource? _listening;
        private double _best;
        private WaveOutEvent? _out;
        private SignalGenerator? _generator;

        public PointingWindow(SatelliteEngine engine, string myPosition, SatTarget? target = null)
        {
            _engine = engine;
            Title = Loc.T("Puntamento antenna", "Antenna pointing");
            Width = 640; SizeToContent = SizeToContent.Height; MinWidth = 520;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            if (Application.Current.MainWindow is { IsLoaded: true } mw) Owner = mw;
            SetResourceReference(BackgroundProperty, "BgBrush");
            SetResourceReference(ForegroundProperty, "TextBrush");
            FontFamily = new FontFamily("Segoe UI"); FontSize = 14;

            var root = new StackPanel { Margin = new Thickness(18) };
            TextBlock Text(string text, double size = 14, bool wrap = true) =>
                new() { Text = text, FontSize = size, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, Margin = new Thickness(0, 0, 0, 6) };
            void Add(UIElement e) => root.Children.Add(e);

            Add(Text(Loc.T("Satellite", "Satellite"), 12));
            _sat = new ComboBox { ItemsSource = SatCatalog.Targets.Where(t => !t.Archive).ToList(), DisplayMemberPath = nameof(SatTarget.Name), Margin = new Thickness(0, 0, 0, 10) };
            Add(_sat);
            Add(Text(Loc.T("La tua posizione (locatore o latitudine, longitudine)", "Your position (locator or latitude, longitude)"), 12));
            _position = new TextBox { Text = myPosition, Margin = new Thickness(0, 0, 0, 10) };
            Add(_position);
            _longitudeLabel = Text(Loc.T("Longitudine del satellite in gradi (Est positiva, Ovest negativa)", "Satellite longitude in degrees (East positive, West negative)"), 12);
            _longitude = new TextBox { Text = "25", Margin = new Thickness(0, 0, 0, 10) };
            Add(_longitudeLabel); Add(_longitude);
            Add(Text(Loc.T("Frequenza da ascoltare (MHz)", "Frequency to listen to (MHz)"), 12));
            _frequency = new TextBox { Margin = new Thickness(0, 0, 0, 12) };
            Add(_frequency);

            _direction = Text("", 26); _note = Text("", 12);
            Add(_direction); Add(_note);

            _meter = new ProgressBar { Minimum = 0, Maximum = 40, Height = 22, Margin = new Thickness(0, 8, 0, 6) };
            _level = Text("", 20);
            Add(_meter); Add(_level);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 8) };
            _start = new Button { Content = Loc.T("Ascolta il segnale", "Listen to the signal"), Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(0, 0, 8, 0) };
            if (Application.Current.TryFindResource("PrimaryButton") is Style ps) _start.Style = ps;
            var reset = new Button { Content = Loc.T("Azzera il massimo", "Reset the maximum"), Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 12, 0) };
            _tone = new CheckBox { Content = Loc.T("Tono (più acuto = più segnale)", "Tone (higher = more signal)"), IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
            _tone.SetResourceReference(ForegroundProperty, "TextBrush");
            buttons.Children.Add(_start); buttons.Children.Add(reset); buttons.Children.Add(_tone);
            Add(buttons);
            _status = Text("", 12);
            Add(_status);
            Add(Text(Loc.T("L'azimut è riferito al nord geografico (la bussola segna il nord magnetico). Il numero è relativo: serve a confrontare una posizione con l'altra. Un'antenna con amplificatore va alimentata: questa finestra non accende il bias-T.",
                           "Azimuth is from true north (a compass shows magnetic north). The figure is relative: it compares one position with another. An antenna with an amplifier needs power: this window does not switch a bias-T on."), 12));
            Content = root;

            _sat.SelectionChanged += (_, __) => { Stop(); SatChanged(); };
            _position.TextChanged += (_, __) => Aim();
            _longitude.TextChanged += (_, __) => Aim();
            _start.Click += (_, __) => { if (_listening == null) Start(); else Stop(); };
            reset.Click += (_, __) => _best = 0;
            _tone.Unchecked += (_, __) => _out?.Stop();
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (_, __) => Aim();
            _timer.Start();
            Closed += (_, __) => { _timer.Stop(); Stop(); _out?.Dispose(); };

            _sat.SelectedItem = target ?? SatCatalog.Targets.FirstOrDefault(t => t.Name == "INMARSAT STD-C");
        }

        private SatTarget? Target => _sat.SelectedItem as SatTarget;

        // geostationary entries without a catalogue number (Inmarsat) have no orbit to compute: the longitude is typed in
        private static bool ByLongitude(SatTarget t) => t.IsGeo && t.Norad == 0;

        private void SatChanged()
        {
            if (Target is not { } t) return;
            _frequency.Text = _engine.FrequencyOf(t).ToString("0.####", CultureInfo.InvariantCulture);
            _longitudeLabel.Visibility = _longitude.Visibility = ByLongitude(t) ? Visibility.Visible : Visibility.Collapsed;
            _best = 0; _level.Text = ""; _meter.Value = 0;
            Aim();
        }

        private void Aim()
        {
            if (Target is not { } t) return;
            _note.Text = "";
            if (!MaidenheadLocator.TryParse(_position.Text, out var lat, out var lon)) { _direction.Text = Loc.T("Scrivi la tua posizione", "Type your position"); return; }
            double az, el;
            if (ByLongitude(t))
            {
                if (!double.TryParse(_longitude.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var sl) || Math.Abs(sl) > 180) { _direction.Text = Loc.T("Longitudine non valida", "Invalid longitude"); return; }
                (el, az) = MilsatSatellites.Look(sl, lat, lon);
                _note.Text = Loc.T("Controlla quale satellite copre la tua zona e correggi la longitudine se serve (25° Est: Europa).", "Check which satellite covers your area and correct the longitude if needed (25° East: Europe).");
            }
            else
            {
                var p = _engine.GetPosition(t, lat, lon, DateTime.UtcNow, _engine.FrequencyOf(t));
                if (p == null) { _direction.Text = Loc.T("Orbita non disponibile: aggiorna i dati orbitali", "Orbit not available: update the orbital data"); return; }
                (az, el) = (p.AzimuthDeg, p.ElevationDeg);
                if (!t.IsGeo) _note.Text = Loc.T("Satellite in movimento: i valori cambiano di continuo.", "Moving satellite: the figures change all the time.");
            }
            _direction.Text = $"{Loc.T("Azimut", "Azimuth")} {az:0}° ({AntennaPointing.CompassPoint(az)})  ·  {Loc.T("Elevazione", "Elevation")} {el:0}°";
            if (el <= 0) _note.Text = Loc.T("Ora è sotto l'orizzonte: non si può ricevere.", "It is below the horizon now: it cannot be received.");
        }

        private async void Start()
        {
            if (Target is not { } t) return;
            if (!double.TryParse(_frequency.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var mhz) || mhz <= 0) { _status.Text = Loc.T("Frequenza non valida.", "Invalid frequency."); return; }
            var cts = _listening = new CancellationTokenSource();
            _best = 0;
            _start.Content = Loc.T("Ferma", "Stop");
            _status.Text = Loc.T("Ascolto…", "Listening…");
            try
            {
                var progress = new Progress<SignalReading>(r => { if (_listening == cts) Show(r); });
                await _engine.MonitorSignalAsync(t.Name, mhz, progress, cts.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _status.Text = Loc.T("Ascolto non riuscito: ", "Listening failed: ") + ex.Message; }
            finally { if (_listening == cts) Stop(); }
        }

        private void Stop()
        {
            var cts = _listening; _listening = null;
            cts?.Cancel();
            _out?.Stop();
            _start.Content = Loc.T("Ascolta il segnale", "Listen to the signal");
            if (_status.Text == Loc.T("Ascolto…", "Listening…")) _status.Text = "";
        }

        private void Show(SignalReading r)
        {
            _best = Math.Max(_best, r.Db);
            _meter.Value = Math.Clamp(r.Db, 0, 40);
            _level.Text = $"{r.Db:0.0} dB   ({Loc.T("massimo", "maximum")} {_best:0.0})   {r.OffsetHz / 1000:+0.0;-0.0;0.0} kHz";
            if (_tone.IsChecked != true) return;
            try
            {
                if (_out == null)
                {
                    _generator = new SignalGenerator(44100, 1) { Gain = 0.15, Type = SignalGeneratorType.Sin };
                    _out = new WaveOutEvent();
                    _out.Init(_generator);
                }
                _generator!.Frequency = 250 + Math.Clamp(r.Db, 0, 40) * 40;
                if (_out.PlaybackState != PlaybackState.Playing) _out.Play();
            }
            catch (Exception ex) { _tone.IsChecked = false; _status.Text = Loc.T("Tono non disponibile: ", "Tone not available: ") + ex.Message; }
        }
    }
}
