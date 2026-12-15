using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using SDRCrew.Desktop.Controls;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Services.Sonde;

namespace SDRCrew.Desktop.Views.Sonde
{
    /// <summary>The labels of the sonde tab's newer parts (finder, charts, files, SondeHub upload, rotator, schedule), Italian or English with the app language.</summary>
    public sealed class SondeTexts
    {
        public string Graphs => Loc.T("Grafici della sonda selezionata", "Charts of the selected sonde");
        public string Finder => Loc.T("Dove si trova", "Where it is");
        public string ExportKml => Loc.T("KML", "KML");
        public string ExportGpx => Loc.T("GPX", "GPX");
        public string ExportCsv => Loc.T("CSV", "CSV");
        public string ExportTip => Loc.T("Salva la traccia della sonda selezionata in un file", "Saves the track of the selected sonde to a file");
        public string FilesTitle => Loc.T("SEGNALE GREZZO E FILE", "RAW SIGNAL AND FILES");
        public string SaveRaw => Loc.T("Salva il segnale grezzo di ogni sonda ricevuta", "Save the raw signal of every sonde received");
        public string SaveRawTip => Loc.T("Tiene il segnale (circa 1,4 GB all'ora) in modo da poterlo decodificare di nuovo più tardi con «Apri registrazione». In ricerca automatica si tengono solo i segnali che hanno dato pacchetti.", "Keeps the signal (about 1.4 GB per hour) so it can be decoded again later with \"Open recording\". In the automatic search only the signals that gave packets are kept.");
        public string OpenRecording => Loc.T("Apri registrazione…", "Open recording…");
        public string OpenFolder => Loc.T("Cartella delle registrazioni", "Recordings folder");
        public string UploadTitle => Loc.T("INVIO A SONDEHUB", "UPLOAD TO SONDEHUB");
        public string Upload => Loc.T("Invia a SondeHub le sonde che ricevo", "Send the sondes I receive to SondeHub");
        public string UploadHint => Loc.T("Manda a sondehub.org, con il tuo nominativo, i pacchetti che decodifichi (sonda, posizione, quota, velocità, temperatura, antenna). Resta spento finché non lo attivi.", "Sends to sondehub.org, with your callsign, the packets you decode (sonde, position, height, speed, temperature, antenna). It stays off until you turn it on.");
        public string Callsign => Loc.T("Nominativo", "Callsign");
        public string Antenna => Loc.T("Antenna (facoltativo)", "Antenna (optional)");
        public string OutputsTitle => Loc.T("ROTORE, NMEA, GPS E PROGRAMMA", "ROTATOR, NMEA, GPS AND SCHEDULE");
        public string Rotator => Loc.T("Punta il rotore sulla sonda selezionata (rotctld)", "Point the rotator at the selected sonde (rotctld)");
        public string Host => Loc.T("Indirizzo", "Address");
        public string Port => Loc.T("Porta", "Port");
        public string Nmea => Loc.T("Invia la posizione della sonda come GPS (NMEA su UDP)", "Send the sonde's position like a GPS (NMEA over UDP)");
        public string Schedule => Loc.T("Ascolta da solo agli orari di lancio (00 e 12 UTC)", "Listen by itself at launch times (00 and 12 UTC)");
        public string GpsTitle => Loc.T("GPS esterno (la tua posizione)", "External GPS (your position)");
        public string GpsHint => Loc.T("Con un GPS la posizione di casa è la tua, anche in movimento: distanza e direzione dalla sonda si aggiornano, e la freccia si orienta rispetto alla tua marcia (in alto = davanti a te, sopra i 5 km/h). Porta seriale di un GPS USB, oppure NMEA via UDP (app del telefono che condivide il GPS).", "With a GPS the home position is yours, even on the move: distance and bearing to the sonde follow you, and the arrow turns relative to your direction of travel (up = ahead of you, above 5 km/h). Serial port of a USB GPS, or NMEA over UDP (a phone app that shares the GPS).");
        public string GpsPort => Loc.T("Porta (COM)", "Port (COM)");
        public string GpsBaud => Loc.T("Baud", "Baud");
        public string ScheduleTip => Loc.T("Da mezz'ora prima a due ore e mezza dopo le 00 e le 12 UTC. Non parte se il dongle è occupato da un'altra scheda, e se fermi tu l'ascolto non riparte per tre ore.", "From half an hour before to two and a half hours after 00 and 12 UTC. It does not start if the dongle is busy with another tab, and if you stop it yourself it does not restart for three hours.");
    }

    public sealed record SondeGraphChoice(string Label, SondeGraphMode Mode);
    public sealed record GpsModeChoice(string Label, int Mode);

    public partial class SondeViewModel
    {
        private bool _graphDirty;
        private int _graphVersion;
        private SondeGraphChoice? _graphChoice;
        private DateTime _scheduleSuppressUntil = DateTime.MinValue, _scheduleRetryAt = DateTime.MinValue;
        private bool _startedBySchedule;
        private string _uploadStatus = "", _rotatorStatus = "";

        public SondeTexts Txt { get; } = new();

        public IReadOnlyList<SondeGraphChoice> GraphChoices { get; } = new[]
        {
            new SondeGraphChoice(Loc.T("Quota nel tempo", "Height over time"), SondeGraphMode.AltitudeTime),
            new SondeGraphChoice(Loc.T("Temperatura", "Temperature"), SondeGraphMode.Temperature),
            new SondeGraphChoice(Loc.T("Umidità", "Humidity"), SondeGraphMode.Humidity),
            new SondeGraphChoice(Loc.T("Vento", "Wind"), SondeGraphMode.Wind),
            new SondeGraphChoice(Loc.T("Salita", "Climb rate"), SondeGraphMode.Climb),
            new SondeGraphChoice("Skew-T", SondeGraphMode.SkewT),
        };
        public SondeGraphChoice? SelectedGraph { get => _graphChoice ??= GraphChoices[0]; set { if (Set(ref _graphChoice, value)) { OnPropertyChanged(nameof(GraphMode)); GraphVersion++; } } }
        public SondeGraphMode GraphMode => SelectedGraph?.Mode ?? SondeGraphMode.AltitudeTime;
        public int GraphVersion { get => _graphVersion; private set => Set(ref _graphVersion, value); }
        public IReadOnlyList<SondeFrame>? SelectedFrames => _selected?.History;

        public double? SelectedBearing => _selected?.Finder?.BearingDeg;
        public bool HasBearing => SelectedBearing.HasValue;
        private string RelativeText()
        {
            if (_gpsCourse is not double c || SelectedBearing is not double b) return "";
            var rel = ((b - c) % 360 + 360) % 360;
            if (rel < 10 || rel > 350) return Loc.T("\ndritto davanti a te", "\nstraight ahead");
            return rel <= 180 ? Loc.T($"\na destra di {rel:0}° rispetto alla marcia", $"\n{rel:0}° to your right") : Loc.T($"\na sinistra di {360 - rel:0}° rispetto alla marcia", $"\n{360 - rel:0}° to your left");
        }

        public string SelectedFinderText
        {
            get
            {
                if (_selected?.Finder is not { } f) return "";
                var inv = CultureInfo.InvariantCulture;
                return FinderLine(f, inv) + RelativeText();
            }
        }

        private static string FinderLine(SondeFinderResult f, CultureInfo inv)
        {
            {
                return Loc.T($"{f.DistanceKm.ToString("0.0", inv)} km · {f.BearingDeg.ToString("0", inv)}° {SDRCrew.Desktop.Views.Satellite.SatPassItem.Compass(f.BearingDeg)}\nelevazione {f.ElevationDeg.ToString("0.0", inv)}° · obliqua {f.SlantKm.ToString("0.0", inv)} km",
                             $"{f.DistanceKm.ToString("0.0", inv)} km · {f.BearingDeg.ToString("0", inv)}° {SDRCrew.Desktop.Views.Satellite.SatPassItem.Compass(f.BearingDeg)}\nelevation {f.ElevationDeg.ToString("0.0", inv)}° · slant {f.SlantKm.ToString("0.0", inv)} km");
            }
        }

        public ICommand ExportCommand { get; private set; } = null!;
        public ICommand OpenRecordingCommand { get; private set; } = null!;
        public ICommand OpenRecordingsFolderCommand { get; private set; } = null!;

        // ----- external GPS -----
        private readonly GpsFeed _gps = new();
        private DateTime _gpsFixAt = DateTime.MinValue, _gpsLastApplied = DateTime.MinValue;
        private double? _gpsCourse;
        private string _gpsStatus = "";

        public IReadOnlyList<GpsModeChoice> GpsModes { get; } = new[]
        {
            new GpsModeChoice(Loc.T("Spento (uso il locator)", "Off (use the locator)"), GpsFeed.Off),
            new GpsModeChoice(Loc.T("Porta seriale (GPS USB)", "Serial port (USB GPS)"), GpsFeed.Serial),
            new GpsModeChoice(Loc.T("NMEA via UDP", "NMEA over UDP"), GpsFeed.Udp),
        };
        public GpsModeChoice SelectedGpsMode
        {
            get => GpsModes.FirstOrDefault(m => m.Mode == _settings.GpsMode) ?? GpsModes[0];
            set { if (value == null || _settings.GpsMode == value.Mode) return; _settings.GpsMode = value.Mode; OnPropertyChanged(); OnPropertyChanged(nameof(IsGpsSerial)); OnPropertyChanged(nameof(IsGpsUdp)); Save(); RestartGps(); }
        }
        public bool IsGpsSerial => _settings.GpsMode == GpsFeed.Serial;
        public bool IsGpsUdp => _settings.GpsMode == GpsFeed.Udp;
        public string GpsPortName { get => _settings.GpsPort; set { if (_settings.GpsPort == value) return; _settings.GpsPort = (value ?? "").Trim(); OnPropertyChanged(); Save(); RestartGps(); } }
        public string GpsBaudText { get => _settings.GpsBaud.ToString(CultureInfo.InvariantCulture); set { if (int.TryParse(value, out var b) && b >= 1200 && b <= 921600) { _settings.GpsBaud = b; OnPropertyChanged(); Save(); RestartGps(); } } }
        public string GpsUdpPortText { get => _settings.GpsUdpPort.ToString(CultureInfo.InvariantCulture); set { if (int.TryParse(value, out var p) && p is > 0 and < 65536) { _settings.GpsUdpPort = p; OnPropertyChanged(); Save(); RestartGps(); } } }
        public string GpsStatus { get => _gpsStatus; private set { if (Set(ref _gpsStatus, value)) OnPropertyChanged(nameof(HasGpsStatus)); } }
        public bool HasGpsStatus => _gpsStatus.Length > 0;

        private void RestartGps()
        {
            if (_settings.GpsMode == GpsFeed.Off) _gpsFixAt = DateTime.MinValue;
            _gps.Start(_settings.GpsMode, _settings.GpsPort, _settings.GpsBaud, _settings.GpsUdpPort);
            if (_settings.GpsMode == GpsFeed.Off) { _gpsCourse = null; LoadHome(); NotifyFinder(); }
        }

        private void OnGpsFix(GpsFix fix)
        {
            // one update a second is plenty (the map and the finder redraw)
            if ((DateTime.UtcNow - _gpsLastApplied).TotalMilliseconds < 1000) return;
            _gpsLastApplied = DateTime.UtcNow;
            _dispatcher.BeginInvoke(() =>
            {
                _gpsFixAt = fix.AtUtc;
                _homeLat = fix.Lat; _homeLon = fix.Lon;
                SondeItem.Home = (fix.Lat, fix.Lon);
                if (fix.AltM is double a) SondeItem.HomeAlt = a;
                _gpsCourse = fix.SpeedKmh is double sp && sp >= 5 && fix.CourseDeg is double c ? c : null;
                OnPropertyChanged(nameof(ReceiverLat)); OnPropertyChanged(nameof(ReceiverLon));
                NotifyFinder();
                PlotVersion++;
            });
        }

        private void NotifyFinder()
        {
            OnPropertyChanged(nameof(SelectedBearing)); OnPropertyChanged(nameof(ArrowBearing)); OnPropertyChanged(nameof(HasBearing)); OnPropertyChanged(nameof(SelectedFinderText));
        }

        /// <summary>The direction to the selected sonde for the arrow: from north, or (with a GPS that is moving) relative to the direction of travel.</summary>
        public double? ArrowBearing => SelectedBearing is double b ? (_gpsCourse is double c ? ((b - c) % 360 + 360) % 360 : b) : null;

        private void InitExtras()
        {
            _gps.FixReceived += OnGpsFix;
            _gps.StatusChanged += () => _dispatcher.BeginInvoke(() => GpsStatus = _gps.Status);
            RestartGps();
            ExportCommand = new RelayCommand(p => Export(p as string ?? "kml"), _ => _selected != null);
            OpenRecordingCommand = new RelayCommand(() => _ = OpenRecordingAsync());
            OpenRecordingsFolderCommand = new RelayCommand(() =>
            {
                try { Directory.CreateDirectory(SondeEngine.RawDir); System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(SondeEngine.RawDir) { UseShellExecute = true }); } catch { }
            });
            _engine.Uploader.StatusChanged += () => _dispatcher.BeginInvoke(() => { UploadStatus = _engine.Uploader.Status; });
            _engine.Outputs.StatusChanged += () => _dispatcher.BeginInvoke(() => { RotatorStatus = _engine.Outputs.RotatorStatus; });
            var schedule = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Background, (_, __) => ScheduleTick(), _dispatcher);
            schedule.Start();
        }

        private void OnSelectedChangedExtras()
        {
            OnPropertyChanged(nameof(SelectedFrames)); NotifyFinder();
            GraphVersion++;
            if (_selected != null) PublishSelected(_selected);
        }

        private void PublishSelected(SondeItem item)
        {
            if (item.Last is { } f) _engine.Outputs.Publish(f, _homeLat is double la && _homeLon is double lo ? (la, lo, SondeItem.HomeAlt) : null);
            OnPropertyChanged(nameof(SelectedFinderText));
        }

        // ----- files -----
        private void Export(string kind)
        {
            if (_selected == null) return;
            var item = _selected; var frames = item.History.ToList();
            var ext = kind.ToLowerInvariant();
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                FileName = $"{item.Id}_{DateTime.UtcNow:yyyyMMdd}.{ext}",
                Filter = ext == "kml" ? "Google Earth (*.kml)|*.kml" : ext == "gpx" ? "GPX (*.gpx)|*.gpx" : "CSV (*.csv)|*.csv",
            };
            if (dlg.ShowDialog() != true) return;
            try
            {
                var text = ext switch { "kml" => SondeExport.ToKml(item.Id, item.Type, frames), "gpx" => SondeExport.ToGpx(item.Id, item.Type, frames), _ => SondeExport.ToCsv(frames) };
                File.WriteAllText(dlg.FileName, text, new System.Text.UTF8Encoding(false));
            }
            catch (Exception ex) { Notify(ex.Message, MessageBoxImage.Warning); }
        }

        private async System.Threading.Tasks.Task OpenRecordingAsync()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = Loc.T("Registrazioni radiosonde (*.iq16)|*.iq16|Tutti i file|*.*", "Radiosonde recordings (*.iq16)|*.iq16|All files|*.*"),
                InitialDirectory = Directory.Exists(SondeEngine.RawDir) ? SondeEngine.RawDir : null,
            };
            if (dlg.ShowDialog() != true) return;
            try
            {
                if (_engine.IsRunning) _manager.StopSonde();
                await _engine.StartFromFileAsync(dlg.FileName);
            }
            catch (Exception ex) { Notify(ex.Message, MessageBoxImage.Warning); }
            OnStatusChanged();
        }

        public bool SaveRaw
        {
            get => _settings.SaveRaw;
            set { if (_settings.SaveRaw == value) return; _settings.SaveRaw = value; OnPropertyChanged(); Save(); }
        }

        // ----- SondeHub upload -----
        public bool UploadToSondeHub
        {
            get => _settings.UploadToSondeHub;
            set
            {
                if (_settings.UploadToSondeHub == value) return;
                if (value)
                {
                    if (!SondeHubUploader.ValidCallsign(_settings.UploadCallsign)) { Notify(Loc.T("Scrivi prima il tuo nominativo.", "Enter your callsign first."), MessageBoxImage.Information); OnPropertyChanged(); return; }
                    var ok = AppMessageBox.Show(Application.Current?.MainWindow, Loc.T(
                        $"Da ora i pacchetti delle sonde che decodifichi (sonda, posizione, quota, velocità, temperatura) vengono inviati a sondehub.org come «{_settings.UploadCallsign!.Trim()}» e diventano pubblici sulla mappa di SondeHub, con licenza CC BY-SA.\n\nVuoi attivarlo?",
                        $"From now on the packets of the sondes you decode (sonde, position, height, speed, temperature) are sent to sondehub.org as \"{_settings.UploadCallsign!.Trim()}\" and become public on the SondeHub map, under a CC BY-SA licence.\n\nDo you want to turn it on?"),
                        "SondeHub", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
                    if (!ok) { OnPropertyChanged(); return; }
                }
                _settings.UploadToSondeHub = value; OnPropertyChanged(); Save();
            }
        }
        public string UploadCallsign
        {
            get => _settings.UploadCallsign ?? "";
            set { var v = (value ?? "").Trim().ToUpperInvariant(); if (_settings.UploadCallsign == v) return; _settings.UploadCallsign = v; OnPropertyChanged(); Save(); }
        }
        public string UploadAntenna
        {
            get => _settings.UploadAntenna ?? "";
            set { if (_settings.UploadAntenna == value) return; _settings.UploadAntenna = value; OnPropertyChanged(); Save(); }
        }
        public string UploadStatus { get => _uploadStatus; private set { if (Set(ref _uploadStatus, value)) OnPropertyChanged(nameof(HasUploadStatus)); } }
        public bool HasUploadStatus => _uploadStatus.Length > 0;

        // ----- rotator, NMEA, schedule -----
        public bool RotatorEnabled { get => _settings.RotatorEnabled; set { if (_settings.RotatorEnabled == value) return; _settings.RotatorEnabled = value; OnPropertyChanged(); Save(); } }
        public string RotatorHost { get => _settings.RotatorHost; set { if (_settings.RotatorHost == value) return; _settings.RotatorHost = value ?? "127.0.0.1"; OnPropertyChanged(); Save(); } }
        public string RotatorPortText { get => _settings.RotatorPort.ToString(CultureInfo.InvariantCulture); set { if (int.TryParse(value, out var p) && p is > 0 and < 65536) { _settings.RotatorPort = p; Save(); } OnPropertyChanged(); } }
        public string RotatorStatus { get => _rotatorStatus; private set { if (Set(ref _rotatorStatus, value)) OnPropertyChanged(nameof(HasRotatorStatus)); } }
        public bool HasRotatorStatus => _rotatorStatus.Length > 0;
        public bool NmeaEnabled { get => _settings.NmeaEnabled; set { if (_settings.NmeaEnabled == value) return; _settings.NmeaEnabled = value; OnPropertyChanged(); Save(); } }
        public string NmeaHost { get => _settings.NmeaHost; set { if (_settings.NmeaHost == value) return; _settings.NmeaHost = value ?? "127.0.0.1"; OnPropertyChanged(); Save(); } }
        public string NmeaPortText { get => _settings.NmeaPort.ToString(CultureInfo.InvariantCulture); set { if (int.TryParse(value, out var p) && p is > 0 and < 65536) { _settings.NmeaPort = p; Save(); } OnPropertyChanged(); } }
        public bool ScheduledListen { get => _settings.ScheduledListen; set { if (_settings.ScheduledListen == value) return; _settings.ScheduledListen = value; OnPropertyChanged(); Save(); } }

        /// <summary>Is this moment within half an hour before to two and a half hours after a launch time (00 or 12 UTC)?</summary>
        public static bool InLaunchWindow(DateTime utc)
        {
            var m = utc.Hour * 60 + utc.Minute;
            foreach (var h in new[] { 0, 12 })
            {
                var d = ((m - h * 60 + 720) % 1440 + 1440) % 1440 - 720;          // minutes from the launch hour, -720..719
                if (d >= -30 && d <= 150) return true;
            }
            return false;
        }

        private void ScheduleTick()
        {
            if (!_settings.ScheduledListen) return;
            var now = DateTime.UtcNow;
            var inWindow = InLaunchWindow(now);
            if (inWindow && !_engine.IsRunning && now >= _scheduleSuppressUntil && now >= _scheduleRetryAt) _ = StartScheduledAsync();
            else if (!inWindow && _engine.IsRunning && _startedBySchedule) { _startedBySchedule = false; _manager.StopSonde(); OnStatusChanged(); }
        }

        private async System.Threading.Tasks.Task StartScheduledAsync()
        {
            try { await _manager.StartSondeAsync(_selectedDevice?.Index ?? _settings.DeviceIndex); _startedBySchedule = true; }
            catch { _scheduleRetryAt = DateTime.UtcNow.AddMinutes(5); }         // the dongle is busy or missing: try again later, without any message
            OnStatusChanged();
        }
    }
}
