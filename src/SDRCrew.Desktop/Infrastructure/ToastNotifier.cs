using System;
using System.Diagnostics;

namespace SDRCrew.Desktop.Infrastructure
{
    /// <summary>Windows desktop notification (toast) without any extra package: a hidden PowerShell raises it.</summary>
    public static class ToastNotifier
    {
        private const string Script =
            "[Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime] | Out-Null;" +
            "$t = [Windows.UI.Notifications.ToastNotificationManager]::GetTemplateContent([Windows.UI.Notifications.ToastTemplateType]::ToastText02);" +
            "$n = $t.GetElementsByTagName('text');" +
            "$n.Item(0).AppendChild($t.CreateTextNode($env:SDRCREW_TOAST_TITLE)) | Out-Null;" +
            "$n.Item(1).AppendChild($t.CreateTextNode($env:SDRCREW_TOAST_TEXT)) | Out-Null;" +
            "[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier('SDRCrew').Show([Windows.UI.Notifications.ToastNotification]::new($t))";

        public static void Show(string title, string text)
        {
            try
            {
                var psi = new ProcessStartInfo("powershell.exe")
                {
                    UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                    ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", Script },
                };
                psi.Environment["SDRCREW_TOAST_TITLE"] = "🛰 " + title;
                psi.Environment["SDRCREW_TOAST_TEXT"] = text;
                Process.Start(psi);
            }
            catch { /* a missing notification must never disturb the app */ }
        }
    }
}
