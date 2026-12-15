using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services.Scanner;

namespace SDRCrew.Desktop.Views.Scanner
{
    public enum ScanSourceKind { Range, FrequencyList, Memories }

    public class ScannerSettings
    {
        public int DeviceIndex { get; set; }
        public int NeuralLevel { get; set; }        // RNNoise noise suppression, 0 = off
        public bool GainAuto { get; set; } = true;
        public int Gain { get; set; }               // dB, used only when GainAuto is false
        public int PpmError { get; set; }
        public bool RtlAgc { get; set; }
        public bool OffsetTuning { get; set; }
        public int DirectSamplingMode { get; set; }

        public ScanSourceKind Source { get; set; } = ScanSourceKind.Range;
        public double RangeStartMHz { get; set; } = 145.500;
        public double RangeEndMHz { get; set; } = 145.800;
        public double RangeStepKHz { get; set; } = 12.5;
        public DemodMode RangeMode { get; set; } = DemodMode.Nfm;
        public string FrequencyList { get; set; } = "145.500 145.525 145.550";
        public DemodMode ListMode { get; set; } = DemodMode.Nfm;
        public string MemoryGroup { get; set; } = "";

        public int SquelchDb { get; set; } = 12;
        public double ResumeDelaySeconds { get; set; } = 2.0;
        public double PriorityIntervalSeconds { get; set; } = 10;
        public bool Verbose { get; set; }
        public bool AddPriorityMemories { get; set; } = true;

        public int VolumePercent { get; set; } = 80;
        public bool Muted { get; set; }

        public double ToneScanMHz { get; set; } = 145.525;
        public DemodMode ToneScanMode { get; set; } = DemodMode.Nfm;

        public List<long> LockedFrequencies { get; set; } = new();
    }

    // What is stored for one memory channel (only channels with a frequency are written).
    public class MemoryDto
    {
        public int Number { get; set; }
        public string Name { get; set; } = "";
        public double FrequencyMHz { get; set; }
        public DemodMode Mode { get; set; } = DemodMode.Nfm;
        public int SquelchDb { get; set; }
        public string Ctcss { get; set; } = "";
        public string Dcs { get; set; } = "";
        public bool DcsInverted { get; set; }
        public string Notes { get; set; } = "";
        public bool Lockout { get; set; }
        public bool Priority { get; set; }
        public string Group { get; set; } = "";
    }

    // %AppData%\SDRCrew\scanner_settings.json, scanner_memories.json, scanner_history.json
    public class ScannerStore
    {
        public const int MaxHistory = 5000;
        private static readonly string Dir = SDRCrew.Web.Services.PlatformPaths.UserDataDir;
        private static readonly JsonSerializerOptions Options = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() },
        };

        private static string PathOf(string name) => Path.Combine(Dir, name);

        private static T Read<T>(string name, Func<T> fallback)
        {
            try
            {
                var p = PathOf(name);
                if (File.Exists(p)) return JsonSerializer.Deserialize<T>(File.ReadAllText(p), Options) ?? fallback();
            }
            catch { /* unreadable: start over */ }
            return fallback();
        }

        private static void Write<T>(string name, T value)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var tmp = PathOf(name) + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
                File.Move(tmp, PathOf(name), overwrite: true);
            }
            catch { /* disk full / locked: the next save retries */ }
        }

        public ScannerSettings LoadSettings() => Read("scanner_settings.json", () => new ScannerSettings());
        public void SaveSettings(ScannerSettings s) => Write("scanner_settings.json", s);
        public List<MemoryDto> LoadMemories() => Read("scanner_memories.json", () => new List<MemoryDto>());
        public void SaveMemories(List<MemoryDto> m) => Write("scanner_memories.json", m);
        public List<ScanHit> LoadHistory() => Read("scanner_history.json", () => new List<ScanHit>());
        public void SaveHistory(List<ScanHit> h) => Write("scanner_history.json", h);
    }
}
