using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SDRCrew.Desktop.Views.Spectrum;

namespace SDRCrew.Desktop.Views.LineIn
{
    public partial class LineInView : UserControl
    {
        private readonly LineInViewModel _vm;

        public LineInView()
        {
            Resources.Add("DigitalModeName", new DigitalModeNameConverter());
            InitializeComponent();
            _vm = new LineInViewModel(Dispatcher);
            DataContext = _vm;
            _vm.RowReady += Wf.Push;
            _vm.Cleared += Wf.Clear;
            _vm.PropertyChanged += OnChanged;
            UpdateDot();
        }

        private void OnChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(LineInViewModel.IsRunning)) UpdateDot();
        }

        private void UpdateDot() => Header.StatusBrush = (Brush)FindResource(_vm.IsRunning ? "GreenBrush" : "MutedBrush");

        private void OpenDigital_Click(object sender, RoutedEventArgs e) => DigitalWindow.Open(_vm, Window.GetWindow(this));
    }
}
