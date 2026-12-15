using System.Text.Json;
using System.Text.Json.Serialization;

namespace SDRCrew.Web.Models
{
    // Mirrors the subset of rtl_433 -F json fields the UI cares about; unmapped fields are
    // simply ignored by System.Text.Json, and RawJson keeps the full original line for export.
    public class SensorReading
    {
        [JsonPropertyName("time")] public string? Time { get; set; }
        [JsonPropertyName("model")] public string? Model { get; set; }
        [JsonPropertyName("id")] public JsonElement? Id { get; set; }
        [JsonPropertyName("channel")] public int? Channel { get; set; }
        [JsonPropertyName("battery_ok")] public double? BatteryOk { get; set; }
        [JsonPropertyName("temperature_C")] public double? TemperatureC { get; set; }
        [JsonPropertyName("humidity")] public double? Humidity { get; set; }
        [JsonPropertyName("rain_mm")] public double? RainMm { get; set; }
        [JsonPropertyName("wind_avg_km_h")] public double? WindAvgKmH { get; set; }
        [JsonPropertyName("wind_dir_deg")] public double? WindDirDeg { get; set; }
        [JsonPropertyName("rssi")] public double? Rssi { get; set; }
        [JsonPropertyName("snr")] public double? Snr { get; set; }
        [JsonPropertyName("noise")] public double? Noise { get; set; }

        [JsonIgnore] public string RawJson { get; set; } = "";
    }
}
