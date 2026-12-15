using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Pager;
using Res = SDRCrew.Desktop.Resources;
using SDRCrew.Desktop.Controls;

namespace SDRCrew.Desktop.Views.Pager
{
    public record PagerFrequencyOption(string Label, double FrequencyMHz);

    public class PagerMessageItem
    {
        public PagerMessageItem(PagerMessage m) { Message = m; }
        public PagerMessage Message { get; }
        public bool IsEmpty => string.IsNullOrWhiteSpace(Message.Text);
        public string TimeText => Message.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        public string FrequencyText => Message.FrequencyMHz.ToString("0.000", CultureInfo.InvariantCulture);
        public string Protocol => Message.Protocol.Replace("POCSAG", "POCSAG ");
        public string Address => Message.Address.ToString(CultureInfo.InvariantCulture);
        public string TextOneLine => Message.Text.Replace('\r', ' ').Replace('\n', ' ');
    }

    public class PagerViewModel : ObservableObject
    {
        private const int MaxMessages = 1000;

        private readonly ModuleManager _manager;
        private readonly PagerEngine _engine;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly PagerSettings _settings;
        private readonly HashSet<long> _addresses = new();
        private readonly DispatcherTimer _clock;

        private DeviceInfo? _selectedDevice;
        private PagerFrequencyOption _selectedFrequency;
        private PagerMessageItem? _selected;
        private string _search = "";
        private string _frequencyText, _ppmText;
        private int _gainIndex;
        private bool _wasRunning;
        private bool _hideEmpty = true;
        private int _emptyCount;
        private double _audioLevel;

        public PagerViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _engine = manager.Pager;
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            _settings = _engine.SettingsStore.Load();

            Frequencies = new List<PagerFrequencyOption>
            {
                new(Loc.T("Germania e Francia · 466,075 MHz", "Germany and France · 466.075 MHz"), 466.075),
                new(Loc.T("Francia · 466,175 MHz", "France · 466.175 MHz"), 466.175),
                new(Loc.T("Francia · 466,231 MHz", "France · 466.231 MHz"), 466.231),
                new(Loc.T("Regno Unito · 153,350 MHz", "United Kingdom · 153.350 MHz"), 153.350),
                new(Loc.T("Svizzera · 147,325 MHz", "Switzerland · 147.325 MHz"), 147.325),
                new(Loc.T("Svezia · 169,800 MHz", "Sweden · 169.800 MHz"), 169.800),
                new(Loc.T("USA (FLEX) · 929,6625 MHz", "USA (FLEX) · 929.6625 MHz"), 929.6625),
                new(Loc.T("USA (FLEX) · 929,937 MHz", "USA (FLEX) · 929.937 MHz"), 929.937),
                new(Loc.T("Frequenza a scelta", "Custom frequency"), 0),
            };
            _frequencyText = _settings.FrequencyMHz.ToString("0.0000", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');
            _selectedFrequency = Frequencies.FirstOrDefault(f => Math.Abs(f.FrequencyMHz - _settings.FrequencyMHz) < 0.00005) ?? Frequencies[^1];
            _ppmText = _settings.PpmError.ToString(CultureInfo.InvariantCulture);
            _gainIndex = NearestGainIndex(_settings.GainTenthsDb);

            MessagesView = new ListCollectionView(Messages);
            MessagesView.Filter = o =>
            {
                var m = (PagerMessageItem)o;
                if (_hideEmpty && m.IsEmpty) return false;
                var q = _search.Trim();
                if (q.Length == 0) return true;
                return m.Address.Contains(q, StringComparison.OrdinalIgnoreCase) || m.Message.Text.Contains(q, StringComparison.OrdinalIgnoreCase);
            };

            StartCommand = new RelayCommand(() => _ = StartAsync(), () => !_engine.IsRunning);
            StopCommand = new RelayCommand(() => _manager.StopPager(), () => _engine.IsRunning);
            ClearCommand = new RelayCommand(Clear);

            _wasRunning = _engine.IsRunning;
            _engine.MessageDecoded += m => _dispatcher.BeginInvoke(() => OnMessage(m));
            _engine.StatusChanged += () => _dispatcher.BeginInvoke(OnStatusChanged);

            _ = LoadDevicesAsync();
            _clock = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, __) =>
            {
                AudioLevel = _engine.IsRunning ? _engine.AudioLevel : 0;
                if (_wasRunning && !_engine.IsRunning) OnStatusChanged();
            }, dispatcher);
            _clock.Start();
        }

        public IReadOnlyList<PagerFrequencyOption> Frequencies { get; }
        public ObservableCollection<PagerMessageItem> Messages { get; } = new();
        public ListCollectionView MessagesView { get; }
        public ObservableCollection<DeviceInfo> Devices { get; } = new();

        public ICommand StartCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand ClearCommand { get; }

        public bool IsLive => _engine.IsRunning;
        public string StatusLabel => _engine.IsRunning ? Res.Strings.Common_ReceptionActive
            : _engine.LastError != null ? string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, _engine.LastError) : Res.Strings.Common_NotStarted;
        public double AudioLevel { get => _audioLevel; private set => Set(ref _audioLevel, value); }
        public int MessageCount => Messages.Count;
        public int AddressCount => _addresses.Count;
        public bool NoMessages => Messages.Count == 0 || (_hideEmpty && Messages.All(x => x.IsEmpty));
        public bool IsCustomFrequency => _selectedFrequency.FrequencyMHz == 0;

        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _settings.DeviceIndex = value.Index; Save(); } }
        }

        public PagerFrequencyOption SelectedFrequency
        {
            get => _selectedFrequency;
            set
            {
                if (value == null || !Set(ref _selectedFrequency, value)) return;
                if (value.FrequencyMHz > 0) FrequencyText = value.FrequencyMHz.ToString("0.0000", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');
                OnPropertyChanged(nameof(IsCustomFrequency));
            }
        }

        public string FrequencyText
        {
            get => _frequencyText;
            set
            {
                if (!Set(ref _frequencyText, value ?? "")) return;
                if (double.TryParse(_frequencyText.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var mhz) && mhz is >= 30 and <= 1700)
                {
                    _settings.FrequencyMHz = mhz;
                    Save();
                    var match = Frequencies.FirstOrDefault(f => Math.Abs(f.FrequencyMHz - mhz) < 0.00005) ?? Frequencies[^1];
                    if (!ReferenceEquals(match, _selectedFrequency)) { _selectedFrequency = match; OnPropertyChanged(nameof(SelectedFrequency)); OnPropertyChanged(nameof(IsCustomFrequency)); }
                }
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

        public string Search { get => _search; set { if (Set(ref _search, value ?? "")) MessagesView.Refresh(); } }

        public bool HideEmpty
        {
            get => _hideEmpty;
            set { if (Set(ref _hideEmpty, value)) { MessagesView.Refresh(); OnPropertyChanged(nameof(NoMessages)); } }
        }

        public string EmptyHint => string.Format(CultureInfo.InvariantCulture, Res.Strings.Pager_HideEmptyHint, _emptyCount);

        public PagerMessageItem? Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(SelectionTitle));
                OnPropertyChanged(nameof(SelectionText));
            }
        }

        public bool HasSelection => _selected != null;
        public string SelectionTitle => _selected == null ? "" : $"{Res.Strings.Pager_Capcode} {_selected.Address}";

        public string SelectionText
        {
            get
            {
                if (_selected == null) return "";
                var m = _selected.Message;
                var inv = CultureInfo.InvariantCulture;
                var sb = new StringBuilder();
                sb.AppendLine(Res.Strings.Pager_Message.ToUpperInvariant());
                sb.AppendLine(m.Text.Length > 0 ? m.Text : Res.Strings.Pager_NoText);
                sb.AppendLine();
                sb.AppendLine(Res.Strings.Acars_Technical.ToUpperInvariant());
                sb.AppendLine($"{Res.Strings.Acars_Time}: {m.Time.ToString("dd/MM/yyyy HH:mm:ss", inv)}   {m.FrequencyMHz.ToString("0.0000", inv)} MHz");
                sb.AppendLine($"{Res.Strings.Pager_Protocol}: {m.Protocol}{(m.IsNumeric ? " · " + Res.Strings.Pager_Numeric : "")}");
                sb.AppendLine($"{Res.Strings.Pager_Capcode}: {m.Address}");
                if (m.Function is { } f) sb.AppendLine($"{Res.Strings.Pager_Function}: {f}");
                return sb.ToString().TrimEnd();
            }
        }

        private void Save() => _engine.SettingsStore.Save(_settings);

        public void AddMessage(PagerMessage m) => OnMessage(m);

        private void OnMessage(PagerMessage m)
        {
            var item = new PagerMessageItem(m);
            if (item.IsEmpty) { _emptyCount++; OnPropertyChanged(nameof(EmptyHint)); }
            Messages.Insert(0, item);
            while (Messages.Count > MaxMessages) Messages.RemoveAt(Messages.Count - 1);
            _addresses.Add(m.Address);
            OnPropertyChanged(nameof(MessageCount));
            OnPropertyChanged(nameof(AddressCount));
            OnPropertyChanged(nameof(NoMessages));
        }

        private void Clear()
        {
            Messages.Clear();
            _addresses.Clear();
            _emptyCount = 0;
            OnPropertyChanged(nameof(EmptyHint));
            Selected = null;
            OnPropertyChanged(nameof(MessageCount));
            OnPropertyChanged(nameof(AddressCount));
            OnPropertyChanged(nameof(NoMessages));
        }

        private async System.Threading.Tasks.Task StartAsync()
        {
            try { await LoadDevicesAsync(); await _manager.StartPagerAsync(_selectedDevice?.Index ?? _settings.DeviceIndex); }   // fresh receiver list: it is only refilled on status changes, so a swapped dongle left the old index
            catch (Exception ex)
            {
                AppMessageBox.Show(Application.Current?.MainWindow, string.Format(CultureInfo.InvariantCulture, Res.Strings.Pager_StartError, ex.Message), "Pager", MessageBoxButton.OK, MessageBoxImage.Warning);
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

        // ----- demo (dev aid): made-up messages, not real people's -----
        public void LoadDemo()
        {
            var lines = new[]
            {
                "{\"demod_name\":\"POCSAG1200\",\"address\":1234567,\"function\":3,\"alpha\":\"Prova di ricezione SDRCrew\"}",
                "{\"demod_name\":\"POCSAG512\",\"address\":77,\"function\":0,\"numeric\":\"0123456789\"}",
                "{\"demod_name\":\"flex_alphanumeric\",\"capcode\":99887,\"message\":\"Flex test message\"}",
                "{\"demod_name\":\"POCSAG2400\",\"address\":4242,\"function\":1}",
            };
            foreach (var l in lines) if (PagerEngine.Parse(l, 466.075) is { } m) AddMessage(m);
            Selected = Messages.FirstOrDefault(x => !x.IsEmpty);
        }
    }
}
