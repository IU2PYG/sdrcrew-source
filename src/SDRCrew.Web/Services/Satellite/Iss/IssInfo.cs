using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SDRCrew.Web.Services.Satellite.Iss
{
    /// <summary>A photograph shipped with the program: NASA images (not copyrighted in the US), with the catalogue id, title, date and credit.</summary>
    public sealed class IssPhoto { public string Id { get; set; } = ""; public string Title { get; set; } = ""; public string Date { get; set; } = ""; public string Credit { get; set; } = ""; public string Url => "https://images.nasa.gov/details/" + Id; }

    /// <summary>One module or component of the station: facts with their source and the place of its box in the simplified drawing (x, y, w, h on a 1000 x 560 sheet).</summary>
    public sealed class IssModule
    {
        public string Id { get; set; } = ""; public string Name { get; set; } = ""; public string Kind { get; set; } = ""; public string Status { get; set; } = "active";
        public IssText Agency { get; set; } = new(); public string LaunchDate { get; set; } = ""; public IssText Launch { get; set; } = new(); public IssText Purpose { get; set; } = new(); public IssText Size { get; set; } = new();
        public IssText Location { get; set; } = new(); public IssText Note { get; set; } = new(); public string PhotoId { get; set; } = "";
        public string SourceName { get; set; } = ""; public string SourceUrl { get; set; } = ""; public string Label { get; set; } = "";
        public double X { get; set; } public double Y { get; set; } public double W { get; set; } public double H { get; set; }
    }

    public sealed class IssHistoryEvent
    {
        public string Date { get; set; } = ""; public string Category { get; set; } = ""; public IssText Title { get; set; } = new(); public IssText Text { get; set; } = new(); public string PhotoId { get; set; } = "";
        public string SourceName { get; set; } = ""; public string SourceUrl { get; set; } = "";
    }

    public sealed class IssCrewMember
    {
        public string Name { get; set; } = ""; public IssText Nationality { get; set; } = new(); public string Agency { get; set; } = ""; public IssText Role { get; set; } = new(); public string Vehicle { get; set; } = "";
        public string Arrival { get; set; } = ""; public string Return { get; set; } = ""; public string Callsign { get; set; } = ""; public IssText Note { get; set; } = new();
    }
    public sealed class IssCrewRotation { public string Vehicle { get; set; } = ""; public string Dates { get; set; } = ""; public string Crew { get; set; } = ""; public IssText Note { get; set; } = new(); }
    public sealed class IssCrewFile
    {
        public string AsOf { get; set; } = ""; public string SourceName { get; set; } = ""; public string SourceUrl { get; set; } = ""; public string Expedition { get; set; } = ""; public IssText Note { get; set; } = new();
        public List<IssCrewMember> Members { get; set; } = new(); public List<IssCrewRotation> History { get; set; } = new();
    }
    public sealed class IssModuleFile { public string VerifiedOn { get; set; } = ""; public IssText Note { get; set; } = new(); public List<IssModule> Modules { get; set; } = new(); }
    public sealed class IssHistoryFile { public string VerifiedOn { get; set; } = ""; public IssText Note { get; set; } = new(); public List<IssHistoryEvent> Events { get; set; } = new(); }
    public sealed class IssPhotoFile { public List<IssPhoto> Photos { get; set; } = new(); }

    /// <summary>
    /// The descriptive data of the ISS tab (crew, modules, history, photo credits) as embedded JSON data files with source and date of check on every entry: they are curated by hand, never
    /// presented as live, and corrected by editing the file. A missing or damaged file gives an empty list, never invented content.
    /// </summary>
    public static class IssInfoData
    {
        private const string Prefix = "SDRCrew.Web.Services.Satellite.Iss.";
        private static readonly JsonSerializerOptions Opt = new() { PropertyNameCaseInsensitive = true };

        private static T Load<T>(string file) where T : new()
        {
            try
            {
                using var s = typeof(IssInfoData).Assembly.GetManifestResourceStream(Prefix + file); if (s == null) return new T();
                using var r = new StreamReader(s); return JsonSerializer.Deserialize<T>(r.ReadToEnd(), Opt) ?? new T();
            }
            catch (Exception) { return new T(); }
        }

        private static IssModuleFile? _modules; private static IssHistoryFile? _history; private static IssCrewFile? _crew; private static Dictionary<string, IssPhoto>? _photos;
        public static IssModuleFile Modules => _modules ??= Load<IssModuleFile>("iss_modules.json");
        public static IssHistoryFile History => _history ??= Load<IssHistoryFile>("iss_history.json");
        public static IssCrewFile Crew => _crew ??= Load<IssCrewFile>("iss_crew.json");
        public static IssPhoto? Photo(string id)
        {
            _photos ??= Load<IssPhotoFile>("iss_photos.json").Photos.ToDictionary(p => p.Id, p => p);
            return id.Length > 0 && _photos.TryGetValue(id, out var p) ? p : null;
        }
    }
}
