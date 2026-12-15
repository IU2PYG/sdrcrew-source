using System;
using System.Formats.Tar;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.SigId
{
    /// <summary>
    /// Downloads the Artemis-Database database on request from the official release (github.com/AresValley/Artemis-Database),
    /// checks the SHA-256 that GitHub publishes for the file, and unpacks it into %AppData%\SDRCrew\sigid\v&lt;N&gt;.
    /// </summary>
    public static class SigIdDownloader
    {
        private const string LatestApi = "https://api.github.com/repos/AresValley/Artemis-Database/releases/latest";

        public sealed record Release(string Tag, int Version, string AssetName, string Url, long Size, string Sha256);

        private static HttpClient NewClient()
        {
            var c = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew");
            c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return c;
        }

        /// <summary>Looks up the latest release and its database archive (the .tar asset) with the hash GitHub gives for it.</summary>
        public static async Task<Release> GetLatestAsync(CancellationToken ct = default)
        {
            using var http = NewClient();
            using var doc = JsonDocument.Parse(await http.GetStringAsync(LatestApi, ct));
            var root = doc.RootElement;
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            foreach (var a in root.GetProperty("assets").EnumerateArray())
            {
                var name = a.GetProperty("name").GetString() ?? "";
                if (!name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)) continue;
                var digest = a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "";
                if (!digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("La release non indica lo SHA-256 del file: scaricamento annullato.");
                var digits = new string(tag.Where(char.IsDigit).ToArray());
                _ = int.TryParse(digits, out var ver);
                return new Release(tag, ver, name, a.GetProperty("browser_download_url").GetString() ?? "", a.GetProperty("size").GetInt64(), digest[7..].ToLowerInvariant());
            }
            throw new InvalidOperationException("Nessun archivio .tar nell'ultima release di Artemis-Database.");
        }

        /// <summary>Downloads, verifies and unpacks a release. Returns the folder holding data.sqlite and media. Nothing is kept if the hash differs.</summary>
        public static async Task<string> InstallAsync(Release rel, IProgress<(string Phase, double Fraction)>? progress = null, CancellationToken ct = default)
        {
            Directory.CreateDirectory(SigIdDatabase.Folder);
            var tmp = Path.Combine(SigIdDatabase.Folder, "download.tmp");
            var target = Path.Combine(SigIdDatabase.Folder, "v" + rel.Version);
            var staging = target + ".part";
            try
            {
                using (var http = NewClient())
                using (var resp = await http.GetAsync(rel.Url, HttpCompletionOption.ResponseHeadersRead, ct))
                {
                    resp.EnsureSuccessStatusCode();
                    var total = resp.Content.Headers.ContentLength ?? rel.Size;
                    await using var src = await resp.Content.ReadAsStreamAsync(ct);
                    await using var dst = File.Create(tmp);
                    var buf = new byte[81920]; long done = 0; int n;
                    while ((n = await src.ReadAsync(buf, ct)) > 0)
                    {
                        await dst.WriteAsync(buf.AsMemory(0, n), ct);
                        done += n;
                        progress?.Report(("download", total > 0 ? (double)done / total : 0));
                    }
                }

                progress?.Report(("verifica", 0));
                string hash;
                await using (var fs = File.OpenRead(tmp)) hash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
                if (hash != rel.Sha256) throw new InvalidDataException("Lo SHA-256 del file scaricato non corrisponde a quello della release: file scartato.");

                progress?.Report(("estrazione", 0));
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
                Directory.CreateDirectory(staging);
                await Task.Run(() => TarFile.ExtractToDirectory(tmp, staging, true), ct);
                if (!File.Exists(SigIdDatabase.SqlitePath(staging))) throw new InvalidDataException("L'archivio non contiene data.sqlite.");

                if (Directory.Exists(target)) Directory.Delete(target, true);
                Directory.Move(staging, target);
                // keep only the newest version
                foreach (var old in Directory.GetDirectories(SigIdDatabase.Folder, "v*"))
                    if (!string.Equals(old, target, StringComparison.OrdinalIgnoreCase)) { try { Directory.Delete(old, true); } catch { } }
                progress?.Report(("fatto", 1));
                return target;
            }
            finally
            {
                try { File.Delete(tmp); } catch { }
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
            }
        }
    }
}
