using System.Windows;
using SDRCrew.Desktop.Views.Radio;

namespace SDRCrew.Desktop.Views.Spectrum
{
    // The decoders' own window (opened from the SDR tab or from the KiwiSDR tab). It is bound to DigitalHub, which holds the decoders, the log, the
    // statistics and the map and listens to one receiver at a time: the one that opened (or last re-opened) the window.
    public partial class DigitalWindow : Window
    {
        private static DigitalWindow? _open;
        private readonly DigitalHub _hub;

        /// <summary>Opens the window for <paramref name="source"/>, or, when it is already open, points it at that receiver and brings it forward.</summary>
        public static void Open(IDecodeSource source, Window? owner)
        {
            var hub = DigitalHub.Shared;
            if (_open is { IsLoaded: true } w)
            {
                hub.SetSource(source);
                if (hub.DisplayMode == SdrDisplayMode.Spettro) hub.DisplayMode = SdrDisplayMode.Digitale;
                w.Activate();
                return;
            }
            hub.SetSource(source);
            _open = new DigitalWindow(hub) { Owner = owner };
            _open.Show();
        }

        public DigitalWindow(DigitalHub hub)
        {
            Resources.Add("InverseBool", new InverseBoolConverter());
            Resources.Add("DigitalModeName", new DigitalModeNameConverter());
            Resources.Add("NullToVisibility", new NullToVisibilityConverter());
            Resources.Add("NullToVisibilityInverse", new NullToVisibilityConverter { Invert = true });
            InitializeComponent();
            _hub = hub;
            DataContext = hub;
            ModeSearchHint.Text = SDRCrew.Web.Loc.T("Cerca un modo…", "Search a mode…");
            // UI-test hook: with SDRCREW_SHOT=<file.png> this window is rendered to <file.png>.modi.png every 2 s (see MainWindow)
            if (System.Environment.GetEnvironmentVariable("SDRCREW_SHOT") is { Length: > 0 } shotBase)
            {
                var t = new System.Windows.Threading.DispatcherTimer(System.TimeSpan.FromSeconds(2), System.Windows.Threading.DispatcherPriority.Background, (_, __) =>
                {
                    try
                    {
                        var w = (int)ActualWidth; var h = (int)ActualHeight;
                        if (w < 10 || h < 10) return;
                        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                        bmp.Render((System.Windows.Media.Visual)Content);
                        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                        using var f = System.IO.File.Create(shotBase + ".modi.tmp");
                        enc.Save(f); f.Close();
                        System.IO.File.Move(shotBase + ".modi.tmp", shotBase + ".modi.png", true);
                    }
                    catch { }
                }, Dispatcher);
                t.Start();
            }
            ModiOutput.TextChanged += (_, __) => ModiOutput.ScrollToEnd();
            ModiOutputA.TextChanged += (_, __) => ModiOutputA.ScrollToEnd();
            ModiOutputB.TextChanged += (_, __) => ModiOutputB.ScrollToEnd();
            Loaded += (_, __) => { if (_hub.DisplayMode == SdrDisplayMode.Spettro) _hub.DisplayMode = SdrDisplayMode.Digitale; };
            // closing the window stops the decoders and puts the receiver's mode and bandwidth back as they were
            Closed += (_, __) => { _hub.WindowClosed(); _open = null; };
            // the "when" column ("3 min") and the map's ages move on with the clock
            var tick = new System.Windows.Threading.DispatcherTimer { Interval = System.TimeSpan.FromSeconds(30) };
            tick.Tick += (_, __) => { foreach (var s in _hub.DigitalStations) s.RefreshAge(); _hub.RefreshMap(); };
            Loaded += (_, __) => tick.Start();
            Closed += (_, __) => tick.Stop();
        }

        // a gallery thumbnail: show that picture in the big view (a RelativeSource binding does not resolve inside InputBindings, so this is a handler)
        private void SstvThumb_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (sender is System.Windows.FrameworkElement { DataContext: SstvGalleryItem item } && DataContext is DigitalHub hub)
                hub.SelectedSstvImage = item;
        }

        // "complete with AI": dragging over the picture marks whole rows (left) or unmarks them (right)
        private double _markFrom = -1;
        private bool _markOn;

        private static double RowAt(object image, System.Windows.Input.MouseEventArgs e)
        {
            var el = (System.Windows.FrameworkElement)image;
            return el.ActualHeight > 0 ? e.GetPosition(el).Y / el.ActualHeight : 0;
        }

        private void SstvMark_Down(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (DataContext is not DigitalHub hub) return;
            _markOn = e.ChangedButton == System.Windows.Input.MouseButton.Left;
            _markFrom = RowAt(sender, e);
            ((System.Windows.UIElement)sender).CaptureMouse();
            hub.SstvRetouch.Mark(_markFrom, _markFrom, _markOn);
        }

        private void SstvMark_Move(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (_markFrom < 0 || DataContext is not DigitalHub hub) return;
            var now = RowAt(sender, e);
            hub.SstvRetouch.Mark(_markFrom, now, _markOn);
            _markFrom = now;
        }

        private void SstvMark_Up(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            _markFrom = -1;
            ((System.Windows.UIElement)sender).ReleaseMouseCapture();
        }

        // the Modi tab's mode picker: main menus (RTTY, maritime, utility, MFSK, PSK...) with submenus instead of one list of 170 modes
        private void ModeMenu_Click(object sender, RoutedEventArgs e)
        {
            var menu = ModeMenu.Build(SDRCrew.Web.Services.Modes.ModeCatalog.All, _hub.SelectedModeInfo, m => _hub.SelectedModeInfo = m);
            menu.PlacementTarget = ModeMenuButton;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }

        // ----- search box next to the mode menu: type a name, a word of the description or a menu name, pick from the list -----
        private void ModeSearch_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            ModeSearchHint.Text = SDRCrew.Web.Loc.T("Cerca un modo…", "Search a mode…");
            ModeSearchHint.Visibility = ModeSearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (ModeSearchBox.Text.Trim().Length == 0) { ModeSearchPopup.IsOpen = false; return; }
            var hits = ModeMenu.Search(SDRCrew.Web.Services.Modes.ModeCatalog.All, ModeSearchBox.Text);
            ModeSearchList.ItemsSource = hits;
            ModeSearchNone.Text = SDRCrew.Web.Loc.T("Nessun modo trovato", "No mode found");
            ModeSearchNone.Visibility = hits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (hits.Count > 0) ModeSearchList.SelectedIndex = 0;
            ModeSearchPopup.IsOpen = true;
        }

        private void PickSearched(ModeMenu.ModeHit? hit)
        {
            if (hit == null) return;
            _hub.SelectedModeInfo = hit.Mode;
            ModeSearchPopup.IsOpen = false;
            ModeSearchBox.Clear();
        }

        private void ModeSearch_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            var n = ModeSearchList.Items.Count;
            switch (e.Key)
            {
                case System.Windows.Input.Key.Down when n > 0:
                    ModeSearchList.SelectedIndex = System.Math.Min(n - 1, ModeSearchList.SelectedIndex + 1); ModeSearchList.ScrollIntoView(ModeSearchList.SelectedItem); e.Handled = true; break;
                case System.Windows.Input.Key.Up when n > 0:
                    ModeSearchList.SelectedIndex = System.Math.Max(0, ModeSearchList.SelectedIndex - 1); ModeSearchList.ScrollIntoView(ModeSearchList.SelectedItem); e.Handled = true; break;
                case System.Windows.Input.Key.Enter:
                    PickSearched(ModeSearchList.SelectedItem as ModeMenu.ModeHit); e.Handled = true; break;
                case System.Windows.Input.Key.Escape:
                    ModeSearchBox.Clear(); ModeSearchPopup.IsOpen = false; e.Handled = true; break;
            }
        }

        private void ModeSearchList_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (System.Windows.Controls.ItemsControl.ContainerFromElement(ModeSearchList, (DependencyObject)e.OriginalSource) is System.Windows.Controls.ListBoxItem item)
                PickSearched(item.Content as ModeMenu.ModeHit);
        }

        private void ModeSearch_LostFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
        {
            // clicking an entry of the list takes the focus away from the box: only close when the mouse is elsewhere
            if (!ModeSearchList.IsMouseOver) ModeSearchPopup.IsOpen = false;
        }

        private void Stations_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if ((sender as System.Windows.Controls.DataGrid)?.SelectedItem is DigitalStation st) StationMap.CenterOnGrid(st.Grid);
        }
    }
}
