using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Acars;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Views.Acars
{
    public record AcarsRegionOption(string Key, string Label);

    public class AcarsMessageItem
    {
        private AcarsExplanation? _explanation;
        public AcarsMessageItem(AcarsMessage m) { Message = m; }
        public AcarsMessage Message { get; }
        public AcarsExplanation Explanation => _explanation ??= AcarsExplainer.Explain(Message);
        public string KindText => Explanation.Kind;
        public bool IsService => Explanation.IsService;

        public string TimeText => Message.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        public string FrequencyText => Message.FrequencyMHz.ToString("0.000", CultureInfo.InvariantCulture);
        public string Direction => Message.IsDownlink ? "↑" : "↓";   // aircraft to ground / ground to aircraft
        public string Aircraft => Message.Registration;
        public string Flight => Message.FlightId ?? "";
        public string Label => Message.Label;

        // the text on one line, control characters made visible
        public string TextOneLine
        {
            get
            {
                var sb = new StringBuilder();
                foreach (var c in Message.Text)
                    sb.Append(c is '\r' or '\n' ? ' ' : c < 32 || c == 127 ? '·' : c);
                return sb.ToString().Trim();
            }
        }
    }

    public class AcarsViewModel : ObservableObject
    {
        private const int MaxMessages = 1000;

        private readonly ModuleManager _manager;
        private readonly AcarsEngine _engine;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly AcarsSettings _settings;
        private readonly HashSet<string> _aircraft = new();
        private readonly DispatcherTimer _clock;

        private DeviceInfo? _selectedDevice;
        private AcarsRegionOption _selectedRegion;
        private AcarsMessageItem? _selected;
        private string _search = "";
        private string _customText, _ppmText;
        private int _gainIndex;
        private bool _wasRunning;
        private bool _hideService = true;
        private int _serviceCount;
        private string _lookupText = "";
        private int _lookupGeneration;

        public AcarsViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _engine = manager.Acars;
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            Details = new Views.Adsb.AircraftDetails(dispatcher);
            Plot = AirPlotHub.Shared?.Acars ?? new AirPlot("ACARS", "", null, null);
            Plot.Picked += OnPlotPicked;
            _settings = _engine.SettingsStore.Load();

            Regions = new[]
            {
                new AcarsRegionOption("eu", Res.Strings.Acars_RegionEurope),
                new AcarsRegionOption("us", Res.Strings.Acars_RegionAmericas),
                new AcarsRegionOption("custom", Res.Strings.Acars_RegionCustom),
            };
            _selectedRegion = Regions.FirstOrDefault(r => r.Key == _settings.Region) ?? Regions[0];
            _customText = _settings.CustomFrequenciesMHz;
            _ppmText = _settings.PpmError.ToString(CultureInfo.InvariantCulture);
            _gainIndex = NearestGainIndex(_settings.GainTenthsDb);

            MessagesView = new ListCollectionView(Messages);
            MessagesView.Filter = o =>
            {
                var m = (AcarsMessageItem)o;
                if (_hideService && m.IsService) return false;
                var q = _search.Trim();
                if (q.Length == 0) return true;
                return m.Aircraft.Contains(q, StringComparison.OrdinalIgnoreCase) || m.Flight.Contains(q, StringComparison.OrdinalIgnoreCase)
                       || m.Label.Contains(q, StringComparison.OrdinalIgnoreCase) || m.TextOneLine.Contains(q, StringComparison.OrdinalIgnoreCase);
            };

            StartCommand = new RelayCommand(() => _ = StartAsync(), () => !_engine.IsRunning);
            StopCommand = new RelayCommand(() => _manager.StopAcars(), () => _engine.IsRunning);
            ClearCommand = new RelayCommand(Clear);

            _wasRunning = _engine.IsRunning;
            _engine.MessageDecoded += m => _dispatcher.BeginInvoke(() => OnMessage(m));
            _engine.StatusChanged += () => _dispatcher.BeginInvoke(OnStatusChanged);

            _ = LoadDevicesAsync();
            _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, __) =>
            {
                if (_wasRunning && !_engine.IsRunning) OnStatusChanged();
            }, dispatcher);
            _clock.Start();
        }

        public IReadOnlyList<AcarsRegionOption> Regions { get; }
        public ObservableCollection<AcarsMessageItem> Messages { get; } = new();
        public ListCollectionView MessagesView { get; }
        public ObservableCollection<DeviceInfo> Devices { get; } = new();

        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand ClearCommand { get; }

        public bool IsLive => _engine.IsRunning;
        public string StatusLabel => _engine.IsRunning ? Res.Strings.Common_ReceptionActive
            : _engine.LastError != null ? string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, _engine.LastError) : Res.Strings.Common_NotStarted;
        public int MessageCount => Messages.Count;
        public int AircraftCount => _aircraft.Count;
        public bool NoMessages => Messages.Count == 0 || (_hideService && Messages.All(x => x.IsService));
        public bool IsCustomRegion => _selectedRegion.Key == "custom";

        public string ChannelsText
        {
            get
            {
                try
                {
                    var ch = AcarsEngine.ChannelsFor(_settings);
                    AcarsEngine.PlanFor(ch);
                    return string.Join(" · ", ch.Select(c => c.ToString("0.000", CultureInfo.InvariantCulture))) + " MHz";
                }
                catch (Exception ex) { return ex.Message; }
            }
        }

        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _settings.DeviceIndex = value.Index; Save(); } }
        }

        public AcarsRegionOption SelectedRegion
        {
            get => _selectedRegion;
            set
            {
                if (value == null || !Set(ref _selectedRegion, value)) return;
                _settings.Region = value.Key;
                Save();
                OnPropertyChanged(nameof(IsCustomRegion));
                OnPropertyChanged(nameof(ChannelsText));
            }
        }

        public string CustomFrequencies
        {
            get => _customText;
            set
            {
                if (!Set(ref _customText, value ?? "")) return;
                _settings.CustomFrequenciesMHz = _customText;
                Save();
                OnPropertyChanged(nameof(ChannelsText));
            }
        }

        public bool TunerAgc
        {
            get => _settings.GainAuto;
            set
            {
                if (_settings.GainAuto == value) return;
                _settings.GainAuto = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(GainEnabled));
                Save();
            }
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
                OnPropertyChanged(nameof(GainLabel));
                Save();
            }
        }

        public string GainLabel => (SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex] / 10.0).ToString("0.0", CultureInfo.InvariantCulture) + " dB";

        public bool RtlAgc
        {
            get => _settings.RtlAgc;
            set { if (_settings.RtlAgc != value) { _settings.RtlAgc = value; OnPropertyChanged(); Save(); } }
        }

        private static int NearestGainIndex(int tenths)
        {
            var steps = SpectrumEngine.TunerGainStepsTenthsDb;
            var best = 0; var bestDiff = int.MaxValue;
            for (var i = 0; i < steps.Length; i++)
            {
                var diff = Math.Abs(steps[i] - tenths);
                if (diff < bestDiff) { bestDiff = diff; best = i; }
            }
            return best;
        }

        public string PpmText
        {
            get => _ppmText;
            set { if (Set(ref _ppmText, value ?? "") && int.TryParse(_ppmText.Trim(), out var p)) { _settings.PpmError = Math.Clamp(p, -200, 200); Save(); } }
        }

        public string Search { get => _search; set { if (Set(ref _search, value ?? "")) { MessagesView.Refresh(); OnPropertyChanged(nameof(HasSearch)); } } }

        public bool HideService
        {
            get => _hideService;
            set { if (Set(ref _hideService, value)) MessagesView.Refresh(); }
        }

        public int ServiceCount => _serviceCount;
        public string ServiceHint => string.Format(CultureInfo.InvariantCulture, Res.Strings.Acars_ServiceHint, _serviceCount);

        public AcarsMessageItem? Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                _pickedKey = null; _detailOpen = value != null;
                OnPropertyChanged(nameof(DetailOpen)); OnPropertyChanged(nameof(HasAircraft));
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(SelectionTitle));
                _lookupText = "";
                OnPropertyChanged(nameof(SelectionText));
                if (value != null) LoadLookups(value);
                Details.LoadFor(value?.Message.Registration, null);
                Plot.Focus(value == null ? null : AirPlotHub.KeyOf(value.Message));
            }
        }


        // ----- the aircraft picked on the map, the message panel under it, the search filter -----
        private string? _pickedKey;
        private bool _detailOpen;
        /// <summary>An aircraft to show in the aircraft card: the one of the selected message, or the one clicked on the map.</summary>
        public bool HasAircraft => _selected != null || _pickedKey != null;
        /// <summary>The message panel under the map: opened by choosing a message in the list, closed with its X.</summary>
        public bool DetailOpen => _detailOpen && _selected != null;
        public bool HasSearch => _search.Length > 0;
        public string SearchClearTip => SDRCrew.Web.Loc.T("Elimina il filtro", "Remove the filter");
        public string DetailCloseTip => SDRCrew.Web.Loc.T("Chiudi il messaggio", "Close the message");
        private RelayCommand? _closeDetailCommand, _clearSearchCommand;
        public System.Windows.Input.ICommand CloseDetailCommand => _closeDetailCommand ??= new RelayCommand(() => { _detailOpen = false; OnPropertyChanged(nameof(DetailOpen)); });
        public System.Windows.Input.ICommand ClearSearchCommand => _clearSearchCommand ??= new RelayCommand(() => Search = "");

        // clicking an aircraft on the map: its card, and the list of messages filtered to it (the X of the search box removes the filter)
        private void OnPlotPicked(PlotAircraft a)
        {
            _pickedKey = a.Key; _detailOpen = false;
            var msg = Messages.FirstOrDefault(x => string.Equals(AirPlotHub.KeyOf(x.Message), a.Key, StringComparison.OrdinalIgnoreCase));
            Details.LoadFor(msg?.Message.Registration is { Length: > 0 } reg ? reg : a.Key, null);
            Search = a.Key;
            OnPropertyChanged(nameof(DetailOpen)); OnPropertyChanged(nameof(HasAircraft));
        }

        public Views.Adsb.AircraftDetails Details { get; }

        /// <summary>The aircraft whose messages carried a position, on a map.</summary>
        public AirPlot Plot { get; }

        public bool HasSelection => _selected != null;
        public string SelectionTitle => _selected == null ? "" : $"{_selected.Aircraft}  {_selected.Flight}".Trim() is { Length: > 0 } t ? t : _selected.KindText;

        public string SelectionText
        {
            get
            {
                if (_selected == null) return "";
                var m = _selected.Message;
                var inv = CultureInfo.InvariantCulture;
                var sb = new StringBuilder();
                sb.AppendLine(Res.Strings.Acars_WhatItMeans.ToUpperInvariant());
                sb.AppendLine(_selected.KindText);
                foreach (var line in _selected.Explanation.Lines) sb.AppendLine(line);
                if (_lookupText.Length > 0) sb.AppendLine(_lookupText);
                sb.AppendLine();
                sb.AppendLine(Res.Strings.Acars_Technical.ToUpperInvariant());
                sb.AppendLine($"{Res.Strings.Acars_Time}: {m.Time.ToString("dd/MM/yyyy HH:mm:ss", inv)}   {m.FrequencyMHz.ToString("0.000", inv)} MHz");
                if (m.Registration.Length > 0) sb.AppendLine($"{Res.Strings.Acars_Aircraft}: {m.Registration}");
                if (!string.IsNullOrEmpty(m.FlightId)) sb.AppendLine($"{Res.Strings.Acars_Flight}: {m.FlightId}");
                sb.AppendLine($"{Res.Strings.Acars_LabelField}: {m.Label}   {Res.Strings.Acars_Block}: {(m.BlockId < 32 ? "-" : m.BlockId.ToString())}   Mode: {m.Mode}");
                if (!string.IsNullOrEmpty(m.MessageNumber)) sb.AppendLine($"{Res.Strings.Acars_MessageNo}: {m.MessageNumber}");
                if (m.Text.Length > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine(Res.Strings.Acars_Text.ToUpperInvariant());
                    sb.Append(m.Text.Replace("\r\n", "\n").Replace('\r', '\n'));
                }
                return sb.ToString().TrimEnd();
            }
        }

        // Looks up what the aircraft and the airports named in the message are (public databases, in the background).
        private async void LoadLookups(AcarsMessageItem item)
        {
            var generation = ++_lookupGeneration;
            _lookupText = "";
            var parts = new List<string>();
            try
            {
                var m = item.Message;
                if (m.Registration.Length >= 3 && m.Registration.Any(char.IsLetter))
                {
                    var info = await AircraftInfoService.GetByRegistrationAsync(m.Registration);
                    if (info != null)
                    {
                        var what = string.Join(" · ", new[] { info.Operator, $"{info.Manufacturer} {info.Model}".Trim() }.Where(x => !string.IsNullOrWhiteSpace(x)));
                        if (what.Length > 0) parts.Add($"{Res.Strings.Acars_AircraftIs}: {m.Registration} — {what}");
                    }
                }
                foreach (var code in item.Explanation.AirportCandidates)
                {
                    var ap = await AircraftInfoService.GetAirportAsync(code);
                    if (ap != null) parts.Add($"{code}: {ap.Name}{(string.IsNullOrEmpty(ap.Region) ? "" : ", " + ap.Region)}");
                }
            }
            catch { /* offline: the explanation just stays without these lines */ }
            if (generation != _lookupGeneration || !ReferenceEquals(item, _selected)) return;
            _lookupText = string.Join("\n", parts);
            OnPropertyChanged(nameof(SelectionText));
        }

        private void Save() => _engine.SettingsStore.Save(_settings);

        public void AddMessage(AcarsMessage m) => OnMessage(m);

        private void OnMessage(AcarsMessage m)
        {
            var item = new AcarsMessageItem(m);
            if (item.IsService) { _serviceCount++; OnPropertyChanged(nameof(ServiceCount)); OnPropertyChanged(nameof(ServiceHint)); }
            Messages.Insert(0, item);
            while (Messages.Count > MaxMessages) Messages.RemoveAt(Messages.Count - 1);
            if (m.Registration.Length > 0) { _aircraft.Add(m.Registration); if (!item.IsService) SDRCrew.Web.Services.Diary.Diary.AddOnce("acars-" + m.Registration, SDRCrew.Web.Services.Diary.DiaryKind.Aircraft, "ACARS " + m.Registration, item.KindText, (long)Math.Round(m.FrequencyMHz * 1e6)); }
            OnPropertyChanged(nameof(MessageCount));
            OnPropertyChanged(nameof(AircraftCount));
            OnPropertyChanged(nameof(NoMessages));
        }

        private void Clear()
        {
            Messages.Clear();
            _aircraft.Clear();
            _serviceCount = 0;
            OnPropertyChanged(nameof(ServiceCount)); OnPropertyChanged(nameof(ServiceHint));
            Selected = null;
            Plot.Clear();
            OnPropertyChanged(nameof(MessageCount));
            OnPropertyChanged(nameof(AircraftCount));
            OnPropertyChanged(nameof(NoMessages));
        }

        private async System.Threading.Tasks.Task StartAsync()
        {
            try { await _manager.StartAcarsAsync(_selectedDevice?.Index ?? _settings.DeviceIndex); }
            catch (Exception ex)
            {
                MessageBox.Show(Application.Current?.MainWindow, string.Format(CultureInfo.InvariantCulture, Res.Strings.Acars_StartError, ex.Message), "ACARS", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            OnStatusChanged();
        }

        private void OnStatusChanged()
        {
            _wasRunning = _engine.IsRunning;
            OnPropertyChanged(nameof(IsLive));
            OnPropertyChanged(nameof(StatusLabel));
            CommandManager.InvalidateRequerySuggested();
            _ = LoadDevicesAsync();
        }

        private async System.Threading.Tasks.Task LoadDevicesAsync()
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

        // ----- demo (dev aid) -----
        public void LoadDemo()
        {
            var now = DateTime.Now;
            AcarsMessage M(int secAgo, double mhz, string reg, string label, char blk, string text, string? no = null, string? flight = null) =>
                new() { Time = now.AddSeconds(-secAgo), FrequencyMHz = mhz, Mode = '2', Registration = reg, Ack = 'A', Label = label, BlockId = blk, Text = text, MessageNumber = no, FlightId = flight, EndOfMessage = true };
            AddMessage(M(300, 131.825, "", "SQ", ' ', "01XAVRNLIPX1ARINC"));
            AddMessage(M(240, 131.725, "ZZ343", "H1", '3', "#DFB.6,047.0,0.05,0.22,0.04,253,0.24,-01.9", "S78A", "9L2300"));
            AddMessage(M(180, 131.550, "D-AIAB", "Q0", '5', "", "M02A", "LH1928"));
            AddMessage(M(120, 131.825, "I-JENE", "1L", '1', "000081AD406,", null, "EN8883"));
            AddMessage(M(80, 131.725, "EI-DEH", "_d", 'A', ""));
            AddMessage(M(40, 131.525, "G-EUPD", "5Z", '1', "GATE B14 PUSHBACK APPROVED LIPX N44512E010590", "M12A", "BA6021"));
            AddMessage(M(30, 131.725, "D-AIAB", "H1", '2', "POSN45140E009180", "M03A", "LH1928"));
            AddMessage(M(20, 131.825, "I-JENE", "H1", '3', "POSN45391E008435,ALT 36000", "M04A", "EN8883"));
            foreach (var x in Messages.Reverse()) AirPlotHub.Shared?.Feed(x.Message);
            Selected = Messages.FirstOrDefault(x => x.Message.Label == "5Z");
        }
    }
}
