namespace SDRCrew.Web.Services.Perseus
{
    /// <summary>For the Sources tab: is a Perseus on the USB bus (it is not opened).</summary>
    public static class PerseusProbe
    {
        public static string Describe()
        {
            var load = PerseusNative.EnsureLoaded();
            if (load != null) return "✘ " + load;
            var n = PerseusNative.Count();
            if (n < 0) return "✘ " + Loc.T("La libreria del Perseus non risponde.", "The Perseus library does not answer.");
            if (n == 0) return "✘ " + Loc.T("Nessun Perseus sulla USB. Controlla il cavo e l'alimentazione, e che non lo stia usando un altro programma.", "No Perseus on USB. Check the cable and the power, and that no other program is using it.");
            return "✔ " + Loc.T("Perseus trovato sulla USB: compare come «Perseus  (USB)» nell'elenco Dongle delle schede di ricezione. Se poi non si apre, manca il driver WinUSB (quello del software Perseus V5, oppure Zadig).", "Perseus found on USB: it shows as \"Perseus  (USB)\" in the Dongle list of the receiving tabs. If it then does not open, the WinUSB driver is missing (the one of the Perseus V5 software, or Zadig).");
        }
    }
}
