using System;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using SDRCrew.Web;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services.Soapy;

namespace SDRCrew.Desktop.Controls
{
    /// <summary>
    /// The HackRF One card (RF amplifier, IF and baseband gain, antenna supply) for the tabs that use a receiver. Bind <see cref="Device"/>
    /// to the tab's selected receiver: the card shows only for a HackRF. The values are shared by all tabs (see <see cref="HackrfStages"/>).
    /// </summary>
    public partial class HackrfGainCard : System.Windows.Controls.UserControl
    {
        public static readonly DependencyProperty DeviceProperty = DependencyProperty.Register(
            nameof(Device), typeof(DeviceInfo), typeof(HackrfGainCard), new PropertyMetadata(null, (d, _) => ((HackrfGainCard)d).UpdateVisibility()));

        public DeviceInfo? Device { get => (DeviceInfo?)GetValue(DeviceProperty); set => SetValue(DeviceProperty, value); }

        private readonly HackrfCardModel _model = new();

        public HackrfGainCard()
        {
            InitializeComponent();
            Panel.DataContext = _model;      // not the control's own DataContext: that one belongs to the tab it sits in
            UpdateVisibility();
        }

        private void UpdateVisibility() =>
            Visibility = Device != null && HackrfStages.IsHackrfIndex(Device.Index) ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Visible for every receiver but a HackRF or an SDRplay RSP (they have their own cards): hides the RTL-SDR controls (tuner AGC, gain slider...) that do nothing on it.</summary>
    public sealed class NotHackrfVisibility : IValueConverter
    {
        public static readonly NotHackrfVisibility Instance = new();

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is DeviceInfo d && (HackrfStages.IsHackrfIndex(d.Index) || SDRCrew.Web.Services.Sdrplay.SdrplayStages.IsSdrplayIndex(d.Index)) ? Visibility.Collapsed : Visibility.Visible;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }

    internal sealed class HackrfCardModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        public HackrfCardModel()
        {
            // changed in another tab: follow it (the handler is weak-free on purpose, the card lives as long as its tab)
            HackrfStages.Changed += () => Application.Current?.Dispatcher.BeginInvoke(new Action(RaiseAll));
        }

        private void RaiseAll()
        {
            foreach (var n in new[] { nameof(Amp), nameof(AntennaPower), nameof(LnaStep), nameof(VgaStep), nameof(LnaLabel), nameof(VgaLabel) })
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
        }

        public string Title => Loc.T("HackRF One · guadagno", "HackRF One · gain");
        public string AmpText => Loc.T("Amplificatore RF (+11 dB)", "RF amplifier (+11 dB)");
        public string AmpTip => Loc.T("Spento per partire. Accendilo solo per i segnali deboli: con segnali forti satura e crea falsi segnali.", "Off to start with. Turn it on only for weak signals: with strong signals it overloads and makes false signals.");
        public string LnaText => Loc.T("Guadagno IF (LNA)", "IF gain (LNA)");
        public string VgaText => Loc.T("Guadagno banda base (VGA)", "Baseband gain (VGA)");
        public string Hint => Loc.T("Si parte con IF 16 e banda base 16, alzando i due insieme. Troppo poco: il segnale si perde nel rumore. Troppo: compaiono frequenze che non esistono. Vale per tutte le schede.", "Start with IF 16 and baseband 16, raising the two together. Too little: the signal is lost in the noise. Too much: frequencies that do not exist appear. Applies to every tab.");
        public string PowerText => Loc.T("Alimenta l'antenna (5 V)", "Power the antenna (5 V)");
        public string PowerTip => Loc.T("Manda 5 V sul connettore d'antenna. Accendilo solo con un'antenna attiva o un LNA che lo richiedono: con altre antenne può rovinare qualcosa.", "Sends 5 V to the antenna connector. Turn it on only with an active antenna or an LNA that needs it: with other antennas it can damage something.");

        public bool Amp
        {
            get => HackrfStages.Amp;
            set => HackrfStages.Set(value, HackrfStages.LnaDb, HackrfStages.VgaDb, HackrfStages.AntennaPower);
        }

        public bool AntennaPower
        {
            get => HackrfStages.AntennaPower;
            set => HackrfStages.Set(HackrfStages.Amp, HackrfStages.LnaDb, HackrfStages.VgaDb, value);
        }

        /// <summary>IF gain in 8 dB steps: 0 .. 5 = 0 .. 40 dB.</summary>
        public int LnaStep
        {
            get => HackrfStages.LnaDb / 8;
            set => HackrfStages.Set(HackrfStages.Amp, Math.Clamp(value, 0, 5) * 8, HackrfStages.VgaDb, HackrfStages.AntennaPower);
        }

        /// <summary>Baseband gain in 2 dB steps: 0 .. 31 = 0 .. 62 dB.</summary>
        public int VgaStep
        {
            get => HackrfStages.VgaDb / 2;
            set => HackrfStages.Set(HackrfStages.Amp, HackrfStages.LnaDb, Math.Clamp(value, 0, 31) * 2, HackrfStages.AntennaPower);
        }

        public string LnaLabel => HackrfStages.LnaDb + " dB";
        public string VgaLabel => HackrfStages.VgaDb + " dB";
    }
}
