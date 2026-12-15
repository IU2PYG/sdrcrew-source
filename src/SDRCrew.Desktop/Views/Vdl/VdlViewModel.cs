using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Desktop.Views.Acars;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Vdl;
using Res = SDRCrew.Desktop.Resources;
using SDRCrew.Desktop.Controls;

namespace SDRCrew.Desktop.Views.Vdl
{
    public record VdlRegionOption(string Key, string Label);

    public class VdlMessageItem
    {
        private AcarsExplanation? _explanation;
        public VdlMessageItem(VdlMessage m) { Message = m; }
        public VdlMessage Message { get; }

        public AcarsExplanation? AcarsExplanation => Message.Acars == null ? null : _explanation ??= AcarsExplainer.Explain(Message.Acars);

        // service = carries nothing readable: acknowledgements, link set-up, raw network data, ACARS blocks without text
        public bool IsService => Message.Kind is VdlKind.Acknowledge or VdlKind.Link or VdlKind.Other or VdlKind.DataLink
                                 || (Message.Kind == VdlKind.Acars && (string.IsNullOrWhiteSpace(Message.Acars?.Text) || (AcarsExplanation?.IsService ?? false)));

        public string KindText => Message.Kind switch
        {
            VdlKind.Acars => AcarsExplanation?.Kind is { Length: > 0 } k ? k : Res.Strings.Vdl_KindAcars,
            VdlKind.Cpdlc => Res.Strings.Vdl_KindCpdlc,
            VdlKind.AdsC => Res.Strings.Vdl_KindAdsc,
            VdlKind.DataLink => Res.Strings.Vdl_KindData,
            VdlKind.Acknowledge => Res.Strings.Vdl_KindAck,
            VdlKind.Link => Res.Strings.Vdl_KindLink,
            _ => Res.Strings.Vdl_KindOther,
        };

        public string TimeText => Message.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        public string FrequencyText => Message.FrequencyMHz.ToString("0.000", CultureInfo.InvariantCulture);
        public string From => Message.SourceAddress;
        public string To => Message.DestinationAddress;
        public string Direction => Message.SourceStatus.Length > 0 ? "↑" : "↓";   // aircraft to ground / ground to aircraft
        public string Aircraft => Message.Acars?.Registration ?? "";
        public string Flight => Message.Acars?.FlightId ?? "";
        public string SignalText => Message.SnrDb is { } s ? s.ToString("0", CultureInfo.InvariantCulture) + " dB" : "";

        public string TextOneLine
        {
            get
            {
                if (Message.Kind is VdlKind.Cpdlc or VdlKind.AdsC && Message.Command.Length > 0) return Message.Command;     // the decoded content, not the raw hex
                var text = Message.Acars?.Text;
                if (string.IsNullOrEmpty(text)) return "";
                var sb = new StringBuilder();
                foreach (var c in text)
                    sb.Append(c is '\r' or '\n' ? ' ' : c < 32 || c == 127 ? '·' : c);
                return sb.ToString().Trim();
            }
        }
    }

    public class VdlViewModel : ObservableObject
    {
        private const int MaxMessages = 1000;

        private readonly ModuleManager _manager;
        private readonly VdlEngine _engine;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly VdlSettings _settings;
        private readonly HashSet<string> _aircraft = new();
        private readonly DispatcherTimer _clock;

        private DeviceInfo? _selectedDevice;
        private VdlRegionOption _selectedRegion;
        private VdlMessageItem? _selected;
        private string _search = "";
        private string _customText, _ppmText;
        private int _gainIndex;
        private bool _wasRunning;
        private bool _hideService = true;
        private int _serviceCount;

        public VdlViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _engine = manager.Vdl;
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            Details = new Views.Adsb.AircraftDetails(dispatcher);
            Plot = AirPlotHub.Shared?.Vdl ?? new AirPlot("VDL2", "", null, null);
            Plot.Picked += OnPlotPicked;
            _settings = _engine.SettingsStore.Load();

            Regions = new[]
            {
                new VdlRegionOption("eu", Res.Strings.Vdl_RegionEurope),
                new VdlRegionOption("custom", Res.Strings.Vdl_RegionCustom),
            };
            _selectedRegion = Regions.FirstOrDefault(r => r.Key == _settings.Region) ?? Regions[0];
            _customText = _settings.CustomFrequenciesMHz;
            _ppmText = _settings.PpmError.ToString(CultureInfo.InvariantCulture);
            _gainIndex = NearestGainIndex(_settings.GainTenthsDb);

            MessagesView = new ListCollectionView(Messages);
            MessagesView.Filter = o =>
            {
                var m = (VdlMessageItem)o;
                if (_hideService && m.IsService) return false;
                var q = _search.Trim();
                if (q.Length == 0) return true;
                return m.From.Contains(q, StringComparison.OrdinalIgnoreCase) || m.To.Contains(q, StringComparison.OrdinalIgnoreCase)
                       || m.Aircraft.Contains(q, StringComparison.OrdinalIgnoreCase) || m.Flight.Contains(q, StringComparison.OrdinalIgnoreCase)
                       || m.TextOneLine.Contains(q, StringComparison.OrdinalIgnoreCase);
            };

            StartCommand = new RelayCommand(() => _ = StartAsync(), () => !_engine.IsRunning);
            StopCommand = new RelayCommand(() => _manager.StopVdl(), () => _engine.IsRunning);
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

        public IReadOnlyList<VdlRegionOption> Regions { get; }
        public ObservableCollection<VdlMessageItem> Messages { get; } = new();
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
                    var ch = VdlEngine.ChannelsFor(_settings);
                    VdlEngine.PlanFor(ch);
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

        public VdlRegionOption SelectedRegion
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
            set { if (Set(ref _hideService, value)) { MessagesView.Refresh(); OnPropertyChanged(nameof(NoMessages)); } }
        }

        public string ServiceHint => string.Format(CultureInfo.InvariantCulture, Res.Strings.Vdl_ServiceHint, _serviceCount);

        public VdlMessageItem? Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                _pickedKey = null; _detailOpen = value != null;
                OnPropertyChanged(nameof(DetailOpen)); OnPropertyChanged(nameof(HasAircraft));
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(SelectionTitle));
                OnPropertyChanged(nameof(SelectionText));
                // the aircraft is the side of the frame that carries a status (uplink frames name it as destination)
                Details.LoadFor(value?.Message.Acars?.Registration, value == null ? null
                    : value.Message.SourceStatus.Length > 0 ? value.Message.SourceAddress : value.Message.DestinationAddress);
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
            Details.LoadFor(msg?.Message.Acars?.Registration, a.Key);
            Search = a.Key;
            OnPropertyChanged(nameof(DetailOpen)); OnPropertyChanged(nameof(HasAircraft));
        }

        public Views.Adsb.AircraftDetails Details { get; }

        /// <summary>The aircraft heard on VDL2 that have a position (from the frame, or from ADS-B), on a map.</summary>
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
                if (_selected.AcarsExplanation is { } ex) foreach (var line in ex.Lines) sb.AppendLine(line);
                else sb.AppendLine(m.Kind switch
                {
                    VdlKind.Acknowledge => Res.Strings.Vdl_Explain_Ack,
                    VdlKind.Link => Res.Strings.Vdl_Explain_Link,
                    VdlKind.DataLink => Res.Strings.Vdl_Explain_Data,
                    VdlKind.Cpdlc => Res.Strings.Vdl_Explain_Cpdlc,
                    VdlKind.AdsC => Res.Strings.Vdl_Explain_Adsc,
                    _ => Res.Strings.Vdl_Explain_Other,
                });
                sb.AppendLine();
                sb.AppendLine(Res.Strings.Acars_Technical.ToUpperInvariant());
                sb.AppendLine($"{Res.Strings.Acars_Time}: {m.Time.ToString("dd/MM/yyyy HH:mm:ss", inv)}   {m.FrequencyMHz.ToString("0.000", inv)} MHz   {_selected.SignalText}".TrimEnd());
                sb.AppendLine($"{Res.Strings.Vdl_From}: {Describe(m.SourceAddress, m.SourceType, m.SourceStatus)}");
                sb.AppendLine($"{Res.Strings.Vdl_To}: {Describe(m.DestinationAddress, m.DestinationType, "")}");
                if (m.Acars is { } a)
                {
                    if (a.Registration.Length > 0) sb.AppendLine($"{Res.Strings.Acars_Aircraft}: {a.Registration}");
                    if (!string.IsNullOrEmpty(a.FlightId)) sb.AppendLine($"{Res.Strings.Acars_Flight}: {a.FlightId}");
                    sb.AppendLine($"{Res.Strings.Acars_LabelField}: {a.Label}   {Res.Strings.Acars_Block}: {(a.BlockId < 32 ? "-" : a.BlockId.ToString())}");
                    if (!string.IsNullOrEmpty(a.MessageNumber)) sb.AppendLine($"{Res.Strings.Acars_MessageNo}: {a.MessageNumber}");
                    if (a.Text.Length > 0)
                    {
                        sb.AppendLine();
                        sb.AppendLine(Res.Strings.Acars_Text.ToUpperInvariant());
                        sb.AppendLine(a.Text.Replace("\r\n", "\n").Replace('\r', '\n'));
                    }
                }
                else
                {
                    sb.AppendLine();
                    sb.AppendLine(Res.Strings.Vdl_Fields.ToUpperInvariant());
                    Flatten(m.Frame, "", sb, 0);
                }
                return sb.ToString().TrimEnd();
            }
        }

        private static string Describe(string addr, string type, string status)
        {
            var sb = new StringBuilder(addr);
            if (status.Equals("Airborne", StringComparison.OrdinalIgnoreCase)) sb.Append("  (").Append(Res.Strings.Vdl_Airborne).Append(')');
            else if (status.Length > 0) sb.Append("  (").Append(Res.Strings.Vdl_OnGround).Append(')');
            return sb.ToString();
        }

        // dumpvdl2's decoded frame as an indented "name: value" list (src/dst are already shown above)
        private static void Flatten(JsonElement e, string name, StringBuilder sb, int depth)
        {
            var pad = new string(' ', depth * 2);
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    if (name.Length > 0) sb.AppendLine(pad + name + ":");
                    foreach (var p in e.EnumerateObject())
                    {
                        if (depth == 0 && p.Name is "src" or "dst" or "err") continue;
                        Flatten(p.Value, p.Name, sb, name.Length > 0 ? depth + 1 : depth);
                    }
                    break;
                case JsonValueKind.Array:
                    if (e.EnumerateArray().All(x => x.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)))
                        sb.AppendLine($"{pad}{name}: {string.Join(", ", e.EnumerateArray().Select(x => x.ToString()))}");
                    else
                    {
                        sb.AppendLine(pad + name + ":");
                        foreach (var x in e.EnumerateArray()) Flatten(x, "-", sb, depth + 1);
                    }
                    break;
                default:
                    sb.AppendLine($"{pad}{name}: {e}");
                    break;
            }
        }

        private void Save() => _engine.SettingsStore.Save(_settings);

        public void AddMessage(VdlMessage m) => OnMessage(m);

        private void OnMessage(VdlMessage m)
        {
            var item = new VdlMessageItem(m);
            if (item.IsService) { _serviceCount++; OnPropertyChanged(nameof(ServiceHint)); }
            Messages.Insert(0, item);
            while (Messages.Count > MaxMessages) Messages.RemoveAt(Messages.Count - 1);
            if (m.SourceStatus.Length > 0 && m.SourceAddress.Length > 0) _aircraft.Add(m.SourceAddress);   // only aircraft frames carry a status
            OnPropertyChanged(nameof(MessageCount));
            OnPropertyChanged(nameof(AircraftCount));
            OnPropertyChanged(nameof(NoMessages));
        }

        private void Clear()
        {
            Messages.Clear();
            _aircraft.Clear();
            _serviceCount = 0;
            OnPropertyChanged(nameof(ServiceHint));
            Selected = null;
            Plot.Clear();
            OnPropertyChanged(nameof(MessageCount));
            OnPropertyChanged(nameof(AircraftCount));
            OnPropertyChanged(nameof(NoMessages));
        }

        private async System.Threading.Tasks.Task StartAsync()
        {
            try { await LoadDevicesAsync(); await _manager.StartVdlAsync(_selectedDevice?.Index ?? _settings.DeviceIndex); }   // fresh receiver list: it is only refilled on status changes, so a swapped dongle left the old index
            catch (Exception ex)
            {
                AppMessageBox.Show(Application.Current?.MainWindow, string.Format(CultureInfo.InvariantCulture, Res.Strings.Vdl_StartError, ex.Message), "VDL2", MessageBoxButton.OK, MessageBoxImage.Warning);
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
            var lines = new[]
            {
                "{\"vdl2\":{\"t\":{\"sec\":%T},\"freq\":136775000,\"sig_level\":-21.0,\"noise_level\":-31.8,\"avlc\":{\"src\":{\"addr\":\"3C6525\",\"type\":\"reserved\",\"status\":\"Airborne\"},\"dst\":{\"addr\":\"11FA7A\",\"type\":\"reserved\"},\"frame_type\":\"I\",\"acars\":{\"reg\":\".D-AIIE\",\"mode\":\"2\",\"label\":\"5Z\",\"blk_id\":\"7\",\"ack\":\"J\",\"flight\":\"LH1925\",\"msg_num\":\"M12\",\"msg_num_seq\":\"A\",\"msg_text\":\"GATE B14 PUSHBACK APPROVED LIPX\"}}}}",
                "{\"vdl2\":{\"t\":{\"sec\":%T},\"freq\":136725000,\"sig_level\":-43.0,\"noise_level\":-22.7,\"avlc\":{\"src\":{\"addr\":\"48C2A4\",\"type\":\"reserved\",\"status\":\"Airborne\"},\"dst\":{\"addr\":\"11984A\",\"type\":\"reserved\"},\"frame_type\":\"S\",\"cmd\":\"Receive Ready\"}}}",
                "{\"vdl2\":{\"t\":{\"sec\":%T},\"freq\":136825000,\"sig_level\":-27.0,\"noise_level\":-43.9,\"avlc\":{\"src\":{\"addr\":\"4CAE65\",\"type\":\"reserved\",\"status\":\"Airborne\"},\"dst\":{\"addr\":\"11935A\",\"type\":\"reserved\"},\"frame_type\":\"I\",\"x25\":{\"pkt_type_name\":\"Data\",\"chan_group\":11,\"chan_num\":254,\"clnp\":{\"priority\":8,\"lifetime\":50.0}}}}}",
                "{\"vdl2\":{\"t\":{\"sec\":%T},\"freq\":136775000,\"sig_level\":-31.0,\"noise_level\":-52.0,\"avlc\":{\"src\":{\"addr\":\"4CAE15\",\"type\":\"reserved\",\"status\":\"Airborne\"},\"dst\":{\"addr\":\"2B0CA6\",\"type\":\"reserved\"},\"frame_type\":\"U\",\"cmd\":\"XID\",\"xid\":{\"type_descr\":\"Handoff Initiation\"}}}}",
                "{\"vdl2\":{\"t\":{\"sec\":%T},\"freq\":136975000,\"sig_level\":-25.0,\"noise_level\":-45.0,\"avlc\":{\"src\":{\"addr\":\"4840D6\",\"type\":\"reserved\",\"status\":\"Airborne\"},\"dst\":{\"addr\":\"11FA7A\",\"type\":\"reserved\"},\"frame_type\":\"I\",\"x25\":{\"pkt_type_name\":\"Data\"},\"adsc\":{\"tags\":[{\"tag\":7,\"basic_report\":{\"lat\":45.62,\"lon\":9.30,\"alt\":36000}}]}}}}",
            };
            var now = DateTimeOffset.Now.ToUnixTimeSeconds();
            var i = 0;
            foreach (var l in lines)
                if (VdlEngine.Parse(l.Replace("%T", (now - 60 + i++ * 10).ToString(CultureInfo.InvariantCulture))) is { } m) { AddMessage(m); AirPlotHub.Shared?.Feed(m); }
            Selected = Messages.FirstOrDefault(x => x.Message.Kind == VdlKind.Acars);
        }
    }
}
