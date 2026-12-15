using System;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using SDRCrew.Web;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services.Sdrplay;

namespace SDRCrew.Desktop.Controls
{
    /// <summary>
    /// The SDRplay RSP gain card (automatic with the AGC set point, or manual LNA state and IF gain reduction, with the real values the
    /// receiver is using now and an overload warning) for the tabs that use a receiver. Bind <see cref="Device"/> to the tab's selected
    /// receiver: the card shows only for an RSP. The values are shared by all tabs (see <see cref="SdrplayStages"/>).
    /// </summary>
    public partial class SdrplayGainCard : System.Windows.Controls.UserControl
    {
        public static readonly DependencyProperty DeviceProperty = DependencyProperty.Register(
            nameof(Device), typeof(DeviceInfo), typeof(SdrplayGainCard), new PropertyMetadata(null, (d, _) => ((SdrplayGainCard)d).UpdateVisibility()));

        public DeviceInfo? Device { get => (DeviceInfo?)GetValue(DeviceProperty); set => SetValue(DeviceProperty, value); }

        private readonly SdrplayCardModel _model = new();
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

        public SdrplayGainCard()
        {
            InitializeComponent();
            Panel.DataContext = _model;      // not the control's own DataContext: that one belongs to the tab it sits in
            _timer.Tick += (_, _) => _model.Refresh();
            IsVisibleChanged += (_, _) => { if (IsVisible) { _model.Refresh(); _timer.Start(); } else _timer.Stop(); };
            UpdateVisibility();
        }

        private void UpdateVisibility() =>
            Visibility = Device != null && SdrplayStages.IsSdrplayIndex(Device.Index) ? Visibility.Visible : Visibility.Collapsed;
    }

    internal sealed class SdrplayCardModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        private void Raise(params string[] names) { foreach (var n in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n)); }

        public SdrplayCardModel()
        {
            // changed in another tab: follow it (the card lives as long as its tab)
            SdrplayStages.Changed += () => Application.Current?.Dispatcher.BeginInvoke(new Action(() => Raise(nameof(IsAuto), nameof(IsManual), nameof(AutoVisibility), nameof(ManualVisibility), nameof(SetPoint), nameof(SetPointLabel), nameof(Lna), nameof(LnaLabel), nameof(Ifgr), nameof(IfgrLabel))));
        }

        public void Refresh() => Raise(nameof(Live), nameof(LiveBrush), nameof(LnaMax));

        public string Title => Loc.T("SDRplay · guadagno", "SDRplay · gain");
        public string AutoText => Loc.T("Automatico", "Automatic");
        public string ManualText => Loc.T("Manuale", "Manual");
        public string SetPointText => Loc.T("Punto di lavoro AGC", "AGC set point");
        public string LnaText => Loc.T("Stato LNA (0 = più guadagno)", "LNA state (0 = most gain)");
        public string IfgrText => Loc.T("Riduzione guadagno FI (59 = meno guadagno)", "IF gain reduction (59 = least gain)");
        public string Hint => Loc.T(
            "Vale per tutte le schede (il cursore del guadagno degli altri ricevitori qui non c'è). Automatico: l'AGC regola la FI e il programma sposta l'LNA se c'è sovraccarico. Con FM, DAB e VHF forti prova prima «Automatico»; se senti fruscio o il segnale sparisce, passa a «Manuale» e alza lo stato LNA (meno guadagno in antenna). Non provato con un RSP.",
            "Applies to every tab (the gain slider of other receivers is not shown here). Automatic: the AGC works on the IF and the program moves the LNA on overload. With strong FM, DAB and VHF try Automatic first; if you hear hiss or the signal disappears, switch to Manual and raise the LNA state (less gain at the antenna). Not tested with an RSP.");

        public bool IsAuto { get => !SdrplayStages.Manual; set { if (value) SdrplayStages.Set(false, SdrplayStages.Lna, SdrplayStages.Ifgr, SdrplayStages.SetPointDbfs); } }
        public bool IsManual { get => SdrplayStages.Manual; set { if (value) SdrplayStages.Set(true, SdrplayStages.Lna, SdrplayStages.Ifgr, SdrplayStages.SetPointDbfs); } }
        public Visibility AutoVisibility => SdrplayStages.Manual ? Visibility.Collapsed : Visibility.Visible;
        public Visibility ManualVisibility => SdrplayStages.Manual ? Visibility.Visible : Visibility.Collapsed;

        public int SetPoint { get => SdrplayStages.SetPointDbfs; set => SdrplayStages.Set(SdrplayStages.Manual, SdrplayStages.Lna, SdrplayStages.Ifgr, value); }
        public string SetPointLabel => SdrplayStages.SetPointDbfs + " dBFS";
        public int Lna { get => SdrplayStages.Lna; set => SdrplayStages.Set(SdrplayStages.Manual, value, SdrplayStages.Ifgr, SdrplayStages.SetPointDbfs); }
        public string LnaLabel => SdrplayStages.Lna.ToString(CultureInfo.InvariantCulture);
        public int Ifgr { get => SdrplayStages.Ifgr; set => SdrplayStages.Set(SdrplayStages.Manual, SdrplayStages.Lna, value, SdrplayStages.SetPointDbfs); }
        public string IfgrLabel => SdrplayStages.Ifgr + " dB";

        /// <summary>The highest LNA state of the model in the band being received (9 until the receiver has said).</summary>
        public int LnaMax => SdrplayStages.Live is { Running: true, MaxLnaState: > 0 } l ? l.MaxLnaState : 9;

        private static bool Overloaded(SdrplayStages.LiveState l) => l.LastOverloadTick != 0 && Environment.TickCount64 - l.LastOverloadTick < 5000;

        public string Live
        {
            get
            {
                var l = SdrplayStages.Live;
                if (l is not { Running: true }) return Loc.T("Ora: il ricevitore non sta ricevendo", "Now: the receiver is not receiving");
                var ifr = l.IfReductionDb >= 0 ? l.IfReductionDb + " dB" : "—";
                var gain = l.GainDb > 0 ? l.GainDb.ToString("0.#", CultureInfo.InvariantCulture) + " dB" : "—";
                var text = string.Format(CultureInfo.InvariantCulture, Loc.T("Ora: {0} · LNA stato {1}/{2} · riduzione FI {3} · guadagno {4} · sovraccarichi {5}", "Now: {0} · LNA state {1}/{2} · IF reduction {3} · gain {4} · overloads {5}"), l.Model, l.LnaState, l.MaxLnaState, ifr, gain, l.Overloads);
                return Overloaded(l) ? Loc.T("⚠ SOVRACCARICO — ", "⚠ OVERLOAD — ") + text : text;
            }
        }

        public Brush LiveBrush => SdrplayStages.Live is { } l && Overloaded(l)
            ? Brushes.OrangeRed
            : (Brush)(Application.Current?.TryFindResource("MutedBrush") ?? Brushes.Gray);
    }
}
