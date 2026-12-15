using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Desktop.Views.Dv
{
    // The "Trasmissioni" and "Stazioni ascoltate" tables survive closing the program: %AppData%\SDRCrew\dv_history.json.
    public class DvCallDto
    {
        public DateTime Start { get; set; }
        public DateTime LastActivity { get; set; }
        public string RepeaterId { get; set; } = "";
        public string RepeaterCallsign { get; set; } = "";
        public string Slot { get; set; } = "";
        public string ColorCode { get; set; } = "";
        public string TgId { get; set; } = "";
        public string TgName { get; set; } = "";
        public uint OperatorId { get; set; }
        public string Callsign { get; set; } = "";
        public string Name { get; set; } = "";
        public string City { get; set; } = "";
    }

    public class DvHeardDto
    {
        public string Callsign { get; set; } = "";
        public string Name { get; set; } = "";
        public string Location { get; set; } = "";
        public string Source { get; set; } = "";
        public string DmrId { get; set; } = "";
        public string Talkgroup { get; set; } = "";
        public DateTime LastHeard { get; set; }
        public int Count { get; set; }
    }

    public class DvHistory
    {
        public List<DvCallDto> Calls { get; set; } = new();
        public List<DvHeardDto> Heard { get; set; } = new();
    }

    public static class DvHistoryStore
    {
        private static string PathFile => System.IO.Path.Combine(Rtl433SettingsStore.AppDataDir, "dv_history.json");

        public static DvHistory Load()
        {
            try { if (File.Exists(PathFile)) return JsonSerializer.Deserialize<DvHistory>(File.ReadAllText(PathFile)) ?? new(); }
            catch { /* corrupt file: start empty */ }
            return new();
        }

        public static void Save(DvHistory h)
        {
            try
            {
                Directory.CreateDirectory(Rtl433SettingsStore.AppDataDir);
                var tmp = PathFile + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(h));
                File.Move(tmp, PathFile, true);
            }
            catch { /* best effort */ }
        }
    }
}
