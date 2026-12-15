using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using SDRCrew.Desktop.Controls;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Meteor;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Views.Meteor
{
    public class PingItem
    {
        public PingItem(MeteorPing p) { P = p; }
        public MeteorPing P { get; }
        public string TimeText => P.TimeUtc.ToLocalTime().ToString("dd/MM HH:mm:ss", CultureInfo.InvariantCulture);
        public string DurationText => P.DurationSec.ToString("0.0", CultureInfo.InvariantCulture) + " s";
        public string StrengthText => P.PeakDb.ToString("0", CultureInfo.InvariantCulture) + " dB";
        public string OffsetText => P.OffsetHz.ToString("+0;-0;0", CultureInfo.InvariantCulture) + " Hz";
        public string TypeText => P.IsMeteor ? Loc.T("meteora", "meteor") : Loc.T("lungo (aereo?)", "long (aircraft?)");
    }

    public class MeteorViewModel : ObservableObject
    {
        private readonly ModuleManager _manager;
        private readonly MeteorEngine _engine;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly MeteorSettings _settings;
        private readonly DispatcherTimer _clock;

        private DeviceInfo? _selectedDevice;
        private string _frequencyText, _ppmText;
        private int _gainIndex;
        private int[] _hourly = new int[24];

        public event Action<float[]>? RowReady;

        public MeteorViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager; _engine = manager.Meteor; _enumerator = enumerator; _dispatcher = dispatcher;
            _settings = _engine.SettingsStore.Load();
            _frequencyText = _settings.FrequencyMHz.ToString("0.000", CultureInfo.InvariantCulture);
            _ppmText = _settings.PpmError.ToString(CultureInfo.InvariantCulture);
            _gainIndex = NearestGainIndex(_settings.GainTenthsDb);

            StartCommand = new RelayCommand(() => _ = StartAsync(), () => !_engine.IsRunning);
            StopCommand = new RelayCommand(() => _manager.StopMeteor(), () => _engine.IsRunning);
            ClearCommand = new RelayCommand(() =>
            {
                if (AppMessageBox.Show(Application.Current?.MainWindow, Loc.T("Cancellare l'elenco e il file degli echi registrati?", "Delete the list and the file of recorded echoes?"), "Meteor scatter", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                _engine.ClearLog(); Pings.Clear(); RefreshStats();
            });
            RefreshDevicesCommand = new RelayCommand(() => _ = LoadDevicesAsync());

            foreach (var p in _engine.Recent(40)) Pings.Add(new PingItem(p));
            _engine.PingAdded += p => _dispatcher.BeginInvoke(() => { Pings.Insert(0, new PingItem(p)); while (Pings.Count > 60) Pings.RemoveAt(Pings.Count - 1); RefreshStats(); });
            _engine.Row += r => _dispatcher.BeginInvoke(() => RowReady?.Invoke(r));
            _engine.StatusChanged += () => _dispatcher.BeginInvoke(OnStatusChanged);
            _clock = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, (_, __) => RefreshStats(), dispatcher);
            _clock.Start();
            RefreshStats();
            _ = LoadDevicesAsync();
        }

        public ObservableCollection<DeviceInfo> Devices { get; } = new();
        public ObservableCollection<PingItem> Pings { get; } = new();
        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand ClearCommand { get; }
        public ICommand RefreshDevicesCommand { get; }

        public bool IsLive => _engine.IsRunning;
        public string StatusLabel => _engine.IsRunning ? Res.Strings.Common_ReceptionActive : _engine.LastError != null ? string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, _engine.LastError) : Res.Strings.Common_NotStarted;

        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _settings.DeviceIndex = value.Index; Save(); } }
        }

        public string FrequencyText
        {
            get => _frequencyText;
            set
            {
                if (!Set(ref _frequencyText, value ?? "")) return;
                if (double.TryParse(_frequencyText.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && f is >= 30 and <= 1700)
                { _settings.FrequencyMHz = f; Save(); if (_engine.IsRunning) _engine.Retune(); }
            }
        }

        public double ThresholdDb
        {
            get => _settings.ThresholdDb;
            set { if (Math.Abs(_settings.ThresholdDb - value) > 0.01) { _settings.ThresholdDb = Math.Round(value); OnPropertyChanged(); OnPropertyChanged(nameof(ThresholdLabel)); Save(); } }
        }
        public string ThresholdLabel => _settings.ThresholdDb.ToString("0", CultureInfo.InvariantCulture) + " dB";

        // ---- recording (raw IQ and/or audio WAV, written while the receiver runs)
        public bool RecordIq
        {
            get => _settings.RecordIq;
            set { if (_settings.RecordIq != value) { _settings.RecordIq = value; OnPropertyChanged(); Save(); } }
        }
        public bool RecordAudio
        {
            get => _settings.RecordAudio;
            set { if (_settings.RecordAudio != value) { _settings.RecordAudio = value; OnPropertyChanged(); Save(); } }
        }
        public string RecordingText => !_engine.IsRunning || !(_settings.RecordIq || _settings.RecordAudio) || _engine.RecordingPath is not { } p
            ? Loc.T(@"Cartella: Documenti\Registrazioni IQ", @"Folder: Documents\Registrazioni IQ")
            : Loc.T("In registrazione: ", "Recording: ") + System.IO.Path.GetFileName(p);
        public ICommand OpenRecordingsCommand => new RelayCommand(() =>
        {
            try { System.IO.Directory.CreateDirectory(IqRecorder.DefaultFolder); System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(IqRecorder.DefaultFolder) { UseShellExecute = true }); } catch { }
        });

        // ---- gain / ppm
        public bool TunerAgc
        {
            get => _settings.GainAuto;
            set { if (_settings.GainAuto != value) { _settings.GainAuto = value; OnPropertyChanged(); OnPropertyChanged(nameof(GainEnabled)); Save(); } }
        }
        public bool GainEnabled => !TunerAgc;
        public int GainMax => SpectrumEngine.TunerGainStepsTenthsDb.Length - 1;
        public int GainIndex
        {
            get => _gainIndex;
            set
            {
                if (!Set(ref _gainIndex, Math.Clamp(value, 0, GainMax))) return;
                _settings.GainTenthsDb = SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex];
                OnPropertyChanged(nameof(GainLabel)); Save();
            }
        }
        public string GainLabel => (SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex] / 10.0).ToString("0.0", CultureInfo.InvariantCulture) + " dB";
        public bool RtlAgc
        {
            get => _settings.RtlAgc;
            set { if (_settings.RtlAgc != value) { _settings.RtlAgc = value; OnPropertyChanged(); Save(); } }
        }
        public string PpmText
        {
            get => _ppmText;
            set { if (Set(ref _ppmText, value ?? "") && int.TryParse(_ppmText.Trim(), out var p)) { _settings.PpmError = Math.Clamp(p, -200, 200); Save(); } }
        }

        private static int NearestGainIndex(int tenths)
        {
            var steps = SpectrumEngine.TunerGainStepsTenthsDb;
            var best = 0; var bestDiff = int.MaxValue;
            for (var i = 0; i < steps.Length; i++) { var d = Math.Abs(steps[i] - tenths); if (d < bestDiff) { bestDiff = d; best = i; } }
            return best;
        }

        // ---- statistics
        public int[] Hourly { get => _hourly; private set => Set(ref _hourly, value); }
        public string LastHourText { get; private set; } = "0";
        public string TodayText { get; private set; } = "0";
        public string RateText { get; private set; } = "-";
        public string ShowerText { get; private set; } = "";
        public string HeadlineText => _engine.IsRunning
            ? Loc.T("In ascolto. Ogni striscia luminosa è l'eco di una meteora (o di un aereo, se dura a lungo).", "Listening. Every bright streak is the echo of a meteor (or of an aircraft if it lasts long).")
            : Loc.T("Premi ▶ per ascoltare. Serve un'antenna per i 2 metri (144 MHz).", "Press ▶ to listen. A 2 metre (144 MHz) antenna is needed.");

        private void RefreshStats()
        {
            var now = DateTime.UtcNow;
            LastHourText = _engine.CountSince(now.AddHours(-1)).ToString(CultureInfo.InvariantCulture);
            TodayText = _engine.CountSince(now.Date).ToString(CultureInfo.InvariantCulture);
            var hours = _engine.StartedAt is DateTime st ? Math.Min(1, (now - st).TotalHours) : 1;
            RateText = _engine.IsRunning && hours > 0.05 ? (_engine.CountSince(now.AddHours(-1)) / hours).ToString("0", CultureInfo.InvariantCulture) + " /h" : "-";
            Hourly = _engine.HourlyCounts(now);
            var shower = MeteorShowers.Near(DateTime.UtcNow);
            ShowerText = shower is { } s
                ? Loc.T($"Sciame in corso: {s.Name} (massimo il {s.Peak:dd/MM})", $"Shower now: {s.Name} (peak on {s.Peak:dd/MM})")
                : Loc.T("Nessuno sciame importante in questo periodo: restano i meteoriti sporadici.", "No major shower at this time: only sporadic meteors.");
            OnPropertyChanged(nameof(LastHourText)); OnPropertyChanged(nameof(TodayText)); OnPropertyChanged(nameof(RateText)); OnPropertyChanged(nameof(ShowerText));
        }

        private void Save() => _engine.SettingsStore.Save(_settings);

        private async Task StartAsync()
        {
            try { await LoadDevicesAsync(); await _manager.StartMeteorAsync(_selectedDevice?.Index ?? _settings.DeviceIndex); }   // fresh receiver list: it is only refilled on status changes, so a swapped dongle left the old index
            catch (Exception ex) { AppMessageBox.Show(Application.Current?.MainWindow, ex.Message, "Meteor scatter", MessageBoxButton.OK, MessageBoxImage.Warning); }
            OnStatusChanged();
            _ = LoadDevicesAsync();
        }

        private void OnStatusChanged()
        {
            OnPropertyChanged(nameof(IsLive)); OnPropertyChanged(nameof(RecordingText)); OnPropertyChanged(nameof(StatusLabel)); OnPropertyChanged(nameof(HeadlineText));
            CommandManager.InvalidateRequerySuggested();
        }

        private async Task LoadDevicesAsync()
        {
            var busy = _manager.GetAssignments().Keys.ToHashSet();
            busy.UnionWith(RtlTcpHub.Instance.HeldDevices);
            var list = await _enumerator.EnumerateAsync(busy);
            _dispatcher.Invoke(() =>
            {
                Devices.Clear();
                foreach (var d in list) Devices.Add(d);
                _selectedDevice = DevicePicker.Pick(Devices, _settings.DeviceIndex);
                OnPropertyChanged(nameof(SelectedDevice));
            });
        }
    }
}
