using System.Windows.Controls;

namespace SDRCrew.Desktop.Views.Diary
{
    // Diary tab: local record and plain-rules summary of what the program received.
    public partial class DiaryView : UserControl
    {
        public DiaryView()
        {
            InitializeComponent();
            DataContext = new DiaryViewModel();
        }
    }
}
