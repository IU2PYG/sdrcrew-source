using System;
using System.IO;
using System.Text.Json;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services
{
    public class DvSettings
    {
        public int DeviceIndex { get; set; }
        public long FrequencyHz { get; set; } = 430_850_000;
        public int Gain { get; set; }            // legacy: 0 = hardware AGC (dsd-neo scale 0-49); migrated to the two fields below
        public bool GainMigrated { get; set; }
        public bool TunerAgc { get; set; } = true;   // tuner AGC on -> dsd-neo gain 0
        public int ManualGainTenthsDb { get; set; } = 364;
        public string ListCountry { get; set; } = "Italy"; // repeater list filter: "" = all countries
        public int PpmError { get; set; }  // crystal correction: no honest default for a dongle we've never seen, starts at 0
        public int VolumePercent { get; set; } = 80;
        public bool Muted { get; set; }
        public bool RecordCalls { get; set; }     // one audio file per call, named with the call identifiers
        public int RecordFormat { get; set; }      // 0 WAV, 1 MP3, 2 FLAC
        public bool LogActivity { get; set; }      // daily .txt with one line per call
        public bool Trunking { get; set; }         // follow the calls of a P25 trunked system (the tuned frequency is its control channel)
        public string TrunkTalkgroups { get; set; } = "";  // talkgroups to follow, empty = all
        public string DmrChannelMap { get; set; } = "";   // DMR trunking: one line per channel, number and frequency (MHz)

        // Raw frequency sweep (DvFrequencySweepScanner).
        public double SweepStartMHz { get; set; } = 430.0;
        public double SweepEndMHz { get; set; } = 432.0;
        public double SweepStepKHz { get; set; } = 6.25;
    }

    /// <summary>Persists <see cref="DvSettings"/> under %AppData%\SDRCrew.</summary>
    public class DvSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "dv_settings.json");
        private readonly object _lock = new();
        private DvSettings? _cached;

        public DvSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try { if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<DvSettings>(File.ReadAllText(_path)); }
                catch { /* corrupt file - defaults */ }
                return _cached ??= new DvSettings();
            }
        }

        public void Save(DvSettings settings)
        {
            lock (_lock)
            {
                _cached = settings;
                try { File.WriteAllText(_path, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true })); } catch { }
            }
        }
    }
}
