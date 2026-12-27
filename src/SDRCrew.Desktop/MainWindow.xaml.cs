using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Desktop.Views.Adsb;
using SDRCrew.Desktop.Views.Dab;
using SDRCrew.Desktop.Views.Dv;
using SDRCrew.Desktop.Views.Guida;
using SDRCrew.Desktop.Views.HiFi;
using SDRCrew.Desktop.Views.Info;
using SDRCrew.Desktop.Views.Radio;
using SDRCrew.Desktop.Views.Rtl433;
using SDRCrew.Desktop.Views.Scanner;
using SDRCrew.Desktop.Views.Shortwave;
using SDRCrew.Desktop.Views.Spectrum;
using SDRCrew.Web.Services;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop
{
    // One window, one tab per module. Every tab is a native WPF view, created the first time it is shown
    // and kept alive afterwards (so a module keeps running and its state survives switching tabs).
    public partial class MainWindow : Window
    {
        private sealed record ModuleTab(string Key, string Category, string Title, Func<ModuleManager, UserControl> Create);

        // Grouped for the sidebar (2.0.0 restyle) - groups are purely a navigation aid, every entry is
        // still its own independent page exactly as before; order here is display order within the group.
        private static readonly ModuleTab[] Tabs =
        {
            new("spectrum", Res.Strings.NavGroup_Reception, Res.Strings.Tab_Spectrum, m => new SpectrumView(m)),
            new("scanner", Res.Strings.NavGroup_Reception, Res.Strings.Tab_Scanner, m => new ScannerView(m)),
            new("cb", Res.Strings.NavGroup_Reception, Res.Strings.Tab_CitizenBand, m => new Views.CitizenBand.CitizenBandView(m)),
            new("milsat", Res.Strings.NavGroup_Reception, "Milsat UHF", m => new Views.Milsat.MilsatView(m)),
            new("dv", Res.Strings.NavGroup_Reception, Res.Strings.Tab_Dv, m => new DvView(m)),
            new("tetra", Res.Strings.NavGroup_Reception, "TETRA", m => new Views.Tetra.TetraView(m)),
            new("aprs", Res.Strings.NavGroup_Reception, Res.Strings.Tab_Aprs, m => new Views.Aprs.AprsView(m)),
            new("kiwi", Res.Strings.NavGroup_Reception, "KiwiSDR", _ => new Views.Kiwi.KiwiView()),
            new("linein", Res.Strings.NavGroup_Reception, "Line in", _ => new Views.LineIn.LineInView()),

            new("acars", Res.Strings.NavGroup_Aviation, Res.Strings.Tab_Acars, m => new Views.Acars.AcarsView(m)),
            new("vdl2", Res.Strings.NavGroup_Aviation, Res.Strings.Tab_Vdl, m => new Views.Vdl.VdlView(m)),
            new("hfdl", Res.Strings.NavGroup_Aviation, Res.Strings.Tab_Hfdl, m => new Views.Hfdl.HfdlView(m)),
            new("adsb", Res.Strings.NavGroup_Aviation, Res.Strings.Tab_Adsb, m => new AdsbView(m)),
            new("ais", Res.Strings.NavGroup_Aviation, Res.Strings.Tab_Ais, m => new Views.Ais.AisView(m)),
            new("vor", Res.Strings.NavGroup_Aviation, "VOR/ILS", m => new Views.Vor.VorView(m)),
            new("map", Res.Strings.NavGroup_Aviation, Res.Strings.Tab_Map, _ => new Views.Map.MapView(Views.Map.MapViewModel.Shared!)),

            new("rtl433", Res.Strings.NavGroup_Data, Res.Strings.Tab_Rtl433, m => new Rtl433View(m)),
            new("lora", Res.Strings.NavGroup_Data, Res.Strings.Tab_Lora, m => new Views.Lora.LoraView(m)),
            new("pager", Res.Strings.NavGroup_Data, Res.Strings.Tab_Pager, m => new Views.Pager.PagerView(m)),
            new("satellite", Res.Strings.NavGroup_Data, Res.Strings.Tab_Satellite, m => new Views.Satellite.SatelliteView(m)),
            new("sonde", Res.Strings.NavGroup_Data, Res.Strings.Tab_Sonde, m => new Views.Sonde.SondeView(m)),
            new("meteor", Res.Strings.NavGroup_Data, "Meteor scatter", m => new Views.Meteor.MeteorView(m)),
            new("sigid", Res.Strings.NavGroup_Data, SDRCrew.Web.Loc.T("Identifica segnale", "Identify signal"), _ => new Views.SigId.SigIdView()),
            new("diary", Res.Strings.NavGroup_Data, SDRCrew.Web.Loc.T("Diario", "Diary"), _ => new Views.Diary.DiaryView()),

            new("radio", Res.Strings.NavGroup_Music, Res.Strings.Tab_Radio, m => new RadioView(m)),
            new("dab", Res.Strings.NavGroup_Music, Res.Strings.Tab_Dab, m => new DabView(m)),
            new("shortwave", Res.Strings.NavGroup_Music, Res.Strings.Tab_Shortwave, m => new ShortwaveView(m)),
            new("drm", Res.Strings.NavGroup_Music, "DRM", m => new Views.Drm.DrmView(m)),

            new("dxnews", Res.Strings.NavGroup_Other, "DX News", _ => new Views.Online.DxNewsView()),
            new("cluster", Res.Strings.NavGroup_Other, "DX Cluster", _ => new Views.Online.ClusterView()),
            new("dxcalendar", Res.Strings.NavGroup_Other, SDRCrew.Web.Loc.T("Calendario DX", "DX calendar"), _ => new Views.Online.DxCalendarView()),
            new("contest", Res.Strings.NavGroup_Other, SDRCrew.Web.Loc.T("Calendario contest", "Contest calendar"), _ => new Views.Online.ContestView()),
            new("worldclock", Res.Strings.NavGroup_Other, SDRCrew.Web.Loc.T("Orologio mondiale", "World clock"), _ => new Views.Online.WorldClockView()),
            new("swl", Res.Strings.NavGroup_Other, SDRCrew.Web.Loc.T("Strumenti SWL", "SWL tools"), _ => new Views.Online.SwlToolsView()),
            new("sources", Res.Strings.NavGroup_Other, SDRCrew.Web.Loc.T("Sorgenti", "Sources"), _ => new Views.Sources.SourcesView()),
            new("hifi", Res.Strings.NavGroup_Other, Res.Strings.Tab_HiFi, _ => new HiFiView()),
            new("guida", Res.Strings.NavGroup_Other, Res.Strings.Tab_Guida, _ => new GuidaView()),
            new("info", Res.Strings.NavGroup_Other, Res.Strings.Tab_Info, _ => new InfoView()),
            new("credits", Res.Strings.NavGroup_Other, "Credits", _ => new Views.Credits.CreditsView()),
        };

        private readonly ModuleManager _manager;
        private readonly Dictionary<string, UserControl> _views = new();
        private Velopack.UpdateInfo? _pendingUpdate;
        private ListCollectionView _tabsView = null!;

        // With Windows display scaling at 125-150% the usable screen is smaller in WPF units than the fixed 1400x900 design size:
        // the window would hang off the top/bottom. Shrink it to the work area (the screen minus the taskbar) and centre it.
        private void FitToWorkArea()
        {
            try
            {
                var wa = SystemParameters.WorkArea;   // device-independent units, already scaled for the display
                Width = Math.Min(Width, wa.Width);
                Height = Math.Min(Height, wa.Height);
                MinWidth = Math.Min(MinWidth, wa.Width);
                MinHeight = Math.Min(MinHeight, wa.Height);
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = wa.Left + (wa.Width - Width) / 2;
                Top = wa.Top + (wa.Height - Height) / 2;
            }
            catch { }
        }

        public MainWindow()
        {
            _manager = App.Services.GetRequiredService<ModuleManager>();
            // created now (not with its tab) so APRS stations heard before the map is first opened are kept
            // same for the ACARS / VDL2 / HFDL positions the tabs and the map draw
            Infrastructure.AirPlotHub.Shared = new Infrastructure.AirPlotHub(_manager, Dispatcher);
            Infrastructure.DscHub.Start(Dispatcher, _manager);
            Views.Map.MapViewModel.Shared = new Views.Map.MapViewModel(_manager, Dispatcher);
            SDRCrew.Web.Services.DongleLossTracker.Hint += (title, text) => Infrastructure.ToastNotifier.Show(title, text);
            _manager.Satellite.Notify += (title, text) => { Infrastructure.ToastNotifier.Show(title, text); SDRCrew.Web.Services.Events.EventHub.Publish("satellite/pass", title, text); };
            InitializeComponent();
            FitToWorkArea();

            // A tab asked for a dongle that another tab is using: say so and let the user decide (instead of a bare error).
            _manager.ResolveBusyDevice = (device, holder, requester) => Dispatcher.Invoke(() =>
                // a start asked from the phone cannot answer a question shown on the PC: the other reception is stopped
                Infrastructure.RemoteListen.PhoneJustStarted ||
                Controls.AppMessageBox.Show(this,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, Res.Strings.Busy_Text, device, ModuleName(holder), ModuleName(requester)),
                    Res.Strings.Busy_Title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes);

            // Grouped-by-category sidebar list, still backed by the same flat Tabs array (lazy view
            // creation/caching in TabStrip_SelectionChanged is untouched) - grouping/filtering never
            // reorders Tabs itself, so index-based lookups (SDRCREW_TAB below) stay valid.
            _tabsView = (ListCollectionView)CollectionViewSource.GetDefaultView(Tabs);
            _tabsView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ModuleTab.Category)));
            TabStrip.ItemsSource = _tabsView;
            TabStrip.SelectedIndex = 0;

            // The menu groups remember their open/closed state like the cards do (Infrastructure.PanelState). On a first run every group starts
            // closed except the one holding the page that is showing, so the selected entry is not hidden.
            TabStrip.AddHandler(System.Windows.Controls.Primitives.ToggleButton.CheckedEvent, new RoutedEventHandler(NavGroupToggled));
            TabStrip.AddHandler(System.Windows.Controls.Primitives.ToggleButton.UncheckedEvent, new RoutedEventHandler(NavGroupToggled));
            Loaded += (_, __) => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RestoreNavGroups));

            var ver = System.Reflection.Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false) is [System.Reflection.AssemblyInformationalVersionAttribute iv, ..] ? iv.InformationalVersion.Split('+')[0] : "";
            if (ver.Length > 0) { Title = "SDRCrew " + ver; TopBarVersionText.Text = "v" + ver; }
            void Tick()
            {
                var now = DateTime.Now; var utc = DateTime.UtcNow;
                LocalTimeRun.Text = now.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
                UtcTimeRun.Text = utc.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            }
            Ticker.Provider = () => Infrastructure.StatusSummary.Build(_manager);
            Tick();
            new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, __) => Tick(), Dispatcher).Start();

            _ = CheckForUpdateAsync();
            _ = Infrastructure.RemoteListen.StartIfEnabledAsync();
            // dev aid: SDRCREW_CMD="<sentence>" runs that command a few seconds after start
            if (Environment.GetEnvironmentVariable("SDRCREW_CMD") is { Length: > 0 } devCmd)
                Loaded += async (_, __) => { await System.Threading.Tasks.Task.Delay(4000); RunCommandText(devCmd); };
            if (Environment.GetEnvironmentVariable("SDRCREW_VOICEDEMO") == "1")   // dev aid: shows the voice sheet in its "listening" state
                Loaded += async (_, __) => { await System.Threading.Tasks.Task.Delay(3000); VoiceShow("🎤", SDRCrew.Web.Loc.T("Ti ascolto…", "Listening…"), SDRCrew.Web.Loc.T("Per esempio: «ascolta 145.500 fm», «avvia», «identifica»", "For example: \"tune 145.500 fm\", \"start\", \"identify\""), true); VoicePulseScale.ScaleX = VoicePulseScale.ScaleY = 0.85; };
            if (Environment.GetEnvironmentVariable("SDRCREW_MUTUALSHOT") is { Length: > 0 } mutualShot)   // dev aid: opens the mutual-visibility window for the first satellite with a stored orbit and saves its picture
                Loaded += async (_, __) =>
                {
                    await System.Threading.Tasks.Task.Delay(3000);
                    var t = SDRCrew.Web.Services.Satellite.SatCatalog.Targets.FirstOrDefault(x => !x.IsGeo && SDRCrew.Web.Services.Satellite.SatelliteEngine.TleAge(x) is { } a && a.TotalDays < 30);
                    if (t == null) return;
                    var w = new Views.Satellite.MutualVisibilityWindow(new SDRCrew.Web.Services.Satellite.SatelliteEngine(), t, "45.46, 9.19") { Owner = this };
                    w.Show(); w.RunDemo("JN61", mutualShot);
                };
            MicButton.ToolTip = SDRCrew.Web.Loc.T("Comando vocale", "Voice command");

            // the one-time "Aiutaci a crescere" question (anonymous usage count), then today's ping if the user agreed
            Loaded += async (_, __) =>
            {
                await App.SplashDone;   // no question while the splash screen covers the window
                await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Infrastructure.HelpUs.Run(this);
                _ = Infrastructure.UsageStats.SendIfDueAsync();
                _ = Infrastructure.SigIdUpdateCheck.RunAsync(this);
                _ = Infrastructure.EibiUpdateCheck.RunAsync(this);
            };

            // UI-test hook: SDRCREW_SHOT=<file.png> renders the window's visual tree to that file every 2 s (works when the
            // window is covered, minimised or the screen is off, where a screen/PrintWindow capture comes out blank).
            // SDRCREW_TAB=<key> starts on that tab.
            var tab = Environment.GetEnvironmentVariable("SDRCREW_TAB");
            if (!string.IsNullOrEmpty(tab))
            {
                var i = Array.FindIndex(Tabs, t => t.Key == tab);
                if (i >= 0) TabStrip.SelectedIndex = i;
            }
            // SDRCREW_TAB2=<key>: 15 s later, switch to that tab too (with SDRCREW_AUTOSTART=1 this starts a second receiver)
            var tab2 = Environment.GetEnvironmentVariable("SDRCREW_TAB2");
            if (!string.IsNullOrEmpty(tab2))
            {
                var t2 = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(15) };
                t2.Tick += (_, __) => { t2.Stop(); var i = Array.FindIndex(Tabs, t => t.Key == tab2); if (i >= 0) TabStrip.SelectedIndex = i; };
                t2.Start();
            }
            // SDRCREW_THEME_SWITCH=<dark|light|system>: 12 s later change the theme live (what the settings dialog does, without saving)
            var themeSwitch = Environment.GetEnvironmentVariable("SDRCREW_THEME_SWITCH");
            if (!string.IsNullOrEmpty(themeSwitch))
            {
                var ts = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(12) };
                ts.Tick += (_, __) => { ts.Stop(); Infrastructure.ThemeSettings.Apply(themeSwitch); };
                ts.Start();
            }
            // SDRCREW_PANEL_TOGGLE=1: 10 s in, flip the first card of the page on screen (what a click on its arrow does) - to check the saving
            if (Environment.GetEnvironmentVariable("SDRCREW_PANEL_TOGGLE") == "1")
            {
                var pt = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(10) };
                pt.Tick += (_, __) =>
                {
                    pt.Stop();
                    static System.Windows.Controls.Expander? First(DependencyObject d)
                    {
                        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
                        {
                            var c = VisualTreeHelper.GetChild(d, i);
                            if (c is System.Windows.Controls.Expander e) return e;
                            if (First(c) is { } f) return f;
                        }
                        return null;
                    }
                    if (NativeHost.Content is DependencyObject root && First(root) is { } ex) ex.IsExpanded = !ex.IsExpanded;
                };
                pt.Start();
            }
            // SDRCREW_AUDIT=<w>x<h>:<folder>: layout check of every tab at that window size (see MainWindow.Audit.cs)
            if (Environment.GetEnvironmentVariable("SDRCREW_AUDIT") is { Length: > 0 } auditSpec) Loaded += (_, __) => StartLayoutAudit(auditSpec);
            var shot = Environment.GetEnvironmentVariable("SDRCREW_SHOT");
            if (!string.IsNullOrEmpty(shot))
            {
                var timer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, __) =>
                {
                    try
                    {
                        var w = (int)ActualWidth; var h = (int)ActualHeight;
                        if (w < 10 || h < 10) return;
                        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                        bmp.Render((Visual)Content);
                        var enc = new PngBitmapEncoder();
                        enc.Frames.Add(BitmapFrame.Create(bmp));
                        using var f = System.IO.File.Create(shot + ".tmp");
                        enc.Save(f);
                        f.Close();
                        System.IO.File.Move(shot + ".tmp", shot, true);
                    }
                    catch (Exception ex) { try { System.IO.File.WriteAllText(shot + ".err", ex.ToString()); } catch { } }
                }, Dispatcher);
                timer.Start();
            }
        }

        // What the sidebar calls a module, for messages that name it.
        internal static string ModuleName(SDRCrew.Web.Models.ModuleKind kind) => kind switch
        {
            SDRCrew.Web.Models.ModuleKind.Spectrum => Res.Strings.Tab_Spectrum,
            SDRCrew.Web.Models.ModuleKind.Shortwave => Res.Strings.Tab_Shortwave,
            SDRCrew.Web.Models.ModuleKind.CitizenBand => Res.Strings.Tab_CitizenBand,
            SDRCrew.Web.Models.ModuleKind.Milsat => "Milsat UHF",
            SDRCrew.Web.Models.ModuleKind.Ham => "HAM",
            SDRCrew.Web.Models.ModuleKind.Adsb => Res.Strings.Tab_Adsb,
            SDRCrew.Web.Models.ModuleKind.Ais => Res.Strings.Tab_Ais,
            SDRCrew.Web.Models.ModuleKind.Vor => "VOR/ILS",
            SDRCrew.Web.Models.ModuleKind.Meteor => "Meteor scatter",
            SDRCrew.Web.Models.ModuleKind.Tetra => "TETRA",
            SDRCrew.Web.Models.ModuleKind.Acars => Res.Strings.Tab_Acars,
            SDRCrew.Web.Models.ModuleKind.Aprs => Res.Strings.Tab_Aprs,
            SDRCrew.Web.Models.ModuleKind.Vdl2 => Res.Strings.Tab_Vdl,
            SDRCrew.Web.Models.ModuleKind.Pager => Res.Strings.Tab_Pager,
            SDRCrew.Web.Models.ModuleKind.Sonde => Res.Strings.Tab_Sonde,
            SDRCrew.Web.Models.ModuleKind.Lora => Res.Strings.Tab_Lora,
            SDRCrew.Web.Models.ModuleKind.Hfdl => Res.Strings.Tab_Hfdl,
            SDRCrew.Web.Models.ModuleKind.Drm => "DRM",
            SDRCrew.Web.Models.ModuleKind.Satellite => Res.Strings.Tab_Satellite,
            SDRCrew.Web.Models.ModuleKind.Rtl433 => Res.Strings.Tab_Rtl433,
            SDRCrew.Web.Models.ModuleKind.Radio => Res.Strings.Tab_Radio,
            SDRCrew.Web.Models.ModuleKind.Dab => Res.Strings.Tab_Dab,
            SDRCrew.Web.Models.ModuleKind.DigitalVoice => Res.Strings.Tab_Dv,
            SDRCrew.Web.Models.ModuleKind.Scanner => Res.Strings.Tab_Scanner,
            var k => k.ToString(),
        };

        private bool _navApplying;

        private string? NavGroupKey(System.Windows.Controls.Primitives.ToggleButton t)
        {
            if (t.DataContext is not CollectionViewGroup g) return null;
            var i = _tabsView.Groups?.IndexOf(g) ?? -1;
            return i < 0 ? null : "MainWindow.NavGroup#" + i;
        }

        // The group headers are in the list's template: walk the tree once the window is up and put each one in its saved state.
        private void RestoreNavGroups()
        {
            void Walk(DependencyObject d)
            {
                for (var i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
                {
                    var c = VisualTreeHelper.GetChild(d, i);
                    if (c is System.Windows.Controls.Primitives.ToggleButton { Name: "GroupToggle" } t && !Equals(t.Tag, "restored"))
                    {
                        t.Tag = "restored";
                        if (NavGroupKey(t) is { } key)
                        {
                            var holdsSelection = t.DataContext is CollectionViewGroup g && TabStrip.SelectedItem != null && g.Items.Contains(TabStrip.SelectedItem);
                            _navApplying = true;
                            try { t.IsChecked = Infrastructure.PanelState.Get(key) ?? holdsSelection; }
                            finally { _navApplying = false; }
                        }
                    }
                    else Walk(c);
                }
            }
            Walk(TabStrip);
        }

        private void NavGroupToggled(object sender, RoutedEventArgs e)
        {
            if (_navApplying || e.OriginalSource is not System.Windows.Controls.Primitives.ToggleButton { Name: "GroupToggle", Tag: "restored" } t) return;
            if (NavGroupKey(t) is { } key) Infrastructure.PanelState.Set(key, t.IsChecked == true);
        }

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            new Views.Settings.SettingsDialog { Owner = this }.ShowDialog();
        }

        /// <summary>Opens the Identify-signal tab and searches the given frequency (called by the SDR tab's Identifica button).</summary>
        /// <summary>Switches to the tab with this key (the tab list is the one above).</summary>
        public void ShowTab(string key)
        {
            var i = Array.FindIndex(Tabs, t => t.Key == key);
            if (i >= 0) TabStrip.SelectedIndex = i;
        }

        /// <summary>The view model behind a tab; with <paramref name="create"/> a tab never opened is opened now (the phone page asked for it).</summary>
        public object? TabModel(string key, bool create)
        {
            if (!_views.ContainsKey(key) && create) ShowTab(key);
            return _views.TryGetValue(key, out var v) ? v.DataContext : null;
        }

        /// <summary>Opens the SDR tab on a frequency (and a mode, when one is given): used by the signal database.</summary>
        public void TuneSdr(long hz, SDRCrew.Web.Models.DemodMode? mode)
        {
            ShowTab("spectrum");
            if (_views.TryGetValue("spectrum", out var v) && v is Views.Spectrum.SpectrumView sv) sv.TuneFromElsewhere(hz, mode);
        }

        public void ShowSignalId(double mhz, double bandwidthHz, SDRCrew.Web.Services.SigId.SignalMeasurement? measurement = null)
        {
            var i = Array.FindIndex(Tabs, t => t.Key == "sigid");
            if (i < 0) return;
            TabStrip.SelectedIndex = i;
            (_views.TryGetValue("sigid", out var v) ? v as Views.SigId.SigIdView : null)?.SearchFrequency(mhz, bandwidthHz, measurement);
        }

        // the list sits inside a scrolling panel but swallows the wheel itself: pass it on, so the wheel scrolls the list of tabs
        private void TabStrip_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
        {
            TabStripScroll.ScrollToVerticalOffset(TabStripScroll.VerticalOffset - e.Delta);
            e.Handled = true;
        }

        private void TabStrip_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (TabStrip.SelectedItem is not ModuleTab tab) return;
            if (!_views.TryGetValue(tab.Key, out var view))
            {
                // Re-assert the chosen UI culture right before building a new view: something
                // between startup and the user's first click resets Thread.CurrentThread.CurrentUICulture
                // back to the OS locale on this thread (DefaultThreadCurrentUICulture is untouched, so
                // new threads are unaffected - only this one drifts), which would otherwise make every
                // view built after the first one silently fall back to the neutral (Italian) resx.
                Infrastructure.LanguageSettings.ApplyAtStartup();
                _views[tab.Key] = view = tab.Create(_manager);
                // dev aid: SDRCREW_DEMO=1 fills the AIS / ACARS tabs with made-up data
                if (Environment.GetEnvironmentVariable("SDRCREW_DEMO") == "1")
                {
                    (view as Views.Ais.AisView)?.LoadDemo();
                    (view as Views.Acars.AcarsView)?.LoadDemo();
                    (view as Views.Aprs.AprsView)?.LoadDemo();
                    (view as Views.Vdl.VdlView)?.LoadDemo();
                    (view as Views.Pager.PagerView)?.LoadDemo();
                    (view as Views.Map.MapView)?.LoadDemo();
                    (view as Views.Sonde.SondeView)?.LoadDemo();
                    (view as Views.Lora.LoraView)?.LoadDemo();
                    (view as Views.Hfdl.HfdlView)?.LoadDemo();
                    (view as Views.Tetra.TetraView)?.LoadDemo();
                }
            }
            NativeHost.Content = view;
        }

        // Runs once per launch, in the background: a no-op when not installed via Velopack (dev builds) or when no
        // update source is configured yet, so this is always safe to call. Just lights up the header pill - the user
        // opens the dialog (and so starts the actual download) by clicking it, never automatically.
        private async Task CheckForUpdateAsync()
        {
            // dev aid: SDRCREW_FAKE_UPDATE=1 lights the pill without a real update (to see how it looks)
            if (Environment.GetEnvironmentVariable("SDRCREW_FAKE_UPDATE") == "1")
            {
                UpdateText.Text = Res.Strings.MainWindow_UpdateAvailable + " \u00b7 v9.9.9";
                UpdatePill.Visibility = Visibility.Visible;
                return;
            }
            var info = await UpdateService.CheckAsync();
            if (info == null) return;
            _pendingUpdate = info;
            UpdateText.Text = Res.Strings.MainWindow_UpdateAvailable + " · v" + info.TargetFullRelease.Version;
            UpdatePill.Visibility = Visibility.Visible;
        }

        private void UpdatePill_Click(object sender, MouseButtonEventArgs e)
        {
            if (_pendingUpdate == null) return;
            new UpdateDialog(_pendingUpdate) { Owner = this }.ShowDialog();
        }

        private static void OpenLink(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { /* best effort - e.g. no default browser/mail client configured */ }
        }

        private void WebLink_Click(object sender, RoutedEventArgs e) => OpenLink(Infrastructure.ContactInfo.WebsiteUrl);
        private void QrzLink_Click(object sender, RoutedEventArgs e) => OpenLink(Infrastructure.ContactInfo.QrzUrl);
        private void EmailLink_Click(object sender, RoutedEventArgs e) => OpenLink(Infrastructure.ContactInfo.EmailMailto);
        private void BloggerLink_Click(object sender, RoutedEventArgs e) => OpenLink(Infrastructure.ContactInfo.BloggerUrl);
        private void KofiLink_Click(object sender, RoutedEventArgs e) => OpenLink(Infrastructure.ContactInfo.KofiUrl);
        private void PaypalLink_Click(object sender, RoutedEventArgs e) => OpenLink(Infrastructure.ContactInfo.PaypalUrl);
        private void FacebookLink_Click(object sender, RoutedEventArgs e) => OpenLink(Infrastructure.ContactInfo.FacebookUrl);
        private void YoutubeLink_Click(object sender, RoutedEventArgs e) => OpenLink(Infrastructure.ContactInfo.YoutubeUrl);
        private void BmcLink_Click(object sender, RoutedEventArgs e) => OpenLink(Infrastructure.ContactInfo.BuyMeACoffeeUrl);

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            var q = SearchBox.Text.Trim();
            _tabsView.Filter = q.Length == 0 ? null : o => ((ModuleTab)o).Title.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0;
        }

        // ----- voice command (top-bar microphone): a full-window sheet like a phone's voice search; the sentence goes to the SDR tab's receiver whatever tab is showing -----
        private Infrastructure.VoiceCapture? _voice;
        private bool _voiceCancelled, _voiceBusy;
        private int _voiceSession;

        /// <summary>Runs a sentence on the SDR receiver (creating the SDR tab first if it was never opened); returns what was understood.</summary>
        public string RunCommandText(string text)
        {
            if (text.Trim().Length == 0) return "";
            if (Infrastructure.RemoteListen.Radio == null) ShowTab("spectrum");   // building the tab creates its receiver
            var vm = Infrastructure.RemoteListen.Radio;
            return vm == null ? SDRCrew.Web.Loc.T("Il ricevitore SDR non è disponibile.", "The SDR receiver is not available.") : vm.Execute(text);
        }

        /// <summary>Builds the DMR / digital voice tab's receiver if it was never opened (the phone page asked for it).</summary>
        public void EnsureDvTab()
        {
            if (Infrastructure.RemoteListen.Dv == null) ShowTab("dv");
        }

        private void VoiceShow(string glyph, string title, string sub, bool listening)
        {
            VoiceOverlay.Visibility = Visibility.Visible;
            VoiceGlyph.Text = glyph; VoiceTitle.Text = title; VoiceSub.Text = sub;
            if (!listening) VoicePulseScale.ScaleX = VoicePulseScale.ScaleY = 0.62;
            VoiceOverlay.Focus();
        }

        private async void VoiceClose(int afterMs, int session)
        {
            if (afterMs > 0) await System.Threading.Tasks.Task.Delay(afterMs);
            if (session == _voiceSession && _voice == null) VoiceOverlay.Visibility = Visibility.Collapsed;
        }

        private void VoiceOverlay_Click(object sender, MouseButtonEventArgs e) { if (_voice != null) VoiceCancel(); else if (!_voiceBusy) VoiceOverlay.Visibility = Visibility.Collapsed; }
        private void VoiceCard_Click(object sender, MouseButtonEventArgs e) => e.Handled = true;
        private void VoiceMic_Click(object sender, MouseButtonEventArgs e) { e.Handled = true; _voice?.Stop(); }   // tap the big mic = I am done speaking
        private void VoiceOverlay_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Escape) { e.Handled = true; if (_voice != null) VoiceCancel(); else if (!_voiceBusy) VoiceOverlay.Visibility = Visibility.Collapsed; } }
        private void VoiceCancel() { _voiceCancelled = true; _voice?.Stop(); }

        private async void Mic_Click(object sender, RoutedEventArgs e)
        {
            if (_voice != null || _voiceBusy) return;
            var session = ++_voiceSession;
            var whisper = SDRCrew.Web.Services.Whisper.WhisperEngine.Ready;
            if (!whisper && SDRCrew.Web.Services.Whisper.WhisperEngine.EngineAvailable)
            {
                // The engine ships with the program, the language model does not: offer to fetch it right here.
                var mb = SDRCrew.Web.Services.Whisper.WhisperEngine.Current.Size / 1048576;
                var yes = Controls.AppMessageBox.Show(this,
                    SDRCrew.Web.Loc.T($"Per i comandi vocali serve il modello linguistico di Whisper ({mb} MB, si scarica una volta sola). Scaricarlo ora?",
                                      $"Voice commands need the Whisper language model ({mb} MB, downloaded once). Download it now?"),
                    "SDRCrew", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
                if (!yes) return;
                _voiceBusy = true;
                try
                {
                    VoiceShow("⬇", SDRCrew.Web.Loc.T("Scarico il modello…", "Downloading the model…"), "0%", false);
                    await SDRCrew.Web.Services.Whisper.WhisperEngine.DownloadModelAsync(new Progress<double>(p => VoiceSub.Text = (int)(p * 100) + "%"));
                    whisper = true;
                }
                catch (Exception ex)
                {
                    VoiceShow("⚠", SDRCrew.Web.Loc.T("Download non riuscito", "Download failed"), ex.Message, false);
                    VoiceClose(5000, session);
                }
                finally { _voiceBusy = false; }
                if (!whisper) return;
                VoiceOverlay.Visibility = Visibility.Collapsed;
            }
            if (!whisper)
            {
                VoiceShow("⚠", SDRCrew.Web.Loc.T("Serve Whisper", "Whisper is needed"),
                    SDRCrew.Web.Loc.T("Motore Whisper non incluso in questa installazione.", "The Whisper engine is not part of this installation."), false);
                VoiceClose(4000, session); return;
            }
            if (!Infrastructure.VoiceCapture.HasMicrophone)
            {
                VoiceShow("⚠", SDRCrew.Web.Loc.T("Nessun microfono trovato", "No microphone found"), "", false);
                VoiceClose(3000, session); return;
            }

            var done = new System.Threading.Tasks.TaskCompletionSource<short[]>();
            try
            {
                _voiceCancelled = false;
                _voice = new Infrastructure.VoiceCapture();
                _voice.Finished += pcm => done.TrySetResult(pcm);
                _voice.Level += rms => VoicePulseScale.ScaleX = VoicePulseScale.ScaleY = 0.62 + Math.Min(0.38, rms * 6);
                _voice.Start();
            }
            catch (Exception ex)
            {
                _voice?.Dispose(); _voice = null;
                VoiceShow("⚠", SDRCrew.Web.Loc.T("Microfono non utilizzabile", "Microphone not usable"), ex.Message, false);
                VoiceClose(4000, session); return;
            }

            VoiceShow("🎤", SDRCrew.Web.Loc.T("Ti ascolto…", "Listening…"), SDRCrew.Web.Loc.T("Per esempio: «ascolta 145.500 fm», «avvia», «identifica»", "For example: \"tune 145.500 fm\", \"start\", \"identify\""), true);
            var pcm = await done.Task;
            _voice.Dispose(); _voice = null;
            if (_voiceCancelled) { VoiceOverlay.Visibility = Visibility.Collapsed; return; }
            if (pcm.Length < 16000 / 4) { VoiceShow("🎤", SDRCrew.Web.Loc.T("Non ho sentito nulla", "I heard nothing"), SDRCrew.Web.Loc.T("Premi il microfono e riprova.", "Press the microphone and try again."), false); VoiceClose(2500, session); return; }

            _voiceBusy = true;
            VoiceShow("…", SDRCrew.Web.Loc.T("Capisco cosa hai detto…", "Working out what you said…"), "", false);
            try
            {
                var lang = SDRCrew.Web.Services.Whisper.WhisperEngine.AppLanguageCode;   // commands follow the program language, never the Transcription box setting
                var prompt = SDRCrew.Web.Loc.Code == "fr"
                    ? "écoute 118.1 am, syntonise 145,500 fm, tune 7.074 usb, cherche la bande des 2 mètres, 40 mètres, démarre, arrête, identifie, avertis-moi."
                    : SDRCrew.Web.Loc.Code == "de"
                    ? "höre 118.1 am, stimme 145,500 fm ab, tune 7.074 usb, suche im 2-Meter-Band, 40 Meter, starte, stoppe, identifiziere, benachrichtige mich."
                    : SDRCrew.Web.Loc.Code == "es"
                    ? "escucha 118.1 am, sintoniza 145,500 fm, tune 7.074 usb, busca la banda de 2 metros, 40 metros, inicia, para, identifica, avísame."
                    : SDRCrew.Web.Loc.Code == "pt"
                    ? "ouça 118.1 am, sintonize 145,500 fm, tune 7.074 usb, procure na faixa de 2 metros, 40 metros, inicie, pare, identifique, avise-me."
                    : SDRCrew.Web.Loc.Italian
                    ? "ascolta 118.1 am, sintonizza 145.500 fm, tune 7.074 usb, cerca segnali sui 2 metri, 40 metri, avvia, ferma, identifica, avvisami."
                    : "tune 118.1 am, listen 145.500 fm, tune 7.074 usb, search the 2 meter band, 40 meters, start, stop, identify, alert me.";
                var r = await SDRCrew.Web.Services.Whisper.WhisperEngine.TranscribeAsync(pcm, 16000, lang, false, default, prompt);
                var text = (r?.Text ?? "").Trim().Trim('.', '!', '?', ' ');
                if (text.Length == 0) { VoiceShow("🎤", SDRCrew.Web.Loc.T("Non ho capito la voce", "I could not make out the speech"), "", false); VoiceClose(2500, session); return; }
                var note = RunCommandText(text);
                var ok = SDRCrew.Web.Services.Assistant.CommandParser.Parse(text).Kind != SDRCrew.Web.Services.Assistant.CommandKind.None;
                VoiceShow(ok ? "✓" : "?", "«" + text + "»", note, false);
                VoiceClose(ok ? 2200 : 4000, session);
            }
            catch (Exception ex) { VoiceShow("⚠", SDRCrew.Web.Loc.T("Riconoscimento non riuscito", "Recognition failed"), ex.Message, false); VoiceClose(4000, session); }
            finally { _voiceBusy = false; }
        }

        // F11: the map takes the whole screen (no title bar, no top bar, no sidebar); F11 or Esc brings everything back
        private bool _fullscreen; private WindowState _stateBefore; private WindowStyle _styleBefore; private ResizeMode _resizeBefore;
        private void SetMapFullscreen(bool on)
        {
            if (on == _fullscreen) return;
            _fullscreen = on;
            if (on) { _stateBefore = WindowState; _styleBefore = WindowStyle; _resizeBefore = ResizeMode; WindowState = WindowState.Normal; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; WindowState = WindowState.Maximized; }
            else { WindowStyle = _styleBefore; ResizeMode = _resizeBefore; WindowState = _stateBefore; }
            TopBar.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            Sidebar.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            SidebarColumn.Width = on ? new GridLength(0) : new GridLength(232);
            (NativeHost.Content as Views.Map.MapView)?.SetFullscreen(on);
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F11 && (_fullscreen || NativeHost.Content is Views.Map.MapView)) { SetMapFullscreen(!_fullscreen); e.Handled = true; return; }
            if (e.Key == Key.Escape && _fullscreen) { SetMapFullscreen(false); e.Handled = true; return; }
            if (e.Key != Key.K || Keyboard.Modifiers != ModifierKeys.Control) return;
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
    }
}
