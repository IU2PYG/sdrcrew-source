using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using SDRCrew.Web.Services;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Views.Adsb
{
    public partial class AdsbSettingsDialog : Window
    {
        public AdsbSettings Result { get; private set; }

        public AdsbSettingsDialog(AdsbSettings settings)
        {
            InitializeComponent();
            Result = settings;
            PortBox.Text = settings.SbsPort.ToString();
            LocatorBox.Text = settings.ReceiverLocator ?? "";
            UpdatePreview();
        }

        private void LocatorBox_TextChanged(object sender, TextChangedEventArgs e) => UpdatePreview();

        private void UpdatePreview()
        {
            if (LocatorPreview == null) return;
            var text = LocatorBox.Text.Trim();
            if (text.Length == 0) { LocatorPreview.Text = ""; return; }

            if (MaidenheadLocator.TryParse(text, out var lat, out var lon))
            {
                var inv = CultureInfo.InvariantCulture;
                LocatorPreview.Text = string.Format(inv, Res.Strings.Adsb_LocatorPreview,
                    System.Math.Abs(lat).ToString("0.0000", inv), lat >= 0 ? Res.Strings.Adsb_North : Res.Strings.Adsb_South,
                    System.Math.Abs(lon).ToString("0.0000", inv), lon >= 0 ? Res.Strings.Adsb_East : Res.Strings.Adsb_West);
            }
            else
            {
                LocatorPreview.Text = Res.Strings.Adsb_LocatorInvalid;
            }
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(PortBox.Text.Trim(), out var port) || port < 1 || port > 65535)
            {
                Fail(Res.Strings.Adsb_PortRangeError);
                return;
            }

            var locator = LocatorBox.Text.Trim().ToUpperInvariant();
            if (locator.Length > 0 && !MaidenheadLocator.TryParse(locator, out _, out _))
            {
                Fail(Res.Strings.Adsb_LocatorFormatError);
                return;
            }

            Result = new AdsbSettings
            {
                DeviceIndex = Result.DeviceIndex,      // chosen in the tab's receiver menu
                SbsPort = port,
                ReceiverLocator = locator.Length == 0 ? null : locator,
            };
            DialogResult = true;
        }

        private void Fail(string message)
        {
            ErrorText.Text = message;
            ErrorText.Visibility = Visibility.Visible;
        }
    }
}
