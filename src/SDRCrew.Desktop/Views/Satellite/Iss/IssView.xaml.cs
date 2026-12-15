using System.Windows.Controls;

namespace SDRCrew.Desktop.Views.Satellite.Iss
{
    public partial class IssView : UserControl
    {
        public IssView()
        {
            InitializeComponent();
            ShowSection(0);
            // the values are recomputed only while the tab is on screen
            IsVisibleChanged += (_, _) => { if (DataContext is IssViewModel vm) vm.Active = IsVisible; };
            Loaded += (_, _) => ShowSection(Nav.SelectedIndex);
            DataContextChanged += (_, _) => { if (DataContext is IssViewModel vm) vm.Active = IsVisible; };
        }

        private void OnNavChanged(object sender, SelectionChangedEventArgs e) => ShowSection(Nav.SelectedIndex);

        private void ShowSection(int i)
        {
            if (SecOverview == null || SecSettings == null) return;
            var all = new[] { SecOverview, SecCalendar, SecListen, SecCrew, SecHistory, SecNews, SecSettings };
            for (int k = 0; k < all.Length; k++) all[k].Visibility = k == i ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        }
    }
}
