using System.Windows;

namespace SDRCrew.Desktop.Views.Rtl433
{
    public partial class RawJsonDialog : Window
    {
        public RawJsonDialog(string json)
        {
            InitializeComponent();
            JsonBox.Text = json;
        }
    }
}
