using System;
using System.Linq;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Satellite
{
    // Satellites tab: Meteor-M weather satellite passes (predicted from the TLEs), recorded and decoded into images.
    public partial class SatelliteView : UserControl
    {
        private readonly SatelliteViewModel _vm;

        private bool _mapExpanded;

        private void SetSplit(double top)
        {
            PassTopRow.Height = new System.Windows.GridLength(top, System.Windows.GridUnitType.Star);
            PassMapRow.Height = new System.Windows.GridLength(1 - top, System.Windows.GridUnitType.Star);
        }

        // the splitter was dragged: remember the share of the height the list and trajectory take
        private void PassSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        {
            var top = PassTopRow.ActualHeight; var map = PassMapRow.ActualHeight;
            if (_vm == null || top + map < 100) return;
            _vm.PassesSplit = top / (top + map);
            SetSplit(_vm.PassesSplit);
        }

        // the map alone at full size, and back
        private void ExpandMap_Click(object sender, System.Windows.RoutedEventArgs e)
        {
            _mapExpanded = !_mapExpanded;
            PassTopRow.MinHeight = _mapExpanded ? 0 : 190;
            PassSplitter.Visibility = _mapExpanded ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
            if (_mapExpanded) { PassTopRow.Height = new System.Windows.GridLength(0); PassMapRow.Height = new System.Windows.GridLength(1, System.Windows.GridUnitType.Star); }
            else SetSplit(_vm.PassesSplit);
            ExpandMapButton.Content = _mapExpanded ? "⤡" : "⤢";
        }

        private void MapView_Checked(object sender, System.Windows.RoutedEventArgs e) { if (_vm != null) { _vm.ShowTimeline = false; _vm.ShowWaterfall = false; } }
        private void WaterfallView_Checked(object sender, System.Windows.RoutedEventArgs e) { if (_vm != null) { _vm.ShowTimeline = false; _vm.ShowWaterfall = true; } }
        private void TimelineView_Checked(object sender, System.Windows.RoutedEventArgs e) { if (_vm != null) { _vm.ShowWaterfall = false; _vm.ShowTimeline = true; } }

        public SatelliteView(ModuleManager manager)
        {
            InitializeComponent();
            _vm = new SatelliteViewModel(manager, App.Services.GetRequiredService<DeviceEnumerator>(), Dispatcher);
            DataContext = _vm;
            SetSplit(_vm.PassesSplit);
            ExpandMapButton.ToolTip = SDRCrew.Web.Loc.T("Mappa a tutta scheda (un secondo clic torna indietro)", "Map at full size (click again to go back)");
            _vm.RequestTab += i => Dispatcher.BeginInvoke(() => SatTabs.SelectedIndex = i);
            _vm.LocatorNeeded += () => Dispatcher.BeginInvoke(() => { SourceExpander.IsExpanded = true; LocatorBox.BringIntoView(); LocatorBox.Focus(); LocatorBox.SelectAll(); });

            // dev aid: SDRCREW_SATTAB=<n> starts on that sub-tab (0 passes, 1 HAM, 2 capture, 3 file, 4 results)
            if (int.TryParse(Environment.GetEnvironmentVariable("SDRCREW_SATTAB"), out var satTab)) SatTabs.SelectedIndex = satTab;
            // dev aid: SDRCREW_SATGALLERY=1 opens the results gallery
            if (Environment.GetEnvironmentVariable("SDRCREW_SATGALLERY") == "1") Loaded += (_, __) => _vm.ShowGallery = true;

            // dev aid: SDRCREW_HAMREC=<seconds> listens to the first HAM satellite that long with audio recording on, then stops
            if (int.TryParse(Environment.GetEnvironmentVariable("SDRCREW_HAMREC"), out var hamSeconds) && hamSeconds > 0)
                Loaded += async (_, __) =>
                {
                    await System.Threading.Tasks.Task.Delay(4000);
                    _vm.Ham.RecordAudio = true;
                    if (Environment.GetEnvironmentVariable("SDRCREW_HAM9600") == "1") _vm.Ham.Packet9600 = true;   // dev aid: also run the 9600 baud decoder
                    _vm.Ham.ToggleCommand.Execute(null);
                    await System.Threading.Tasks.Task.Delay(hamSeconds * 1000);
                    _vm.Ham.ToggleCommand.Execute(null);
                };

            // dev aid: SDRCREW_SATCONT=<seconds> runs a continuous STD-C capture (1-minute segments) that long, then stops
            if (int.TryParse(Environment.GetEnvironmentVariable("SDRCREW_SATCONT"), out var contSeconds) && contSeconds > 0)
                Loaded += async (_, __) =>
                {
                    await System.Threading.Tasks.Task.Delay(4000);
                    _vm.ContinuousCapture = true;
                    _vm.FreePipeline = System.Linq.Enumerable.FirstOrDefault(_vm.Pipelines, p => p.Id == "inmarsat_std_c");
                    _vm.FreeFreqText = "1537.1"; _vm.FreeRateText = "288000"; _vm.FreeMinutesText = "1";
                    _vm.FreeCaptureCommand.Execute(null);
                    await System.Threading.Tasks.Task.Delay(contSeconds * 1000);
                    _vm.StopCommand.Execute(null);
                };

            // dev aid: SDRCREW_SATTLE=1 downloads the orbital elements of every satellite (groups first) as soon as the tab is shown
            if (Environment.GetEnvironmentVariable("SDRCREW_SATTLE") == "1") Loaded += (_, __) => _vm.TleCommand.Execute(null);

            // dev aid: SDRCREW_TIMELINE=1 starts with the group-pass timeline instead of the map
            if (Environment.GetEnvironmentVariable("SDRCREW_TIMELINE") == "1") _vm.ShowTimeline = true;
            if (Environment.GetEnvironmentVariable("SDRCREW_WATERFALL") == "1") _vm.ShowWaterfall = true;

            // dev aid: SDRCREW_SATARM=1 switches automatic recording on as soon as the tab is shown
            if (Environment.GetEnvironmentVariable("SDRCREW_SATARM") == "1") Loaded += (_, __) => _vm.AutoRecord = true;

            // dev aid: SDRCREW_SATFILE=<baseband.cu8> decodes that file (LRPT 72k, 288 kS/s) as soon as the tab is shown
            if (Environment.GetEnvironmentVariable("SDRCREW_SATFILE") is { Length: > 0 } satFile)
                Loaded += (_, __) => _ = manager.Satellite.ProcessFileAsync(SDRCrew.Web.Services.Satellite.SatPipelines.Load().First(p => p.Id == "meteor_m2-x_lrpt"), "baseband", satFile, 288000, "cu8", "--dc_block");

            // dev aid: SDRCREW_SATGEO=<seconds> captures INMARSAT STD-C for that long and decodes it
            if (int.TryParse(Environment.GetEnvironmentVariable("SDRCREW_SATGEO"), out var geoSeconds) && geoSeconds > 0)
                Loaded += (_, __) => _ = manager.Satellite.RecordNowAsync(SDRCrew.Web.Services.Satellite.SatCatalog.Find("INMARSAT STD-C")!, geoSeconds);

            // dev aid: SDRCREW_SATTEST=<seconds> records that long right now (no pass needed) and decodes it
            if (int.TryParse(Environment.GetEnvironmentVariable("SDRCREW_SATTEST"), out var testSeconds) && testSeconds > 0)
                Loaded += (_, __) => _ = manager.Satellite.RecordNowAsync(SDRCrew.Web.Services.Satellite.SatCatalog.Targets[1], testSeconds);
        }
    }
}
