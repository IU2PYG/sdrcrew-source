using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using SDRCrew.Web.Models;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Controls
{
    // Frequency readout with A/B memory slots, big/medium/small step buttons and demodulation mode buttons -
    // the native version of the web UI's VFO widget. FrequencyHz/Mode are dependency properties (bindable and
    // settable from code); UserChanged fires only for changes made by the user, so a program-driven update
    // never echoes back into a retune.
    public partial class VfoControl : UserControl
    {
        private static (DemodMode Mode, string Label, string Tip)[] Modes => new[]
        {
            (DemodMode.Cw, "CW", Res.Strings.Vfo_ModeCwTooltip),
            (DemodMode.Fsk, "FSK", Res.Strings.Vfo_ModeFskTooltip),   // shown only where HasFsk is set (the SDR tab)
            (DemodMode.Lsb, "LSB", Res.Strings.Vfo_ModeLsbTooltip),
            (DemodMode.Usb, "USB", Res.Strings.Vfo_ModeUsbTooltip),
            (DemodMode.Am, "AM", Res.Strings.Vfo_ModeAmTooltip),
            (DemodMode.Nfm, "NFM", Res.Strings.Vfo_ModeNfmTooltip),
            (DemodMode.Wfm, "WFM", Res.Strings.Vfo_ModeWfmTooltip),
        };

        public static readonly DependencyProperty FrequencyHzProperty = DependencyProperty.Register(
            nameof(FrequencyHz), typeof(long), typeof(VfoControl),
            new FrameworkPropertyMetadata(100_000_000L, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((VfoControl)d).RenderFrequency()));

        public static readonly DependencyProperty ModeProperty = DependencyProperty.Register(
            nameof(Mode), typeof(DemodMode), typeof(VfoControl),
            new FrameworkPropertyMetadata(DemodMode.Wfm, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((VfoControl)d).RenderMode()));

        public static readonly DependencyProperty HasModesProperty = DependencyProperty.Register(
            nameof(HasModes), typeof(bool), typeof(VfoControl),
            new PropertyMetadata(true, (d, e) => ((VfoControl)d).ModePanel.Visibility = (bool)e.NewValue ? Visibility.Visible : Visibility.Collapsed));

        public static readonly DependencyProperty HasFskProperty = DependencyProperty.Register(
            nameof(HasFsk), typeof(bool), typeof(VfoControl),
            new PropertyMetadata(false, (d, _) => ((VfoControl)d).ApplyFskVisibility()));
        public bool HasFsk { get => (bool)GetValue(HasFskProperty); set => SetValue(HasFskProperty, value); }
        private void ApplyFskVisibility()
        {
            foreach (var b in _modeButtons)
                if (b.Tag is DemodMode m && m == DemodMode.Fsk) b.Visibility = HasFsk ? Visibility.Visible : Visibility.Collapsed;
        }

        // "Digital voice" button, after the modes (the Panadapter): a mode of its own that keeps the narrow FM demodulator underneath and runs the digital decoders on the same I/Q
        public static readonly DependencyProperty HasDigitalProperty = DependencyProperty.Register(
            nameof(HasDigital), typeof(bool), typeof(VfoControl), new PropertyMetadata(false, (d, e) => ((VfoControl)d)._digitalButton.Visibility = (bool)e.NewValue ? Visibility.Visible : Visibility.Collapsed));
        public static readonly DependencyProperty DigitalOnProperty = DependencyProperty.Register(
            nameof(DigitalOn), typeof(bool), typeof(VfoControl),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, e) => ((VfoControl)d)._digitalButton.IsChecked = (bool)e.NewValue));
        public bool HasDigital { get => (bool)GetValue(HasDigitalProperty); set => SetValue(HasDigitalProperty, value); }
        public bool DigitalOn { get => (bool)GetValue(DigitalOnProperty); set => SetValue(DigitalOnProperty, value); }
        public static readonly DependencyProperty DigitalTipProperty = DependencyProperty.Register(
            nameof(DigitalTip), typeof(string), typeof(VfoControl), new PropertyMetadata("", (d, e) => ((VfoControl)d)._digitalButton.ToolTip = e.NewValue));
        public string DigitalTip { get => (string)GetValue(DigitalTipProperty); set => SetValue(DigitalTipProperty, value); }
        private readonly RadioButton _digitalButton = new();

        public static readonly DependencyProperty MinFrequencyHzProperty = DependencyProperty.Register(
            nameof(MinFrequencyHz), typeof(long), typeof(VfoControl), new PropertyMetadata(0L));
        public static readonly DependencyProperty MaxFrequencyHzProperty = DependencyProperty.Register(
            nameof(MaxFrequencyHz), typeof(long), typeof(VfoControl), new PropertyMetadata(long.MaxValue));

        public static readonly DependencyProperty BigStepHzProperty = DependencyProperty.Register(
            nameof(BigStepHz), typeof(long), typeof(VfoControl), new PropertyMetadata(100_000L, (d, _) => ((VfoControl)d).BuildSteps()));
        public static readonly DependencyProperty MedStepHzProperty = DependencyProperty.Register(
            nameof(MedStepHz), typeof(long), typeof(VfoControl), new PropertyMetadata(1_000L, (d, _) => ((VfoControl)d).BuildSteps()));
        public static readonly DependencyProperty SmallStepHzProperty = DependencyProperty.Register(
            nameof(SmallStepHz), typeof(long), typeof(VfoControl), new PropertyMetadata(100L, (d, _) => ((VfoControl)d).BuildSteps()));

        // Tuning limits (e.g. the FM broadcast band): frequencies typed, stepped or picked are clamped into them.
        public long MinFrequencyHz { get => (long)GetValue(MinFrequencyHzProperty); set => SetValue(MinFrequencyHzProperty, value); }
        public long MaxFrequencyHz { get => (long)GetValue(MaxFrequencyHzProperty); set => SetValue(MaxFrequencyHzProperty, value); }

        public long FrequencyHz { get => (long)GetValue(FrequencyHzProperty); set => SetValue(FrequencyHzProperty, value); }
        public DemodMode Mode { get => (DemodMode)GetValue(ModeProperty); set => SetValue(ModeProperty, value); }
        public bool HasModes { get => (bool)GetValue(HasModesProperty); set => SetValue(HasModesProperty, value); }
        public long BigStepHz { get => (long)GetValue(BigStepHzProperty); set => SetValue(BigStepHzProperty, value); }
        public long MedStepHz { get => (long)GetValue(MedStepHzProperty); set => SetValue(MedStepHzProperty, value); }
        public long SmallStepHz { get => (long)GetValue(SmallStepHzProperty); set => SetValue(SmallStepHzProperty, value); }

        public long SlotAHz { get; private set; } = 100_000_000;
        public long SlotBHz { get; private set; } = 100_000_000;
        public string ActiveSlot { get; private set; } = "A";

        // Raised after the user changed the frequency, mode or slot (not for programmatic changes).
        public event EventHandler? UserChanged;

        private readonly List<RadioButton> _modeButtons = new();
        private readonly string _group = Guid.NewGuid().ToString("N");

        public VfoControl()
        {
            InitializeComponent();
            BuildModes();
            BuildSteps();
            RenderFrequency();
            RenderMode();
        }

        // Restores the persisted A/B memory (does not raise UserChanged).
        public void LoadSlots(long slotA, long slotB, string activeSlot)
        {
            SlotAHz = slotA;
            SlotBHz = slotB;
            ActiveSlot = activeSlot == "B" ? "B" : "A";
            SlotText.Text = ActiveSlot;
        }

        private void BuildModes()
        {
            foreach (var (mode, label, tip) in Modes)
            {
                var rb = new RadioButton
                {
                    Content = label, GroupName = _group, ToolTip = tip, Tag = mode,
                    Style = (Style)FindResource("RangeButton"), Margin = new Thickness(0, 0, 6, 6), Padding = new Thickness(12, 5, 12, 5),
                };
                rb.Checked += (_, __) =>
                {
                    if (Mode == mode) return;
                    Mode = mode;
                    UserChanged?.Invoke(this, EventArgs.Empty);
                };
                if (mode == DemodMode.Fsk) rb.Visibility = Visibility.Collapsed;
                _modeButtons.Add(rb);
                ModePanel.Children.Add(rb);
            }
            // DIG: a toggle of its own (own radio group, so the real modes stay selected underneath); a click flips it
            _digitalButton.Content = "DIG"; _digitalButton.GroupName = _group + "dig";
            _digitalButton.Style = (Style)FindResource("RangeButton"); _digitalButton.Margin = new Thickness(0, 0, 6, 6); _digitalButton.Padding = new Thickness(12, 5, 12, 5);
            _digitalButton.Visibility = HasDigital ? Visibility.Visible : Visibility.Collapsed;
            _digitalButton.Click += (_, __) =>
            {
                DigitalOn = !DigitalOn;
                _digitalButton.IsChecked = DigitalOn;
                UserChanged?.Invoke(this, EventArgs.Empty);
            };
            ModePanel.Children.Add(_digitalButton);
        }

        private void BuildSteps()
        {
            StepGrid.Children.Clear();
            var defs = new (string Label, int Step, string Tip)[]
            {
                ("---", -3, string.Format(CultureInfo.CurrentUICulture, Res.Strings.Vfo_StepBigDownTooltip, Fmt(BigStepHz))),
                ("--", -2, string.Format(CultureInfo.CurrentUICulture, Res.Strings.Vfo_StepMedDownTooltip, Fmt(MedStepHz))),
                ("-", -1, string.Format(CultureInfo.CurrentUICulture, Res.Strings.Vfo_StepSmallDownTooltip, Fmt(SmallStepHz))),
                (".0", 0, Res.Strings.Vfo_StepRoundTooltip),
                ("+", 1, string.Format(CultureInfo.CurrentUICulture, Res.Strings.Vfo_StepSmallUpTooltip, Fmt(SmallStepHz))),
                ("++", 2, string.Format(CultureInfo.CurrentUICulture, Res.Strings.Vfo_StepMedUpTooltip, Fmt(MedStepHz))),
                ("+++", 3, string.Format(CultureInfo.CurrentUICulture, Res.Strings.Vfo_StepBigUpTooltip, Fmt(BigStepHz))),
            };
            foreach (var (label, step, tip) in defs)
            {
                var b = new Button
                {
                    Content = label, Tag = step, ToolTip = tip, Style = (Style)FindResource("GhostButton"),
                    Padding = new Thickness(0, 5, 0, 5), Margin = new Thickness(0, 0, 4, 0), HorizontalAlignment = HorizontalAlignment.Stretch,
                    FontFamily = new System.Windows.Media.FontFamily("Consolas"), FontWeight = FontWeights.Bold,
                };
                b.Click += Step_Click;
                StepGrid.Children.Add(b);
            }
        }

        private static string Fmt(long hz) =>
            hz >= 1_000_000 ? $"{hz / 1e6:0.###} MHz" : hz >= 1_000 ? $"{hz / 1e3:0.###} kHz" : $"{hz} Hz";

        private void RenderFrequency()
        {
            if (FreqBox == null || FreqBox.IsKeyboardFocused) return;
            FreqBox.Text = (FrequencyHz / 1e6).ToString("0.000000", CultureInfo.InvariantCulture);
        }

        private void RenderMode()
        {
            foreach (var rb in _modeButtons) rb.IsChecked = (DemodMode)rb.Tag == Mode;
        }

        // The user-facing way to change frequency: keeps the active memory slot in sync and notifies.
        private void SetFrequencyByUser(long hz)
        {
            FrequencyHz = Math.Clamp(hz, Math.Max(0, MinFrequencyHz), MaxFrequencyHz);
            if (ActiveSlot == "A") SlotAHz = FrequencyHz; else SlotBHz = FrequencyHz;
            RenderFrequency();
            UserChanged?.Invoke(this, EventArgs.Empty);
        }

        // Same as typing the frequency: used by the panadapter when the user clicks/drags on the spectrum.
        public void TuneTo(long hz) => SetFrequencyByUser(hz);

        private void Step_Click(object sender, RoutedEventArgs e)
        {
            var step = (int)((Button)sender).Tag;
            if (step == 0) { SetFrequencyByUser((long)(Math.Round(FrequencyHz / (double)SmallStepHz) * SmallStepHz)); return; }
            var magnitude = Math.Abs(step) == 1 ? SmallStepHz : Math.Abs(step) == 2 ? MedStepHz : BigStepHz;
            SetFrequencyByUser(FrequencyHz + Math.Sign(step) * magnitude);
        }

        private void Ab_Click(object sender, RoutedEventArgs e)
        {
            if (ActiveSlot == "A") SlotAHz = FrequencyHz; else SlotBHz = FrequencyHz;
            ActiveSlot = ActiveSlot == "A" ? "B" : "A";
            SlotText.Text = ActiveSlot;
            SetFrequencyByUser(ActiveSlot == "A" ? SlotAHz : SlotBHz);
        }

        private void AeqB_Click(object sender, RoutedEventArgs e)
        {
            if (ActiveSlot == "A") SlotBHz = SlotAHz = FrequencyHz; else SlotAHz = SlotBHz = FrequencyHz;
            UserChanged?.Invoke(this, EventArgs.Empty); // persists the slots; the frequency itself is unchanged
        }

        private void Display_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            SetFrequencyByUser(FrequencyHz + Math.Sign(e.Delta) * SmallStepHz);
            e.Handled = true;
        }

        private void FreqBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => FreqBox.SelectAll();

        private void FreqBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => RenderFrequency();

        private void FreqBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) { Keyboard.ClearFocus(); e.Handled = true; return; }
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            if (double.TryParse(FreqBox.Text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var mhz) && mhz > 0)
                SetFrequencyByUser((long)Math.Round(mhz * 1e6));
            Keyboard.ClearFocus();
            RenderFrequency();
        }
    }
}
