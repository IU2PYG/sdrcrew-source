using System.Windows;
using SDRCrew.Desktop.Controls;

namespace SDRCrew.Desktop.Infrastructure
{
    // The startup question, in every build: "Aiutaci a crescere" with the anonymous usage count (unticked unless the user said yes before)
    // and the technical logs of every receiver (ticked by default, with the notice that no personal data is collected), one dialog, two
    // separate boxes. Asked once; again once for the people who had only answered the old SDRplay-only logs question.
    public static class HelpUs
    {
        public static void Run(Window? owner)
        {
            if (!UsageStats.HasAnswered || HardwareTelemetry.NeedsAnswer)
            {
                var dialog = new HelpUsDialog(UsageStats.HasAnswered && UsageStats.Enabled, HardwareTelemetry.PrefillYes);
                if (owner != null && owner.IsLoaded) dialog.Owner = owner;
                dialog.ShowDialog();
                UsageStats.Enabled = dialog.SendStats;
                HardwareTelemetry.Enabled = dialog.SendLogs;
            }
            else HardwareTelemetry.StartIfAgreed();
        }
    }
}
