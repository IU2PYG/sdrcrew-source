using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Meteor
{
    public partial class MeteorView : UserControl
    {
        private readonly MeteorViewModel _vm;

        public MeteorView(ModuleManager manager)
        {
            InitializeComponent();
            _vm = new MeteorViewModel(manager, App.Services.GetRequiredService<DeviceEnumerator>(), Dispatcher);
            DataContext = _vm;
            _vm.RowReady += row => Waterfall.AddRow(row);
            _vm.PropertyChanged += OnViewModelChanged;
            UpdateStatusDot();
            if (System.Environment.GetEnvironmentVariable("SDRCREW_METEORDEMO") == "1") Loaded += (_, __) => DemoWaterfall();
        }

        private void OnLink(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); } catch { }
            e.Handled = true;
        }

        // dev aid (SDRCREW_METEORDEMO=1): a made-up waterfall with a few echoes, for screenshots
        private void DemoWaterfall()
        {
            var rnd = new System.Random(4);
            var bins = SDRCrew.Web.Services.Meteor.MeteorDetector.DisplayBins;
            var echoes = new (int Row, int Bin, int Len, float Db)[] { (40, 70, 12, 22), (120, 40, 25, 17), (200, 100, 8, 26), (300, 85, 40, 12), (330, 60, 10, 24) };
            for (var r = 0; r < 360; r++)
            {
                var row = new float[bins];
                for (var b = 0; b < bins; b++) row[b] = (float)(rnd.NextDouble() * 2.5);
                foreach (var e in echoes)
                    if (r >= e.Row && r < e.Row + e.Len)
                        for (var d = -1; d <= 1; d++) row[e.Bin + d] += e.Db * (1f - (r - e.Row) / (float)e.Len * 0.7f) / (1 + System.Math.Abs(d));
                Waterfall.AddRow(row);
            }
        }

        private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MeteorViewModel.IsLive)) UpdateStatusDot();
        }

        private void UpdateStatusDot()
        {
            if (_vm.IsLive)
            {
                StatusDot.Fill = (Brush)FindResource("GreenBrush");
                StatusDot.Effect = new DropShadowEffect { Color = Color.FromRgb(0x2e, 0xcc, 0x71), BlurRadius = 8, ShadowDepth = 0, Opacity = 0.9 };
            }
            else
            {
                StatusDot.Fill = (Brush)FindResource("MutedBrush");
                StatusDot.Effect = null;
            }
        }
    }
}
