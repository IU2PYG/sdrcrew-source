using System;
using System.Windows;
using System.Windows.Controls;
using SDRCrew.Web.Models;

namespace SDRCrew.Desktop.Controls
{
    // Self-contained "MEMORIE" card: drop it into any receive tab's settings column and call Attach()
    // once the host view model exists, so recalling/renaming/adding a memory here reaches the same
    // scanner_memories.json the Scanner tab's own editor uses.
    public partial class MemoriesCard : UserControl
    {
        public MemoriesCard()
        {
            InitializeComponent();
        }

        public void Attach(Func<long> getFrequencyHz, Action<long> setFrequencyHz, Func<DemodMode> getMode, Action<DemodMode> setMode,
            string? tag = null, Func<string?>? suggestName = null, Func<bool>? getDigital = null, Action<bool>? setDigital = null)
        {
            DataContext = new MemoriesCardViewModel(getFrequencyHz, setFrequencyHz, getMode, setMode, tag, suggestName, getDigital, setDigital);
        }

        private void AddButton_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is MemoriesCardViewModel vm && vm.AddCommand.CanExecute(null)) vm.AddCommand.Execute(null);
        }
    }
}
