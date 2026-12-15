using System.Globalization;
using System.Windows;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Views.Scanner
{
    // Asks for the position (slot number) a memory should move to.
    public partial class MoveMemoryDialog : Window
    {
        private readonly int _max;

        public int Target { get; private set; }

        public MoveMemoryDialog(int current, int max)
        {
            InitializeComponent();
            _max = max;
            TitleText.Text = string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_MoveMemoryTitle, current);
            PromptText.Text = string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_MoveMemoryPrompt, max);
            TargetBox.Text = current.ToString(CultureInfo.InvariantCulture);
            Loaded += (_, __) => { TargetBox.Focus(); TargetBox.SelectAll(); };
        }

        private void Move_Click(object sender, RoutedEventArgs e)
        {
            if (int.TryParse(TargetBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= _max)
            {
                Target = n;
                DialogResult = true;
                return;
            }
            ErrorText.Text = string.Format(CultureInfo.InvariantCulture, Res.Strings.Scanner_MoveMemoryError, _max);
            ErrorText.Visibility = Visibility.Visible;
            TargetBox.Focus();
            TargetBox.SelectAll();
        }
    }
}
