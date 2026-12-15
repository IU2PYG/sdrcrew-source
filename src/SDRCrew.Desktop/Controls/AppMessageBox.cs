using System.Windows;

namespace SDRCrew.Desktop.Controls
{
    // Drop-in replacement for System.Windows.MessageBox.Show: same call shape (so every existing call
    // site just swaps "MessageBox.Show(" for "AppMessageBox.Show(" verbatim), but a dark WPF window
    // styled like the rest of the app instead of the native OS dialog the 2.0.0 restyle wants gone.
    public static class AppMessageBox
    {
        public static MessageBoxResult Show(Window? owner, string text, string caption, MessageBoxButton button, MessageBoxImage icon)
        {
            var win = new AppMessageBoxWindow(text, caption, button, icon);
            if (owner != null && owner.IsLoaded) win.Owner = owner;
            win.ShowDialog();
            return win.Result;
        }

        public static MessageBoxResult Show(string text, string caption, MessageBoxButton button, MessageBoxImage icon) =>
            Show(Application.Current?.MainWindow, text, caption, button, icon);
    }
}
