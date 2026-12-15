using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Neural
{
    /// <summary>One neural model SDRCrew uses, as listed in the Settings page.</summary>
    public sealed record NeuralModelInfo(string Id, string TitleIt, string TitleEn, string RoleIt, string RoleEn, string Status);

    /// <summary>A newer model offered by the project's manifest.</summary>
    public sealed record ModelUpdate(string Id, int Version, IReadOnlyList<ModelFile> Files);
    public sealed record ModelFile(string Name, string Url, string Sha256);

    /// <summary>
    /// One place for the trained models that can be replaced without a new program release (the signal classifier and the neural CW decoder).
    /// Training happens elsewhere (on the author's PC, from the examples people hand in); the program only RUNS models, locally and offline.
    /// A manifest published on the project's site (<see cref="ManifestUrl"/>) says which model version is current. A newer one is downloaded
    /// on the user's yes, its SHA-256 checked, and kept in %AppData%\SDRCrew\models\&lt;id&gt;\ ; loaders look there first (<see cref="OverridePath"/>)
    /// and fall back to the model built into the program. Whisper and RNNoise have their own download/shipping and are only listed here.
    /// </summary>
    public static class ModelHub
    {
        public const string ManifestUrl = "https://sdrcrew.com/models/manifest.json";
        public static string Folder => Path.Combine(Rtl433SettingsStore.AppDataDir, "models");
        private static string Dir(string id) => Path.Combine(Folder, id);
        private static string VersionFile(string id) => Path.Combine(Dir(id), "version.txt");

        /// <summary>The downloaded replacement for a model file, or null when there is none (use the built-in one).</summary>
        public static string? OverridePath(string id, string file)
        {
            try { var p = Path.Combine(Dir(id), file); return File.Exists(p) && File.Exists(VersionFile(id)) ? p : null; }
            catch { return null; }
        }

        /// <summary>The version of the downloaded model (0 = built-in one in use).</summary>
        public static int InstalledVersion(string id)
        {
            try { return File.Exists(VersionFile(id)) && int.TryParse(File.ReadAllText(VersionFile(id)).Trim(), out var v) ? v : 0; }
            catch { return 0; }
        }

        private static HttpClient NewClient()
        {
            var c = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew");
            return c;
        }

        /// <summary>Models in the manifest that are newer than what is installed. Empty when the manifest is empty or unreachable (a failure is thrown only when <paramref name="throwOnError"/>).</summary>
        public static async Task<List<ModelUpdate>> CheckAsync(bool throwOnError = false, CancellationToken ct = default)
        {
            var found = new List<ModelUpdate>();
            try
            {
                using var http = NewClient();
                using var doc = JsonDocument.Parse(await http.GetStringAsync(ManifestUrl, ct));
                if (!doc.RootElement.TryGetProperty("models", out var models)) return found;
                foreach (var m in models.EnumerateArray())
                {
                    var id = m.GetProperty("id").GetString() ?? ""; var ver = m.GetProperty("version").GetInt32();
                    if (id.Length == 0 || id.Any(c => !(char.IsLetterOrDigit(c) || c == '-' || c == '_')) || ver <= InstalledVersion(id)) continue;
                    var files = m.GetProperty("files").EnumerateArray()
                        .Select(f => new ModelFile(f.GetProperty("name").GetString() ?? "", f.GetProperty("url").GetString() ?? "", (f.GetProperty("sha256").GetString() ?? "").ToLowerInvariant()))
                        .Where(f => f.Name.Length > 0 && f.Name == Path.GetFileName(f.Name) && f.Url.StartsWith("https://") && f.Sha256.Length == 64).ToList();
                    if (files.Count > 0) found.Add(new ModelUpdate(id, ver, files));
                }
            }
            catch when (!throwOnError) { /* offline, no manifest yet, or unreadable: no update */ }
            return found;
        }

        /// <summary>Downloads every file of the update, checks each SHA-256, and only then puts them in place. Nothing is kept on a mismatch.</summary>
        public static async Task InstallAsync(ModelUpdate u, CancellationToken ct = default)
        {
            var staging = Dir(u.Id) + ".part";
            try
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
                Directory.CreateDirectory(staging);
                using var http = NewClient();
                foreach (var f in u.Files)
                {
                    var bytes = await http.GetByteArrayAsync(f.Url, ct);
                    if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), f.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(Loc.T($"Lo SHA-256 di {f.Name} non corrisponde: aggiornamento scartato.", $"The SHA-256 of {f.Name} does not match: update discarded."));
                    await File.WriteAllBytesAsync(Path.Combine(staging, f.Name), bytes, ct);
                }
                await File.WriteAllTextAsync(Path.Combine(staging, "version.txt"), u.Version.ToString(), ct);
                var target = Dir(u.Id);
                if (Directory.Exists(target)) Directory.Delete(target, true);
                Directory.Move(staging, target);
            }
            finally { try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { } }
        }

        /// <summary>The list shown in Settings: every neural piece of the program, what it does and which one is in use.</summary>
        public static List<NeuralModelInfo> Describe()
        {
            string Ver(string id) => InstalledVersion(id) > 0 ? Loc.T($"aggiornato (v{InstalledVersion(id)})", $"updated (v{InstalledVersion(id)})") : Loc.T("incluso nel programma", "built into the program");
            var whisper = Whisper.WhisperEngine.Ready
                ? Loc.T($"pronto ({Whisper.WhisperEngine.Current.Id})", $"ready ({Whisper.WhisperEngine.Current.Id})")
                : Loc.T("modello da scaricare (scheda SDR, Trascrizione)", "model to download (SDR tab, Transcription)");
            return new List<NeuralModelInfo>
            {
                new("whisper", "Whisper (OpenAI, via whisper.cpp)", "Whisper (OpenAI, via whisper.cpp)", "Comandi vocali e trascrizione di voce e segnali", "Voice commands and transcription of speech and signals", whisper),
                new("rnnoise", "RNNoise (Xiph.Org)", "RNNoise (Xiph.Org)", "Riduzione del rumore sull'audio stretto (cursore AI)", "Noise reduction on narrow audio (AI slider)", Loc.T("incluso nel programma", "built into the program")),
                new("cw", "DeepCW (e04)", "DeepCW (e04)", "Decodifica neurale del CW, affiancata a quella classica", "Neural CW decoding, shown next to the classic one",
                    Modes.CwNeuralDecoder.ModelAvailable ? Ver("cw") : Loc.T("modello non trovato", "model not found")),
                new("sigid", "Classificatore di segnali", "Signal classifier", "Suggerisce la famiglia di un segnale (11 famiglie), addestrato su segnali simulati", "Suggests a signal's family (11 families), trained on simulated signals",
                    SigId.SignalClassifier.Shared != null ? Ver("sigid") : Loc.T("non disponibile", "not available")),
                new("commands", "Comandi scritti e parlati", "Typed and spoken commands", "Capiti da regole (nessuna rete neurale): sempre prevedibili", "Understood by rules (no neural network): always predictable", Loc.T("regole", "rules")),
            };
        }
    }
}
