using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Whisper
{
    /// <summary>One transcribed stretch of speech. Confidence is the mean probability Whisper gave to its own words (0..1).</summary>
    public sealed record WhisperResult(string Text, double Confidence);

    /// <summary>
    /// Local speech-to-text: OpenAI Whisper (MIT) run by our own code on ONNX Runtime (<see cref="Native.WhisperModel"/>: log-mel spectrogram, encoder, greedy decoder with cache,
    /// byte-level BPE tokenizer). The model files (8-bit ONNX conversion by onnx-community: 23 + 54 MB for "base", 92 + 157 MB for "small", plus the small tokenizer files) are not
    /// part of the program: they are downloaded on request from Hugging Face and each file's SHA-256 is checked against the pinned value below.
    /// </summary>
    public static class WhisperEngine
    {
        /// <summary>One file of a model: its name on disk, where it is on the server (relative to the repository) and the SHA-256 published for it.</summary>
        public sealed record ModelFile(string Name, string Remote, long Size, string Sha256);

        /// <summary>A language model the user can download.</summary>
        public sealed record Model(string Id, string Repo, ModelFile[] Files)
        {
            public long Size => Files.Sum(f => f.Size);
            public string Label => Id == "base" ? Loc.T($"Base ({Size / 1048576} MB, veloce)", $"Base ({Size / 1048576} MB, fast)")
                                                 : Loc.T($"Small ({Size / 1048576} MB, più preciso)", $"Small ({Size / 1048576} MB, more accurate)");
            public string Url(ModelFile f) => "https://huggingface.co/" + Repo + "/resolve/main/" + f.Remote;
            public string Folder => Path.Combine(ModelFolder, Id);
        }

        // the tokenizer files are the same for both models
        private static readonly ModelFile Vocab = new("vocab.json", "vocab.json", 1_036_584, "50d6a919f0a0601d56a04eb583c780d18553aa388254ba3158eb6a00f13e2c1a");
        private static readonly ModelFile Merges = new("merges.txt", "merges.txt", 493_869, "2df2990a395e35e8dfbc7511e08c12d56018d8d04691e0133e5d63b21e154dc6");
        private static readonly ModelFile Added = new("added_tokens.json", "added_tokens.json", 34_604, "9715fd2243b6f06a5858b5e32950d2853f73dd5bc201aafcf76f5082a2d8acd1");

        public static readonly Model[] Models =
        {
            new("base", "onnx-community/whisper-base", new ModelFile[]
            {
                new("encoder_model_uint8.onnx", "onnx/encoder_model_uint8.onnx", 23_201_314, "5862993336bf33acd23736071aae2b32261d3b1b2f37780194460d4ef974dd46"),
                new("decoder_model_merged_int8.onnx", "onnx/decoder_model_merged_int8.onnx", 53_693_315, "fa3ef9902734ce5ae6f9ef2bdb2ba9a6c4b5785b09f4f420ce036573dc9d090b"),
                new("generation_config.json", "generation_config.json", 3_832, "61070cf8de25b1e9256e8e102ded49d8d24a8369ed36ef84fdf21549e68125a0"), Vocab, Merges, Added,
            }),
            new("small", "onnx-community/whisper-small", new ModelFile[]
            {
                new("encoder_model_uint8.onnx", "onnx/encoder_model_uint8.onnx", 92_326_160, "a43a83f3c5361cd591cfa7c36f14b43cf7cb22f47a415cc14a8d557be800fa92"),
                new("decoder_model_merged_int8.onnx", "onnx/decoder_model_merged_int8.onnx", 156_750_845, "ec07c3cbb64172c39791e26ee870a65ac22b458c36722bfe2776b3dbf741e0c9"),
                new("generation_config.json", "generation_config.json", 3_893, "f538b28220c6a6d6f1af1458d4141cacb4ef4963df3de98a19490440c412ddf0"), Vocab, Merges, Added,
            }),
        };

        /// <summary>The app language as a Whisper language code (Whisper knows every language the app offers).</summary>
        public static string AppLanguageCode => Loc.Code is "it" or "fr" or "de" or "es" or "pt" ? Loc.Code : "en";

        private static string LangPath => Path.Combine(ModelFolder, "language.txt");
        /// <summary>The language Whisper listens for. Default: the app's own language, because "auto" guesses wrong on weak signals (Greek or Spanish out of noise).</summary>
        public static string Language
        {
            get { try { var l = File.Exists(LangPath) ? File.ReadAllText(LangPath).Trim() : ""; return l.Length > 0 ? l : AppLanguageCode; } catch { return AppLanguageCode; } }
            set { try { Directory.CreateDirectory(ModelFolder); File.WriteAllText(LangPath, value); } catch { } }
        }

        private static string KeywordsPath => Path.Combine(ModelFolder, "keywords.txt");
        /// <summary>Words that raise an alert when heard in a transcript (comma separated).</summary>
        public static string Keywords
        {
            get { try { return File.Exists(KeywordsPath) ? File.ReadAllText(KeywordsPath).Trim() : Loc.Code == "fr" ? "mayday, pan pan, urgence, détresse, au secours" : Loc.Code == "de" ? "mayday, pan pan, notfall, seenot, hilfe" : Loc.Code == "es" ? "mayday, pan pan, emergencia, socorro, auxilio, ayuda" : Loc.Code == "pt" ? "mayday, pan pan, emergência, socorro, ajuda" : Loc.Code == "en" ? "mayday, pan pan, emergency, distress, help" : "mayday, pan pan, emergenza, soccorso, aiuto"; } catch { return ""; } }
            set { try { Directory.CreateDirectory(ModelFolder); File.WriteAllText(KeywordsPath, value ?? ""); } catch { } }
        }

        /// <summary>The first alert word found in <paramref name="text"/>, or null.</summary>
        public static string? FindKeyword(string text) =>
            Keywords.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(k => k.Length >= 3 && text.Contains(k, StringComparison.OrdinalIgnoreCase));

        private static string ChoicePath => Path.Combine(ModelFolder, "model.txt");
        public static Model Current
        {
            get { try { var id = File.Exists(ChoicePath) ? File.ReadAllText(ChoicePath).Trim() : ""; return Models.FirstOrDefault(m => m.Id == id) ?? Models[0]; } catch { return Models[0]; } }
            set { try { Directory.CreateDirectory(ModelFolder); File.WriteAllText(ChoicePath, value.Id); } catch { } }
        }

        public static string ModelFolder => Path.Combine(Rtl433SettingsStore.AppDataDir, "whisper");

        /// <summary>The recogniser is part of the program: only the model has to be downloaded.</summary>
        public static bool EngineAvailable => true;
        public static bool ModelAvailable => Current.Files.All(f => { try { var fi = new FileInfo(Path.Combine(Current.Folder, f.Name)); return fi.Exists && fi.Length == f.Size; } catch { return false; } });
        public static bool Ready => EngineAvailable && ModelAvailable;

        /// <summary>Downloads the model files, checks each hash and only then puts the file in place.</summary>
        public static async Task DownloadModelAsync(IProgress<double>? progress = null, CancellationToken ct = default)
        {
            var model = Current; var total = (double)model.Size; double before = 0;
            Directory.CreateDirectory(model.Folder);
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew");
            foreach (var f in model.Files)
            {
                var path = Path.Combine(model.Folder, f.Name);
                if (File.Exists(path) && new FileInfo(path).Length == f.Size) { before += f.Size; progress?.Report(before / total); continue; }
                var tmp = path + ".part";
                try
                {
                    using (var resp = await http.GetAsync(model.Url(f), HttpCompletionOption.ResponseHeadersRead, ct))
                    {
                        resp.EnsureSuccessStatusCode();
                        await using var src = await resp.Content.ReadAsStreamAsync(ct);
                        await using var dst = File.Create(tmp);
                        var buf = new byte[81920]; long done = 0; int n;
                        while ((n = await src.ReadAsync(buf, ct)) > 0) { await dst.WriteAsync(buf.AsMemory(0, n), ct); done += n; progress?.Report((before + done) / total); }
                    }
                    string hash;
                    await using (var fs = File.OpenRead(tmp)) hash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
                    if (hash != f.Sha256) throw new InvalidDataException($"Lo SHA-256 di {f.Name} non corrisponde: file scartato.");
                    File.Move(tmp, path, true);
                    before += f.Size;
                }
                finally { try { File.Delete(tmp); } catch { } }
            }
            progress?.Report(1);
        }

        // the model in memory: loaded on first use, replaced when the user picks another one
        private static readonly object LoadGate = new(); private static Native.WhisperModel? _loaded; private static string _loadedId = "";
        private static Native.WhisperModel Loaded()
        {
            var m = Current;
            lock (LoadGate)
            {
                if (_loaded != null && _loadedId == m.Id) return _loaded;
                _loaded?.Dispose(); _loaded = null;
                _loaded = new Native.WhisperModel(m.Folder); _loadedId = m.Id;
                return _loaded;
            }
        }

        /// <summary>Frees the model's memory (it is loaded again at the next use).</summary>
        public static void Unload() { lock (LoadGate) { _loaded?.Dispose(); _loaded = null; _loadedId = ""; } }

        /// <summary>Transcribes mono 16-bit PCM. language: "auto", "it", "en"...; null if Whisper heard no words.</summary>
        public static Task<WhisperResult?> TranscribeAsync(short[] pcm, int sampleRate, string language, bool translate = false, CancellationToken ct = default, string? prompt = null)
        {
            if (!Ready) throw new InvalidOperationException("Whisper non è pronto (modello mancante).");
            return Task.Run<WhisperResult?>(() =>
            {
                var audio = To16k(pcm, sampleRate); var model = Loaded();
                var texts = new List<string>(); double sumConf = 0, weight = 0;
                // Whisper reads 30 s at a time: a longer transmission is cut into consecutive pieces
                for (var at = 0; at < audio.Length; at += Native.WhisperMel.ChunkSamples)
                {
                    ct.ThrowIfCancellationRequested();
                    var len = Math.Min(Native.WhisperMel.ChunkSamples, audio.Length - at); if (len < 1600) break;       // less than 0.1 s: nothing to read
                    var r = model.Decode(audio.AsSpan(at, len), language, translate, prompt);
                    if (r.Text.Length == 0 || (r.NoSpeechProbability > 0.6 && r.AvgLogProb < -1.0)) continue;        // what Whisper itself takes for silence
                    texts.Add(r.Text); sumConf += r.Confidence * len; weight += len;
                }
                return texts.Count == 0 ? null : new WhisperResult(string.Join(" ", texts), sumConf / weight);
            }, ct);
        }

        /// <summary>16-bit PCM at any rate -> floats at 16 kHz (windowed-sinc interpolation, low-pass when the input is faster than 16 kHz).</summary>
        public static float[] To16k(short[] pcm, int rate)
        {
            if (rate == 16000) { var o = new float[pcm.Length]; for (var i = 0; i < o.Length; i++) o[i] = pcm[i] / 32768f; return o; }
            var ratio = 16000.0 / rate; var n = (int)(pcm.Length * ratio); var res = new float[n];
            var fc = Math.Min(1.0, ratio) * 0.95;                                    // cutoff as a fraction of the input Nyquist
            var half = ratio >= 1 ? 16 : (int)Math.Ceiling(16 / ratio);              // kernel half-width in input samples
            for (var i = 0; i < n; i++)
            {
                var t = i / ratio; var c = (int)Math.Floor(t); double acc = 0, norm = 0;
                for (var k = c - half + 1; k <= c + half; k++)
                {
                    if (k < 0 || k >= pcm.Length) continue;
                    var d = t - k; var x = Math.PI * d * fc;
                    var sinc = Math.Abs(x) < 1e-9 ? 1.0 : Math.Sin(x) / x;
                    var wgt = sinc * (0.5 + 0.5 * Math.Cos(Math.PI * d / half)); acc += wgt * pcm[k]; norm += wgt;
                }
                res[i] = norm > 1e-9 ? (float)(acc / norm / 32768.0) : 0f;
            }
            return res;
        }
    }
}
