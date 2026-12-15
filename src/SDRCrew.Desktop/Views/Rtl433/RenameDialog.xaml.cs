using System.Windows;

namespace SDRCrew.Desktop.Views.Rtl433
{
    public partial class RenameDialog : Window
    {
        public string DeviceName => NameBox.Text.Trim();
        public string Location => LocationBox.Text.Trim();

        public RenameDialog(string name, string location)
        {
            InitializeComponent();
            NameBox.Text = name;
            LocationBox.Text = location;
            Loaded += (_, __) => NameBox.Focus();
        }

        private void Save_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    }
}
