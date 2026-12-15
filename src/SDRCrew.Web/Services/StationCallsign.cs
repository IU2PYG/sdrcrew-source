using System;
using System.IO;
using System.Text.RegularExpressions;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services
{
    /// <summary>The user's own call sign: ONE value for the whole program (saved in station_callsign.txt). The digital modes use it as a-priori
    /// information: a message that starts with your own call (somebody answering you) is read from fewer bits, a few dB below what is otherwise possible.</summary>
    public static class StationCallsign
    {
        private static readonly object Lock = new();
        private static string? _value;
        private static readonly Regex Shape = new(@"^[A-Z0-9]{1,3}[0-9][A-Z0-9]{0,3}[A-Z](/[A-Z0-9]{1,4})?$", RegexOptions.Compiled);
        private static string FilePath => Path.Combine(Rtl433SettingsStore.AppDataDir, "station_callsign.txt");

        public static event Action<string>? Changed;

        public static string Value { get { lock (Lock) { return _value ??= Load(); } } }

        /// <summary>True for something that looks like an amateur call sign (letters/digits with a digit inside, optional /suffix).</summary>
        public static bool IsValid(string? s) => !string.IsNullOrWhiteSpace(s) && Shape.IsMatch(s.Trim().ToUpperInvariant());

        public static void Set(string? call)
        {
            var v = (call ?? "").Trim().ToUpperInvariant();
            lock (Lock)
            {
                if ((_value ??= Load()) == v) return;
                _value = v;
                try { File.WriteAllText(FilePath, v); } catch { /* best effort */ }
            }
            Changed?.Invoke(v);
        }

        private static string Load()
        {
            try { if (File.Exists(FilePath)) return File.ReadAllText(FilePath).Trim().ToUpperInvariant(); } catch { }
            return "";
        }
    }
}
