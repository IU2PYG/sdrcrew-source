using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace SDRCrew.Web.Services.Whisper.Native
{
    /// <summary>What Whisper made of one stretch of audio: the text, the mean probability of its own words, the language it used and the probability of "no speech".</summary>
    public sealed record WhisperDecode(string Text, double Confidence, string Language, double NoSpeechProbability, double AvgLogProb, int Tokens);

    /// <summary>
    /// OpenAI Whisper run with ONNX Runtime: the encoder turns the 30 s log-mel spectrogram into 1500 vectors, the decoder (one merged graph, with and without cache) writes the
    /// text one token at a time, greedy, with the usual rules (no timestamps, the standard list of suppressed tokens, no empty or end token at the first step).
    /// The folder holds <c>encoder_model_uint8.onnx</c>, <c>decoder_model_merged_int8.onnx</c> (the 8-bit versions of the onnx-community conversion), the tokenizer files and <c>generation_config.json</c>.
    /// </summary>
    public sealed class WhisperModel : IDisposable
    {
        private readonly InferenceSession _enc, _dec; private readonly int[] _suppress; private readonly int[] _beginSuppress;
        private readonly int _layers, _heads, _headDim, _vocab; private readonly object _gate = new();
        public WhisperTokenizer Tokenizer { get; }
        public const int MaxNewTokens = 220;

        public WhisperModel(string folder, string encoderFile = "encoder_model_uint8.onnx", string decoderFile = "decoder_model_merged_int8.onnx", int threads = 0)
        {
            Tokenizer = new WhisperTokenizer(folder);
            using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "generation_config.json"))))
            {
                _suppress = doc.RootElement.GetProperty("suppress_tokens").EnumerateArray().Select(e => e.GetInt32()).ToArray();
                _beginSuppress = doc.RootElement.GetProperty("begin_suppress_tokens").EnumerateArray().Select(e => e.GetInt32()).ToArray();
            }
            using var o = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
            o.IntraOpNumThreads = threads > 0 ? threads : Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
            _enc = new InferenceSession(Path.Combine(folder, encoderFile), o);
            _dec = new InferenceSession(Path.Combine(folder, decoderFile), o);
            var past = _dec.InputMetadata.Where(i => i.Key.StartsWith("past_key_values.") && i.Key.EndsWith(".decoder.key")).ToList();
            _layers = past.Count; var dims = past[0].Value.Dimensions; _heads = dims[1]; _headDim = dims[3];
            _vocab = _dec.OutputMetadata["logits"].Dimensions[2];
        }

        public void Dispose() { _enc.Dispose(); _dec.Dispose(); }

        /// <summary>Runs the encoder on up to 30 s of 16 kHz mono audio.</summary>
        public DenseTensor<float> Encode(ReadOnlySpan<float> audio)
        {
            var mel = WhisperMel.Compute(audio);
            var input = new DenseTensor<float>(mel, new[] { 1, WhisperMel.Mels, WhisperMel.Frames });
            using var r = _enc.Run(new[] { NamedOnnxValue.CreateFromTensor("input_features", input) });
            var hs = r.First().AsTensor<float>();
            return new DenseTensor<float>(hs.ToArray(), hs.Dimensions.ToArray());
        }

        // the state the decoder carries from one step to the next: the keys and values of every layer
        private sealed class Cache
        {
            public DenseTensor<float>[] DecK = Array.Empty<DenseTensor<float>>(), DecV = Array.Empty<DenseTensor<float>>(), EncK = Array.Empty<DenseTensor<float>>(), EncV = Array.Empty<DenseTensor<float>>();
        }

        private float[] Logits(DenseTensor<float> hidden, long[] ids, Cache? cache, out Cache next, int extraRow, out float[]? extra)
        {
            var useCache = cache != null;
            var inputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(ids, new[] { 1, ids.Length })),
                NamedOnnxValue.CreateFromTensor("encoder_hidden_states", hidden),
                NamedOnnxValue.CreateFromTensor("use_cache_branch", new DenseTensor<bool>(new[] { useCache }, new[] { 1 })),
            };
            for (var l = 0; l < _layers; l++)
            {
                inputs.Add(NamedOnnxValue.CreateFromTensor($"past_key_values.{l}.decoder.key", cache?.DecK[l] ?? new DenseTensor<float>(new[] { 1, _heads, 0, _headDim })));
                inputs.Add(NamedOnnxValue.CreateFromTensor($"past_key_values.{l}.decoder.value", cache?.DecV[l] ?? new DenseTensor<float>(new[] { 1, _heads, 0, _headDim })));
                inputs.Add(NamedOnnxValue.CreateFromTensor($"past_key_values.{l}.encoder.key", cache?.EncK[l] ?? new DenseTensor<float>(new[] { 1, _heads, 0, _headDim })));
                inputs.Add(NamedOnnxValue.CreateFromTensor($"past_key_values.{l}.encoder.value", cache?.EncV[l] ?? new DenseTensor<float>(new[] { 1, _heads, 0, _headDim })));
            }
            using var r = _dec.Run(inputs);
            var res = r.ToDictionary(v => v.Name, v => v);
            var lg = res["logits"].AsTensor<float>();
            var n = ids.Length; var last = new float[_vocab]; extra = null;
            for (var i = 0; i < _vocab; i++) last[i] = lg[0, n - 1, i];
            if (extraRow >= 0 && extraRow < n) { extra = new float[_vocab]; for (var i = 0; i < _vocab; i++) extra[i] = lg[0, extraRow, i]; }
            next = new Cache
            {
                DecK = new DenseTensor<float>[_layers], DecV = new DenseTensor<float>[_layers],
                EncK = cache?.EncK ?? new DenseTensor<float>[_layers], EncV = cache?.EncV ?? new DenseTensor<float>[_layers],
            };
            for (var l = 0; l < _layers; l++)
            {
                next.DecK[l] = Copy(res[$"present.{l}.decoder.key"].AsTensor<float>()); next.DecV[l] = Copy(res[$"present.{l}.decoder.value"].AsTensor<float>());
                if (!useCache) { next.EncK[l] = Copy(res[$"present.{l}.encoder.key"].AsTensor<float>()); next.EncV[l] = Copy(res[$"present.{l}.encoder.value"].AsTensor<float>()); }
            }
            return last;
        }

        private static DenseTensor<float> Copy(Tensor<float> t) => new(t.ToArray(), t.Dimensions.ToArray());

        private static double LogSumExp(float[] x) { var m = float.MinValue; foreach (var v in x) if (v > m) m = v; double s = 0; foreach (var v in x) s += Math.Exp(v - m); return m + Math.Log(s); }

        /// <summary>The language Whisper hears in the audio (a code like "it"), chosen among the language tokens.</summary>
        public string DetectLanguage(DenseTensor<float> hidden)
        {
            lock (_gate)
            {
                var lg = Logits(hidden, new long[] { Tokenizer.StartOfTranscript }, null, out _, -1, out _);
                var best = ""; var bv = float.MinValue;
                foreach (var (code, id) in Tokenizer.Languages) if (lg[id] > bv) { bv = lg[id]; best = code; }
                return best;
            }
        }

        /// <summary>Decodes the text. <paramref name="language"/> is a code ("it") or "auto"; <paramref name="prompt"/> are words to expect (may be empty).</summary>
        public WhisperDecode Decode(ReadOnlySpan<float> audio, string language, bool translate, string? prompt)
        {
            var hidden = Encode(audio);
            lock (_gate)
            {
                var lang = language;
                if (string.IsNullOrEmpty(lang) || lang == "auto") { var d = DetectLanguage(hidden); lang = d.Length > 0 ? d : "en"; }
                var langId = Tokenizer.Language(lang); if (langId < 0) { lang = "en"; langId = Tokenizer.Language("en"); }

                var prefix = new List<long>();
                if (!string.IsNullOrWhiteSpace(prompt))
                {
                    var pt = Tokenizer.Encode(" " + prompt.Trim()); if (pt.Length > 100) pt = pt[^100..];
                    prefix.Add(Tokenizer.StartOfPrev); prefix.AddRange(pt.Select(x => (long)x));
                }
                var sotAt = prefix.Count;
                prefix.Add(Tokenizer.StartOfTranscript); prefix.Add(langId); prefix.Add(translate ? Tokenizer.Translate : Tokenizer.Transcribe); prefix.Add(Tokenizer.NoTimestamps);

                var tokens = new List<int>(); double sumP = 0; var counted = 0; double sumLog = 0;
                var eot = Tokenizer.EndOfText; double noSpeech = 0;
                Cache? cache = null; var ids = prefix.ToArray();
                for (var step = 0; step < MaxNewTokens; step++)
                {
                    var logits = Logits(hidden, ids, cache, out var next, step == 0 ? sotAt : -1, out var sotRow);
                    // the chance that there is nothing to transcribe is read at the start of transcript position, before anything is written
                    if (sotRow != null) noSpeech = Math.Exp(sotRow[Tokenizer.NoSpeech] - LogSumExp(sotRow));
                    cache = next;
                    foreach (var t in _suppress) if (t < _vocab) logits[t] = float.NegativeInfinity;
                    if (step == 0) foreach (var t in _beginSuppress) if (t < _vocab) logits[t] = float.NegativeInfinity;
                    for (var i = eot + 1; i < _vocab; i++) logits[i] = float.NegativeInfinity;              // no control tokens, no timestamps
                    var arr = logits;
                    var lse = LogSumExp(arr); var bestId = 0; var bestV = float.NegativeInfinity;
                    for (var i = 0; i <= eot && i < _vocab; i++) if (arr[i] > bestV) { bestV = arr[i]; bestId = i; }
                    if (bestId == eot) break;
                    tokens.Add(bestId); var lp = bestV - lse; sumLog += lp; sumP += Math.Exp(lp); counted++;
                    if (IsLoop(tokens)) { TrimLoop(tokens); break; }
                    ids = new long[] { bestId };
                }
                var avg = counted > 0 ? sumLog / counted : 0;
                var text = Tokenizer.Decode(tokens).Trim();
                return new WhisperDecode(text, counted > 0 ? sumP / counted : 0, lang, noSpeech, avg, counted);
            }
        }

        // a decoder that has lost its way repeats the same few tokens; stop after a few repetitions
        private static bool IsLoop(List<int> t)
        {
            for (var period = 1; period <= 12; period++)
            {
                var need = period == 1 ? 10 : period <= 4 ? 6 : 4;
                if (t.Count < period * need) continue;
                var ok = true; for (var i = 0; i < period * (need - 1) && ok; i++) if (t[t.Count - 1 - i] != t[t.Count - 1 - i - period]) ok = false;
                if (ok) return true;
            }
            return false;
        }

        private static void TrimLoop(List<int> t)
        {
            for (var period = 1; period <= 12; period++)
            {
                var need = period == 1 ? 10 : period <= 4 ? 6 : 4;
                if (t.Count < period * need) continue;
                var ok = true; for (var i = 0; i < period * (need - 1) && ok; i++) if (t[t.Count - 1 - i] != t[t.Count - 1 - i - period]) ok = false;
                if (ok) { t.RemoveRange(t.Count - period * (need - 1), period * (need - 1)); return; }
            }
        }
    }
}
