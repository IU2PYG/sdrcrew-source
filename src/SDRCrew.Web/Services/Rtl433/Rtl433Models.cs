using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SDRCrew.Web.Services.Rtl433
{
    public enum Rtl433CaptureMode
    {
        /// <summary>Normal decode dashboard: rtl_433 -F json -M level (+ optional -A pulse analyzer text).</summary>
        Monitor,

        /// <summary>Save raw I/Q samples to disk for offline analysis / reverse engineering: rtl_433 -S ...</summary>
        RawRecording,
    }

    public class Rtl433Settings
    {
        public string Frequency { get; set; } = "433.92M";
        public string Gain { get; set; } = "auto";
        public int DeviceIndex { get; set; }
        public int PpmError { get; set; }
        public bool EnablePulseAnalyzer { get; set; }

        /// <summary>Experimental: decode with SDRCrew's own C# port of rtl_433 (about 80 sensor models) instead of running rtl_433.exe.</summary>
        public bool UseNativeDecoder { get; set; } = true;

        /// <summary>Set once the native decoder was made the default for an existing settings file (2026-11-23): from then on the user's own choice is kept.</summary>
        public bool NativeDefaultApplied { get; set; }

        /// <summary>Native decoder: also the decoders that rtl_433 keeps off by default (generic flex specs and the like): more devices, more false alarms.</summary>
        public bool NativeAllDecoders { get; set; }

        /// <summary>Native decoder: also listen for LoRa packets (Cotech weather station, LoRaWAN frames). Needs 1 MS/s or more and uses a lot of processor.</summary>
        public bool NativeLora { get; set; }

        /// <summary>Native decoder: the secret seeds of the Vivint door/window sensors, "0019-0507610=05c9, 0019-0507743=dda9" (up to 8, like rtl_433's -R 342:...).</summary>
        public string VivintSeeds { get; set; } = "";

        /// <summary>Native decoder, LoRa: the keys of the LoRaWAN devices to verify and decrypt, "nwkskey=..,appskey=..,devaddr=.. ; appkey=..,devaddr=.." (one device per ";"; "port=5" for the ELSYS sensors).</summary>
        public string LoraWanKeys { get; set; } = "";

        /// <summary>Lowers rtl_433's pulse-detection threshold (-Y autolevel -Y minsnr=3) to catch
        /// weaker/shorter bursts (e.g. low-power car/gate remotes), at the cost of more noise blips.</summary>
        public bool HighSensitivity { get; set; }

        public string ExtraArguments { get; set; } = "";
        public string RecordingFolder { get; set; } = "";
        public string RecordingSignalFilter { get; set; } = "unknown"; // all | unknown | known
    }

    /// <summary>Persists <see cref="Rtl433Settings"/> under %AppData%\SDRCrew.</summary>
    public class Rtl433SettingsStore
    {
        private readonly string _path = Path.Combine(AppDataDir, "rtl433_settings.json");
        private readonly object _lock = new();
        private Rtl433Settings? _cached;

        public static string AppDataDir
        {
            get
            {
                // one definition for the whole program (SDRCREW_DATA_DIR: tests and tools use a folder of their own instead of the user's settings)
                return SDRCrew.Web.Services.PlatformPaths.UserDataDir;
            }
        }

        public Rtl433Settings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try
                {
                    if (File.Exists(_path))
                        _cached = JsonSerializer.Deserialize<Rtl433Settings>(File.ReadAllText(_path));
                }
                catch { /* corrupt settings file - fall back to defaults */ }

                _cached ??= new Rtl433Settings();
                if (!_cached.NativeDefaultApplied)
                {
                    // the native decoder is now the default; an older settings file saved "off" only because that used to be the default
                    _cached.UseNativeDecoder = true; _cached.NativeDefaultApplied = true;
                    try { File.WriteAllText(_path, JsonSerializer.Serialize(_cached, new JsonSerializerOptions { WriteIndented = true })); } catch { }
                }
                if (string.IsNullOrWhiteSpace(_cached.RecordingFolder))
                    _cached.RecordingFolder = SDRCrew.Web.Services.PlatformPaths.Under(SDRCrew.Web.Services.PlatformPaths.Documents, "registrazioni-433");
                return _cached;
            }
        }

        public void Save(Rtl433Settings settings)
        {
            lock (_lock)
            {
                _cached = settings;
                File.WriteAllText(_path, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
    }

    /// <summary>
    /// One decoded event from rtl_433's "-F json -M level" output. Field sets differ wildly
    /// between protocols, so common fields are surfaced explicitly and everything else is kept
    /// in <see cref="ExtraFields"/>.
    /// </summary>
    public class Rtl433Reading
    {
        [JsonPropertyName("time")] public string? Time { get; set; }
        [JsonPropertyName("model")] public string? Model { get; set; }
        [JsonPropertyName("id")] public JsonElement Id { get; set; }
        [JsonPropertyName("channel")] public JsonElement Channel { get; set; }
        [JsonPropertyName("battery_ok")] public double? BatteryOk { get; set; }
        [JsonPropertyName("temperature_C")] public double? TemperatureC { get; set; }
        [JsonPropertyName("humidity")] public double? Humidity { get; set; }
        [JsonPropertyName("pressure_kPa")] public double? PressureKPa { get; set; }
        [JsonPropertyName("pressure_hPa")] public double? PressureHPa { get; set; }
        [JsonPropertyName("wind_avg_km_h")] public double? WindAvgKmH { get; set; }
        [JsonPropertyName("rain_mm")] public double? RainMm { get; set; }
        [JsonPropertyName("rssi")] public double? Rssi { get; set; }
        [JsonPropertyName("snr")] public double? Snr { get; set; }
        [JsonPropertyName("freq")] public double? FreqMHz { get; set; }
        [JsonExtensionData] public Dictionary<string, JsonElement>? ExtraFields { get; set; }

        /// <summary>The raw JSON line exactly as emitted by rtl_433, kept for the detail/export view.</summary>
        [JsonIgnore] public string RawJson { get; set; } = string.Empty;
        /// <summary>Local time the app received the reading.</summary>
        [JsonIgnore] public DateTime ReceivedAt { get; set; } = DateTime.Now;

        [JsonIgnore] public string IdText => Id.ValueKind == JsonValueKind.Undefined ? string.Empty : (Id.ToString() ?? string.Empty);
        [JsonIgnore] public string ChannelText => Channel.ValueKind == JsonValueKind.Undefined ? string.Empty : (Channel.ToString() ?? string.Empty);

        /// <summary>Stable key identifying "the same physical device" across readings.</summary>
        [JsonIgnore] public string DeviceKey => $"{Model}|{IdText}|{ChannelText}";
    }

    public class HistoryPoint
    {
        public DateTime Time { get; set; }
        public double? TemperatureC { get; set; }
        public double? Humidity { get; set; }
        public double? RainMm { get; set; }
        public double? Rssi { get; set; }
    }

    /// <summary>Aggregate for one physical device, keyed by model+id+channel.</summary>
    public class Rtl433DeviceState
    {
        public string DeviceKey { get; }
        public string Model { get; }
        public string Id { get; }
        public string Channel { get; }

        public DateTime FirstSeen { get; set; }
        public DateTime LastSeen { get; set; }
        public int ReadingCount { get; set; }
        public Rtl433Reading? LastReading { get; set; }

        public string? CustomName { get; set; }
        public string? Location { get; set; }

        /// <summary>Most recent readings, newest last. Capped by the store.</summary>
        public List<Rtl433Reading> RecentReadings { get; } = new();

        /// <summary>Numeric history for charting, newest last. Capped by the store.</summary>
        public List<HistoryPoint> History { get; } = new();

        public Rtl433DeviceState(string deviceKey, string model, string id, string channel)
        {
            DeviceKey = deviceKey;
            Model = model;
            Id = id;
            Channel = channel;
        }

        public string DisplayName => string.IsNullOrWhiteSpace(CustomName) ? Model : CustomName!;
    }

    /// <summary>
    /// A burst of pulses rtl_433's pulse analyzer (-A) detected but could not match to any known
    /// decoder - e.g. a car remote's rolling code. Only "something transmitted just now".
    /// </summary>
    public class Rtl433UnknownSignal
    {
        public DateTime Time { get; set; }
        public string? ModulationGuess { get; set; }
    }

    public class Rtl433CatalogEntry
    {
        [JsonPropertyName("model")] public string Model { get; set; } = "";
        [JsonPropertyName("displayName")] public string DisplayName { get; set; } = "";
        [JsonPropertyName("manufacturer")] public string Manufacturer { get; set; } = "";
        [JsonPropertyName("category")] public string Category { get; set; } = "generic";
        [JsonPropertyName("description")] public string Description { get; set; } = "";
        /// <summary>English text for the few entries whose description is written in Italian.</summary>
        [JsonPropertyName("descriptionEn")] public string? DescriptionEn { get; set; }
        [JsonPropertyName("modulation")] public string? Modulation { get; set; }
        [JsonPropertyName("dataFields")] public List<string> DataFields { get; set; } = new();
    }

    /// <summary>
    /// Catalog of every device model string rtl_433 can emit (~340 entries: weather sensors, TPMS,
    /// remotes, security, energy meters...), loaded from data/rtl433_catalog.json - generated from the
    /// rtl_433 C sources by the earlier standalone RTL433Monitor project.
    /// </summary>
    public static class Rtl433Catalog
    {
        private static readonly Dictionary<string, Rtl433CatalogEntry> ByModel = Load();

        private static Dictionary<string, Rtl433CatalogEntry> Load()
        {
            var path = Path.Combine(AppContext.BaseDirectory, "data", "rtl433_catalog.json");
            if (!File.Exists(path))
                return new Dictionary<string, Rtl433CatalogEntry>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var list = JsonSerializer.Deserialize<List<Rtl433CatalogEntry>>(File.ReadAllText(path),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (!Loc.Italian) foreach (var e in list ?? new()) TranslateToEnglish(e);
                return (list ?? new()).GroupBy(e => e.Model, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                return new Dictionary<string, Rtl433CatalogEntry>(StringComparer.OrdinalIgnoreCase);
            }
        }

        // the catalogue file is written in Italian (field names, modulation text); English for the ones that differ
        private static readonly Dictionary<string, string> EnglishFields = new(StringComparer.Ordinal)
        {
            ["Allarme"] = "Alarm", ["Codice"] = "Code", ["Comando"] = "Command", ["Contatore"] = "Counter", ["Corrente"] = "Current",
            ["Direzione vento"] = "Wind direction", ["Distanza temporale"] = "Time distance", ["Energia"] = "Energy",
            ["Fulmini rilevati"] = "Lightning detected", ["Indice UV"] = "UV index", ["Intensità pioggia"] = "Rain rate",
            ["Livello"] = "Level", ["Luminosità"] = "Light", ["Manomissione"] = "Tamper", ["Pioggia"] = "Rain", ["Potenza"] = "Power",
            ["Pressione"] = "Pressure", ["Pressione atmosferica"] = "Atmospheric pressure", ["Pulsante"] = "Button", ["Raffica"] = "Gust",
            ["Sequenza"] = "Sequence", ["Stato"] = "Status", ["Stato batteria"] = "Battery status", ["Taste"] = "Key",
            ["Temperatura"] = "Temperature", ["Temperatura 1"] = "Temperature 1", ["Temperatura 2"] = "Temperature 2",
            ["Tensione"] = "Voltage", ["Tensione batteria"] = "Battery voltage", ["Umidità"] = "Humidity", ["Umidità 1"] = "Humidity 1",
            ["Umidità 2"] = "Humidity 2", ["Umidità terreno"] = "Soil moisture", ["Unità"] = "Unit", ["Vento (media)"] = "Wind (average)",
        };

        private static void TranslateToEnglish(Rtl433CatalogEntry e)
        {
            if (!string.IsNullOrWhiteSpace(e.DescriptionEn)) e.Description = e.DescriptionEn;
            for (var i = 0; i < e.DataFields.Count; i++)
            {
                if (EnglishFields.TryGetValue(e.DataFields[i], out var en)) e.DataFields[i] = en;
                // any other language: the field name through the translation table (English text -> translated)
                if (Loc.Code != "en") e.DataFields[i] = Loc.Translate(Loc.Code, e.DataFields[i]);
            }
            if (e.Modulation != null)
                e.Modulation = e.Modulation.Replace("(frequenza)", "(frequency)").Replace("(ampiezza)", "(amplitude)")
                    .Replace("codifica Manchester", "Manchester coding").Replace("PIWM a duty-cycle", "duty-cycle PIWM")
                    .Replace("(variante Oregon Scientific v1)", "(Oregon Scientific v1 variant)");
        }

        public static Rtl433CatalogEntry Lookup(string? model)
        {
            if (!string.IsNullOrWhiteSpace(model) && ByModel.TryGetValue(model, out var entry)) return entry;
            return new Rtl433CatalogEntry
            {
                Model = model ?? "",
                DisplayName = model ?? Loc.T("Sensore sconosciuto", "Unknown sensor"),
                Manufacturer = Loc.T("Non catalogato", "Not in catalogue"),
                Category = "generic",
                Description = Loc.T("Modello non presente nel catalogo (potrebbe essere stato aggiunto in una versione più recente di rtl_433). rtl_433 lo ha comunque decodificato correttamente: usa il nome del modello per cercare informazioni online.",
                                    "Model not in the catalogue (it may have been added in a newer version of rtl_433). rtl_433 decoded it correctly anyway: use the model name to look for information online."),
            };
        }

        public static int Count => ByModel.Count;
    }
}
