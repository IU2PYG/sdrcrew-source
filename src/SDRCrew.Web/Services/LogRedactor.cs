using System;
using System.Text.RegularExpressions;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// Takes out of a technical log what the consent text promises is never sent: the Windows user name (it sits in folder paths
    /// such as C:\Users\Name\AppData...), the PC name and the serial numbers of the receivers.
    /// </summary>
    public static class LogRedactor
    {
        private static readonly Regex UserFolder = new(@"(?<=[A-Za-z]:[\\/]Users[\\/])[^\\/\s""':]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SnField = new(@"\b(SN|S/N|serial)\s*[:=#]?\s*[0-9A-Za-z\-]{4,}", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        // "SDRplay RSPduo 2405073734", "Perseus 875": the number after the model name is the unit's serial (frequencies and rates are never written like that)
        private static readonly Regex ModelSerial = new(@"(\bRSP\w*|\bAirspy(?: HF\+)?|\bHackRF(?: One)?|\bPerseus)\s+#?\d{3,}", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly System.Collections.Generic.HashSet<string> GenericNames = new(System.StringComparer.OrdinalIgnoreCase)
            { "user", "users", "utente", "admin", "administrator", "amministratore", "owner", "test" };

        public static string Redact(string text) => Redact(text, Environment.UserName, Environment.MachineName);

        public static string Redact(string text, string? userName, string? machineName)
        {
            if (string.IsNullOrEmpty(text)) return text;
            text = UserFolder.Replace(text, "<utente>");
            text = SnField.Replace(text, m => m.Groups[1].Value + ": <n. serie>");
            text = ModelSerial.Replace(text, "$1 <n. serie>");
            // only the name standing by itself (not inside "Users" or another word), and not a generic account name, which identifies
            // nobody and appears in ordinary words and file names (user.csv); the folder under Users is hidden above in any case
            if (!string.IsNullOrWhiteSpace(userName) && userName.Length >= 3 && !GenericNames.Contains(userName))
                text = Regex.Replace(text, @"(?<![\p{L}\p{Nd}])" + Regex.Escape(userName) + @"(?![\p{L}\p{Nd}])", "<utente>", RegexOptions.IgnoreCase);
            if (!string.IsNullOrWhiteSpace(machineName) && machineName.Length >= 3)
                text = Regex.Replace(text, Regex.Escape(machineName), "<pc>", RegexOptions.IgnoreCase);
            return text;
        }
    }
}
