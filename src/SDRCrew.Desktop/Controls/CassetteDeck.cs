using System;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Controls
{
    // One tape deck of a 90s hi-fi stack, drawn in a fixed 540 x 200 design space: a cassette behind smoked glass whose
    // reels turn while the deck runs (and whose tape slowly moves from one reel to the other), a red tape counter and
    // the PLAY / REC lamp. The recorder deck (IsRecorder) is a button: click it to start or stop recording.
    public class CassetteDeck : FrameworkElement
    {
        public const double DesignWidth = 540, DesignHeight = 200;

        private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
        private static SolidColorBrush B(byte r, byte g, byte b, byte a = 255) => Freeze(new SolidColorBrush(Color.FromArgb(a, r, g, b)));

        private static readonly Brush Plate = Freeze(new LinearGradientBrush(Color.FromRgb(0x3c, 0x3d, 0x40), Color.FromRgb(0x1b, 0x1c, 0x1e), 90));
        private static readonly Brush Glass = Freeze(new LinearGradientBrush(Color.FromRgb(0x14, 0x16, 0x18), Color.FromRgb(0x05, 0x06, 0x07), 90));
        private static readonly Brush GlassShine = Freeze(new LinearGradientBrush(Color.FromArgb(0x40, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90));
        private static readonly Brush CassetteBody = Freeze(new LinearGradientBrush(Color.FromRgb(0x33, 0x33, 0x37), Color.FromRgb(0x1a, 0x1a, 0x1d), 90));
        private static readonly Brush LabelPaper = B(0xef, 0xe6, 0xcf);
        private static readonly Brush TapeBrown = B(0x4a, 0x33, 0x25);
        private static readonly Brush TapeDark = B(0x2b, 0x1d, 0x15);
        private static readonly Brush HubWhite = B(0xe9, 0xe7, 0xdf);
        private static readonly Brush Ink = B(0x2a, 0x24, 0x18);
        private static readonly Brush Screw = B(0x7d, 0x7e, 0x82);
        private static readonly Brush CounterBack = B(0x0a, 0x02, 0x02);
        private static readonly Brush CounterRed = B(0xff, 0x3b, 0x2f);
        private static readonly Brush Caption = B(0x9a, 0x98, 0x8f);
        private static readonly Brush LedOffBrush = B(0x2a, 0x33, 0x2b);
        private static readonly Brush LedGreen = B(0x4d, 0xdb, 0x7a);
        private static readonly Brush LedRed = B(0xff, 0x4d, 0x3f);
        private static readonly Brush LedRedOff = B(0x3a, 0x14, 0x14);
        private static readonly Pen PlateEdge = Freeze(new Pen(B(0x0a, 0x0a, 0x0a), 2));
        private static readonly Pen GlassEdge = Freeze(new Pen(B(0x58, 0x59, 0x5d), 2));
        private static readonly Pen TapeLine = Freeze(new Pen(TapeBrown, 1.6));
        private static readonly Pen HubSpoke = Freeze(new Pen(B(0x1a, 0x1a, 0x1c), 2.2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });

        public static readonly DependencyProperty RunningProperty = DependencyProperty.Register(
            nameof(Running), typeof(bool), typeof(CassetteDeck), new FrameworkPropertyMetadata(false));
        public static readonly DependencyProperty IsRecorderProperty = DependencyProperty.Register(
            nameof(IsRecorder), typeof(bool), typeof(CassetteDeck), new FrameworkPropertyMetadata(false, (d, _) => ((CassetteDeck)d).UpdateCursor()));
        public static readonly DependencyProperty IsRecordingProperty = DependencyProperty.Register(
            nameof(IsRecording), typeof(bool), typeof(CassetteDeck), new FrameworkPropertyMetadata(false));
        public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
            nameof(Title), typeof(string), typeof(CassetteDeck), new FrameworkPropertyMetadata(""));
        public static readonly DependencyProperty SubtitleProperty = DependencyProperty.Register(
            nameof(Subtitle), typeof(string), typeof(CassetteDeck), new FrameworkPropertyMetadata(""));
        public static readonly DependencyProperty ElapsedProperty = DependencyProperty.Register(
            nameof(Elapsed), typeof(TimeSpan), typeof(CassetteDeck), new FrameworkPropertyMetadata(TimeSpan.Zero));

        // The reels are turning (a source is being received / audio is being written to the tape).
        public bool Running { get => (bool)GetValue(RunningProperty); set => SetValue(RunningProperty, value); }
        // This deck records (red stripe, REC lamp, clickable).
        public bool IsRecorder { get => (bool)GetValue(IsRecorderProperty); set => SetValue(IsRecorderProperty, value); }
        public bool IsRecording { get => (bool)GetValue(IsRecordingProperty); set => SetValue(IsRecordingProperty, value); }
        public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
        public string Subtitle { get => (string)GetValue(SubtitleProperty); set => SetValue(SubtitleProperty, value); }
        public TimeSpan Elapsed { get => (TimeSpan)GetValue(ElapsedProperty); set => SetValue(ElapsedProperty, value); }

        // Raised when the user clicks the recorder deck.
        public event EventHandler? Clicked;

        private readonly DispatcherTimer _timer;
        private DateTime _last = DateTime.UtcNow;
        private double _angle;      // reel rotation, degrees
        private double _tape;       // 0..1: how much tape has moved to the right reel
        private double _spinMs;     // running time (for the LED blink and the play counter)
        private TimeSpan _playElapsed;

        public CassetteDeck()
        {
            Width = DesignWidth;
            Height = DesignHeight;
            SnapsToDevicePixels = true;
            _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, __) => Step(), Dispatcher);
            Loaded += (_, __) => { _last = DateTime.UtcNow; _timer.Start(); };
            Unloaded += (_, __) => _timer.Stop();
        }

        private void UpdateCursor() => Cursor = IsRecorder ? Cursors.Hand : Cursors.Arrow;

        private void Step()
        {
            var now = DateTime.UtcNow;
            var dt = Math.Min(0.2, (now - _last).TotalSeconds);
            _last = now;
            if (Running)
            {
                _angle = (_angle + 200 * dt) % 360;
                _tape = (_tape + dt / 240) % 1; // a "side" lasts four minutes
                _spinMs += dt * 1000;
                if (!IsRecorder) _playElapsed += TimeSpan.FromSeconds(dt);
            }
            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (IsRecorder) { Clicked?.Invoke(this, EventArgs.Empty); e.Handled = true; }
        }

        protected override void OnRender(DrawingContext dc)
        {
            // hit-testing surface + faceplate
            dc.DrawRoundedRectangle(Plate, PlateEdge, new Rect(1, 1, DesignWidth - 2, DesignHeight - 2), 8, 8);
            foreach (var p in new[] { new Point(10, 10), new Point(DesignWidth - 10, 10), new Point(10, DesignHeight - 10), new Point(DesignWidth - 10, DesignHeight - 10) })
                dc.DrawEllipse(Screw, null, p, 3.5, 3.5);

            // model plate
            Text(dc, "STEREO CASSETTE DECK", 26, 9, 9.5, Caption, bold: true);
            Text(dc, IsRecorder ? "RECORD" : "PLAYBACK", DesignWidth - 100, 9, 9.5, Caption, bold: true);

            DrawCassetteWindow(dc);
            DrawPanel(dc);
            DrawKeys(dc);
        }

        private void DrawCassetteWindow(DrawingContext dc)
        {
            // smoked-glass door
            var win = new Rect(20, 26, 262, 138);
            dc.DrawRoundedRectangle(Glass, GlassEdge, win, 6, 6);

            // cassette body: a real compact cassette is 100 x 63 mm, i.e. 1.6 : 1
            var body = new Rect(51, 32, 200, 125);
            dc.DrawRoundedRectangle(CassetteBody, null, body, 7, 7);
            foreach (var p in new[] { new Point(body.Left + 10, body.Top + 10), new Point(body.Right - 10, body.Top + 10),
                                      new Point(body.Left + 10, body.Bottom - 10), new Point(body.Right - 10, body.Bottom - 10) })
                dc.DrawEllipse(Screw, null, p, 3, 3);

            // darker trapezoid of the lower half (the head-access side)
            var trap = new StreamGeometry();
            using (var g = trap.Open())
            {
                g.BeginFigure(new Point(body.Left + 22, body.Top + 84), true, true);
                g.LineTo(new Point(body.Right - 22, body.Top + 84), true, false);
                g.LineTo(new Point(body.Right - 34, body.Bottom - 4), true, false);
                g.LineTo(new Point(body.Left + 34, body.Bottom - 4), true, false);
            }
            trap.Freeze();
            dc.DrawGeometry(B(0x12, 0x12, 0x14), null, trap);

            // paper label with the coloured stripe
            var label = new Rect(body.Left + 13, body.Top + 8, 174, 62);
            dc.DrawRoundedRectangle(LabelPaper, null, label, 3, 3);
            dc.DrawRectangle(IsRecorder ? B(0xc0, 0x39, 0x2b) : B(0x2f, 0x6f, 0xb8), null, new Rect(label.Left, label.Top, label.Width, 10));
            Text(dc, Trim(Title, 22), label.Left + 8, label.Top + 14, 13, Ink, bold: true);
            Text(dc, Trim(Subtitle, 30), label.Left + 8, label.Top + 33, 10, Ink);
            dc.DrawLine(Freeze(new Pen(B(0xb9, 0xb0, 0x98), 0.8)), new Point(label.Left + 8, label.Top + 52), new Point(label.Right - 8, label.Top + 52));

            // tape window with the two reels (centres 84 apart, like a real shell)
            var tapeWin = new Rect(body.Left + 38, body.Top + 84, 124, 40);
            dc.DrawRoundedRectangle(Freeze(new SolidColorBrush(Color.FromRgb(5, 5, 6))), null, tapeWin, 20, 20);
            var leftC = new Point(tapeWin.Left + 20, tapeWin.Top + 20);
            var rightC = new Point(tapeWin.Right - 20, tapeWin.Top + 20);
            var leftR = 19 - 9 * _tape;    // full pack on the left at the start of the side, nearly empty at the end
            var rightR = 10 + 9 * _tape;
            dc.DrawLine(TapeLine, new Point(leftC.X, leftC.Y + leftR), new Point(rightC.X, rightC.Y + rightR));
            DrawReel(dc, leftC, leftR, _angle);
            DrawReel(dc, rightC, rightR, _angle);

            // glass reflection
            dc.DrawRoundedRectangle(GlassShine, null, new Rect(22, 28, 258, 34), 6, 6);
        }

        private void DrawReel(DrawingContext dc, Point c, double pack, double angleDeg)
        {
            dc.DrawEllipse(TapeBrown, new Pen(TapeDark, 1), c, pack, pack);
            dc.DrawEllipse(HubWhite, null, c, 8.5, 8.5);
            var rad = angleDeg * Math.PI / 180;
            for (var i = 0; i < 6; i++)
            {
                var a = rad + i * Math.PI / 3;
                dc.DrawLine(HubSpoke, new Point(c.X + Math.Cos(a) * 3.2, c.Y + Math.Sin(a) * 3.2), new Point(c.X + Math.Cos(a) * 7.6, c.Y + Math.Sin(a) * 7.6));
            }
            dc.DrawEllipse(Freeze(new SolidColorBrush(Color.FromRgb(20, 20, 22))), null, c, 2.8, 2.8);
        }

        private void DrawPanel(DrawingContext dc)
        {
            // tape counter (mm:ss of the tape / of the recording)
            var counter = new Rect(300, 28, 218, 46);
            dc.DrawRoundedRectangle(CounterBack, GlassEdge, counter, 4, 4);
            var t = IsRecorder ? Elapsed : _playElapsed;
            var text = $"{(int)t.TotalMinutes:000}:{t.Seconds:00}";
            var ft = MakeText(text, 30, CounterRed, bold: true, mono: true);
            dc.DrawText(ft, new Point(counter.Left + (counter.Width - ft.Width) / 2, counter.Top + (counter.Height - ft.Height) / 2));

            // lamp + name
            var blink = IsRecorder && IsRecording && !Running && ((int)(_last.Ticks / TimeSpan.TicksPerMillisecond / 400) % 2 == 0);
            var lampOn = IsRecorder ? (IsRecording && (Running || blink)) : Running;
            var lampBrush = IsRecorder ? (lampOn ? LedRed : LedRedOff) : (lampOn ? LedGreen : LedOffBrush);
            var lampC = new Point(316, 96);
            if (lampOn) dc.DrawEllipse(Freeze(new SolidColorBrush(Color.FromArgb(0x50, IsRecorder ? (byte)0xff : (byte)0x4d, IsRecorder ? (byte)0x4d : (byte)0xdb, IsRecorder ? (byte)0x3f : (byte)0x7a))), null, lampC, 12, 12);
            dc.DrawEllipse(lampBrush, null, lampC, 6.5, 6.5);
            Text(dc, IsRecorder ? "REC" : "PLAY", 332, 87, 16, Caption, bold: true);

            // caption
            Text(dc, IsRecorder ? Res.Strings.CassetteDeck_Record : Res.Strings.CassetteDeck_Reception, 302, 122, 10.5, Caption, bold: true);
            Text(dc, IsRecorder ? (IsRecording ? Res.Strings.CassetteDeck_ClickToStop : Res.Strings.CassetteDeck_ClickToRecord) : Res.Strings.CassetteDeck_ListeningSource, 302, 138, 10, Caption);

            // the big button
            var btn = new Point(480, 108);
            if (IsRecorder)
            {
                var face = IsRecording ? B(0xc0, 0x2a, 0x1f) : B(0x50, 0x1c, 0x18);
                dc.DrawEllipse(B(0x0a, 0x0a, 0x0a), null, new Point(btn.X, btn.Y + (IsRecording ? 1 : 3)), 24, 24);
                dc.DrawEllipse(face, Freeze(new Pen(B(0x1a, 0x1a, 0x1a), 1.5)), new Point(btn.X, btn.Y + (IsRecording ? 2 : 0)), 23, 23);
                dc.DrawEllipse(IsRecording ? LedRed : B(0x8a, 0x3a, 0x33), null, new Point(btn.X, btn.Y + (IsRecording ? 2 : 0)), 9, 9);
            }
            else
            {
                dc.DrawEllipse(B(0x0a, 0x0a, 0x0a), null, new Point(btn.X, btn.Y + 3), 24, 24);
                dc.DrawEllipse(B(0x2e, 0x2f, 0x33), Freeze(new Pen(B(0x1a, 0x1a, 0x1a), 1.5)), btn, 23, 23);
                var tri = new StreamGeometry();
                using (var g = tri.Open())
                {
                    g.BeginFigure(new Point(btn.X - 6, btn.Y - 10), true, true);
                    g.LineTo(new Point(btn.X + 10, btn.Y), true, false);
                    g.LineTo(new Point(btn.X - 6, btn.Y + 10), true, false);
                }
                tri.Freeze();
                dc.DrawGeometry(Running ? LedGreen : B(0x6a, 0x6b, 0x70), null, tri);
            }
        }

        // The row of transport keys under the door (decorative apart from the lit ones).
        private void DrawKeys(DrawingContext dc)
        {
            var glyphs = new[] { "◂◂", "▶", "●", "■", "▸▸" };
            const double keyW = 64, keyH = 24, gap = 8;
            var x0 = 20.0;
            for (var i = 0; i < glyphs.Length; i++)
            {
                var r = new Rect(x0 + i * (keyW + gap), 170, keyW, keyH);
                var lit = (i == 1 && !IsRecorder && Running) || (i == 2 && IsRecorder && IsRecording) || (i == 1 && IsRecorder && IsRecording);
                dc.DrawRoundedRectangle(B(0x0a, 0x0a, 0x0a), null, new Rect(r.Left, r.Top + 2, r.Width, r.Height), 4, 4);
                dc.DrawRoundedRectangle(lit ? B(0x55, 0x57, 0x5c) : B(0x3a, 0x3b, 0x3f), Freeze(new Pen(B(0x0a, 0x0a, 0x0a), 1)),
                    new Rect(r.Left, r.Top + (lit ? 2 : 0), r.Width, r.Height), 4, 4);
                var color = (i == 2 && IsRecorder) ? (IsRecording ? LedRed : B(0xa6, 0x4a, 0x42)) : (lit ? LedGreen : B(0xc8, 0xc6, 0xbd));
                var g = MakeText(glyphs[i], 12, color, false, false);
                dc.DrawText(g, new Point(r.Left + (r.Width - g.Width) / 2, r.Top + (lit ? 2 : 0) + (r.Height - g.Height) / 2));
            }
            Text(dc, "DOLBY NR", DesignWidth - 88, 174, 10, Caption, bold: true);
        }

        private static string Trim(string s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..(max - 1)] + "…";

        private FormattedText MakeText(string s, double size, Brush brush, bool bold = false, bool mono = false) =>
            new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily(mono ? "Consolas" : "Bahnschrift, Segoe UI"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal),
                size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

        private void Text(DrawingContext dc, string s, double x, double y, double size, Brush brush, bool bold = false) =>
            dc.DrawText(MakeText(s, size, brush, bold), new Point(x, y));
    }
}
