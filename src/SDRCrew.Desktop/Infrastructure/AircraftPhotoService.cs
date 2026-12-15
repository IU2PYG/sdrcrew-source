using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace SDRCrew.Desktop.Infrastructure
{
    /// <summary>A photo of an aircraft: the file kept in the local cache, who took it and the page it comes from (shown next to the photo, as the service asks).</summary>
    public sealed record AircraftPhoto(string File, string Photographer, string Link);

    /// <summary>
    /// Photo of an aircraft by its ICAO hex address, from the public Planespotters.net photo API. Online only: nothing is sent but the hex address of the aircraft
    /// (already public on the air). Found photos are kept in a local folder, and an aircraft without a photo is remembered for the session, so each aircraft is asked once.
    /// </summary>
    public static class AircraftPhotoService
    {
        private static readonly HttpClient Http = Create();
        private static readonly ConcurrentDictionary<string, Task<AircraftPhoto?>> Cache = new();
        private static string Folder => Path.Combine(SDRCrew.Web.Services.AppPaths.UserDataDir, "aircraft-photos");

        private static HttpClient Create()
        {
            var http = new HttpClient(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew/1.0 (+https://sdrcrew.com)");      // the service asks for a contact address in the user agent
            return http;
        }

        public static Task<AircraftPhoto?> GetAsync(string icaoHex)
        {
            var hex = icaoHex.Trim().ToUpperInvariant();
            if (hex.Length != 6) return Task.FromResult<AircraftPhoto?>(null);
            var t = Cache.GetOrAdd(hex, Fetch);
            // a failure (no network) is not remembered: the next click tries again
            _ = t.ContinueWith(x => { if (x.IsFaulted) Cache.TryRemove(hex, out _); }, TaskContinuationOptions.OnlyOnFaulted);
            return t;
        }

        private static async Task<AircraftPhoto?> Fetch(string hex)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                var meta = Path.Combine(Folder, hex + ".json");
                var img = Path.Combine(Folder, hex + ".jpg");
                if (File.Exists(meta))
                {
                    var saved = JsonSerializer.Deserialize<Saved>(await File.ReadAllTextAsync(meta));
                    if (saved != null && !(saved.None && (DateTime.UtcNow - saved.Stamp).TotalDays > 7))      // "no photo" is asked again after a week
                        return saved.None ? null : File.Exists(img) ? new AircraftPhoto(img, saved.Photographer, saved.Link) : null;
                }
                using var doc = JsonDocument.Parse(await Http.GetStringAsync("https://api.planespotters.net/pub/photos/hex/" + hex));
                if (!doc.RootElement.TryGetProperty("photos", out var photos) || photos.GetArrayLength() == 0)
                {
                    await File.WriteAllTextAsync(meta, JsonSerializer.Serialize(new Saved { None = true, Stamp = DateTime.UtcNow }));
                    return null;
                }
                var p = photos[0];
                var src = p.TryGetProperty("thumbnail_large", out var tl) ? tl.GetProperty("src").GetString() : p.GetProperty("thumbnail").GetProperty("src").GetString();
                if (string.IsNullOrEmpty(src)) return null;
                await File.WriteAllBytesAsync(img, await Http.GetByteArrayAsync(src));
                var who = p.TryGetProperty("photographer", out var ph) ? ph.GetString() ?? "" : "";
                var link = p.TryGetProperty("link", out var lk) ? lk.GetString() ?? "" : "";
                await File.WriteAllTextAsync(meta, JsonSerializer.Serialize(new Saved { Photographer = who, Link = link, Stamp = DateTime.UtcNow }));
                return new AircraftPhoto(img, who, link);
            }
            catch (HttpRequestException) { throw; }
            catch (TaskCanceledException) { throw; }
            catch { return null; }
        }

        private sealed class Saved { public bool None { get; set; } public string Photographer { get; set; } = ""; public string Link { get; set; } = ""; public DateTime Stamp { get; set; } }
    }
}
