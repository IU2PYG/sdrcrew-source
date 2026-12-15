using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SDRCrew.Web.Services.Satellite.Iss
{
    public sealed class IssText { [JsonPropertyName("it")] public string It { get; set; } = ""; [JsonPropertyName("en")] public string En { get; set; } = ""; public string Local => Loc.T(It, string.IsNullOrEmpty(En) ? It : En); }

    /// <summary>One ISS radio frequency with its service, mode, status, date of the last check and source. Direction is the satellite's: "down" is what you receive.</summary>
    public sealed class IssFrequency
    {
        public string Id { get; set; } = ""; public double Mhz { get; set; } public string Band { get; set; } = ""; public string Direction { get; set; } = ""; public string Mode { get; set; } = "";
        public string Service { get; set; } = ""; public string Ctcss { get; set; } = ""; public string Status { get; set; } = "";
        public IssText Activity { get; set; } = new(); public IssText Tech { get; set; } = new(); public IssText Notes { get; set; } = new();
        public string SourceName { get; set; } = ""; public string SourceUrl { get; set; } = ""; public string SourceDate { get; set; } = "";
        [JsonIgnore] public bool IsDown => Direction == "down";
        [JsonIgnore] public bool IsListenable => IsDown && Status is "operational" or "testing" or "events";
    }

    /// <summary>The ISS frequency table, shipped as a data file (iss_frequencies.json, embedded) so that a correction never needs new code: every entry carries its status, the date it was checked and its source.</summary>
    public sealed class IssFrequencyTable
    {
        public int Version { get; set; } public string VerifiedOn { get; set; } = ""; public string Note { get; set; } = ""; public List<IssFrequency> Entries { get; set; } = new();
        private const string ResourceName = "SDRCrew.Web.Services.Satellite.Iss.iss_frequencies.json";
        private static IssFrequencyTable? _cached;

        public static IssFrequencyTable Load()
        {
            if (_cached != null) return _cached;
            try
            {
                using var s = typeof(IssFrequencyTable).Assembly.GetManifestResourceStream(ResourceName); if (s == null) return _cached = new();
                using var r = new StreamReader(s); return _cached = JsonSerializer.Deserialize<IssFrequencyTable>(r.ReadToEnd(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
            }
            catch (Exception) { return _cached = new(); }
        }

        public static string BandOf(double mhz) => mhz < 300 ? "VHF" : mhz < 1000 ? "UHF" : "SHF";
    }
}
