using System.Collections.Specialized;
using System.Windows;

namespace SDRCrew.Desktop.Views.Rtl433
{
    public partial class UnknownSignalsDialog : Window
    {
        private readonly Rtl433ViewModel _vm;

        public UnknownSignalsDialog(Rtl433ViewModel vm, bool pulseAnalyzerEnabled)
        {
            InitializeComponent();
            _vm = vm;
            SignalList.ItemsSource = vm.UnknownSignals;
            HintText.Visibility = pulseAnalyzerEnabled ? Visibility.Collapsed : Visibility.Visible;
            vm.UnknownSignals.CollectionChanged += OnChanged;
            Closed += (_, __) => vm.UnknownSignals.CollectionChanged -= OnChanged;
            UpdateEmpty();
        }

        private void OnChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateEmpty();

        private void UpdateEmpty() =>
            EmptyText.Visibility = _vm.UnknownSignals.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        private void Clear_Click(object sender, RoutedEventArgs e) => _vm.ClearUnknownSignals();
    }
}
