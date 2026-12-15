using System.Windows.Controls;

namespace SDRCrew.Desktop.Views.Sources
{
    // Sources and tools tab: network dongles, recordings, Perseus, time machine, events sent out.
    public partial class SourcesView : UserControl
    {
        public SourcesView()
        {
            InitializeComponent();
            DataContext = new SourcesViewModel();
        }
    }
}
