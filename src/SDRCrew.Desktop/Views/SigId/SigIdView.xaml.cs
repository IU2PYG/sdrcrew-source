using System;
using System.Linq;
using System.Windows.Controls;
using System.Windows.Input;

namespace SDRCrew.Desktop.Views.SigId
{
    // Identify-signal tab: search the Signal Identification Wiki (Artemis-Database) by frequency, bandwidth and features.
    public partial class SigIdView : UserControl
    {
        private readonly SigIdViewModel _vm = new();

        public SigIdView()
        {
            InitializeComponent();
            DataContext = _vm;
            var demo = System.Environment.GetEnvironmentVariable("SDRCREW_SIGIDDEMO");
            if (!string.IsNullOrEmpty(demo) && double.TryParse(demo, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mhz))
                Loaded += (_, __) => _vm.SearchFrequency(mhz);
        }

        /// <summary>Search around a frequency; the tolerance follows the width of the channel being listened to.</summary>
        public void SearchFrequency(double mhz, double bandwidthHz, SDRCrew.Web.Services.SigId.SignalMeasurement? measurement = null)
        {
            // a measured signal: search by its own bandwidth too; otherwise the tolerance follows the width of the channel being listened to
            var useBw = measurement != null && measurement.Bandwidth99Hz > 0;
            var want = Math.Max((useBw ? measurement!.Bandwidth99Hz : bandwidthHz) / 2, 1_000);
            _vm.Tol = _vm.Tolerances.FirstOrDefault(t => t.Hz >= want) ?? _vm.Tolerances[^1];
            _vm.Measured = measurement?.Describe() ?? "";
            _vm.Traits = measurement?.Traits;
            _vm.Measurement = measurement;
            _vm.Guesses = measurement == null ? null : SDRCrew.Web.Services.SigId.SignalClassifier.Shared?.Classify(measurement);
            _vm.SearchFrequency(mhz, useBw ? Math.Round(measurement!.Bandwidth99Hz / 1000, 2) : null);
        }

        private void OnArtemisLogo(object sender, MouseButtonEventArgs e)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://github.com/AresValley/Artemis-Database") { UseShellExecute = true }); }
            catch { /* no browser: nothing to do */ }
        }

        private void OnSearchKey(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            if (sender is TextBox tb) tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            _vm.SearchCommand.Execute(null);
        }
    }
}
