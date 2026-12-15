using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services
{
    /// <summary>Counts how often a USB receiver vanishes while in use. Once it happens twice in ten minutes it is almost never the
    /// program: it is the USB port, the cable, a hub without its own power or the antenna power (bias-T). The user gets one hint
    /// (at most once every 30 minutes) and the log gets a line, which also helps when a diagnostic report arrives.</summary>
    public static class DongleLossTracker
    {
        private static readonly object Lock = new();
        private static readonly List<DateTime> Losses = new();
        private static DateTime _lastHint = DateTime.MinValue;

        /// <summary>Raised with (title, text) when the hint should be shown.</summary>
        public static event Action<string, string>? Hint;

        public static string HintText => Loc.T(
            "Il ricevitore USB si è scollegato più volte. Prova una porta USB diretta del PC (non un hub senza alimentazione), un cavo corto e, se hai una V4 o un bias-T, spegni l'alimentazione dell'antenna.",
            "The USB receiver has disconnected several times. Try a USB port directly on the PC (not an unpowered hub), a short cable and, if you have a V4 or a bias-T, switch the antenna power off.");

        public static void Report(string label)
        {
            bool hint;
            lock (Lock)
            {
                var now = DateTime.UtcNow;
                Losses.Add(now);
                Losses.RemoveAll(t => now - t > TimeSpan.FromMinutes(10));
                hint = Losses.Count >= 2 && now - _lastHint > TimeSpan.FromMinutes(30);
                if (hint) _lastHint = now;
            }
            if (!hint) return;
            AppLog.Write("USB", $"{label}: il ricevitore è sparito dalla USB più volte in 10 minuti (porta, cavo, hub o alimentazione antenna?)");
            try { Hint?.Invoke(Loc.T("Ricevitore scollegato", "Receiver disconnected"), HintText); } catch { }
        }
    }
}
