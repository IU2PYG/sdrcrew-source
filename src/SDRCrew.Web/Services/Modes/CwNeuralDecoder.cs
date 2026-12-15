using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// Morse decoder based on the DeepCW neural network by e04 (MIT licence, github.com/e04/deepcw-engine): a CTC network that
    /// reads a noise-normalised spectrogram of the 400-1200 Hz band and returns one letter probability per 30 ms. It is a C#
    /// port of the reference decoder (examples/python/decode_morse.py): the audio is resampled to 3200 Hz, the last 12 s are
    /// run through the model once a second, and the overlapping answers are blended ("posterior stitching") so letters are
    /// committed only when they can no longer change. Runs on its own worker thread: the audio thread never waits for the model.
    /// </summary>
    public sealed class CwNeuralDecoder : IStreamDecoder
    {
        // ---- model metadata (model.onnx.json)
        private const int ModelRate = 3200, FftLength = 256, HopLength = 48, OutputStride = 2, Bins = 65, StartBin = 32, StopBin = 97;
        private const int Classes = 42, BlankIndex = 41, SpaceIndex = 40;
        private const string Chars = ",./0123456789?ABCDEFGHIJKLMNOPQRSTUVWXYZ ";
        private const double NoiseQuantile = 0.9;
        private const double NoiseMinRelativeToPeak = 1e-3, NoiseMin = 1e-5;

        // ---- windowing and stitching (decode_morse.py)
        private const int OutHop = HopLength * OutputStride;                            // 96 input samples per output frame
        private const double FramesPerSecond = (double)ModelRate / OutHop;
        private const int MaxSegmentSamples = 12 * ModelRate;
        private const int MinPendingSamples = 2 * ModelRate, StepSamples = ModelRate;
        private static readonly int LeftContextFrames = (int)Math.Round(4.0 * ModelRate / OutHop);
        private static readonly int FreezeGuardFrames = (int)Math.Round(2.0 * ModelRate / OutHop);
        private const double LeftRampSeconds = 2.0, RightRampSeconds = 1.0;
        private const int DilationFrames = 1;
        private const int WordBoundaryFrames = 67;                                       // ceil(134 / 2): a blank this long between letters is a space
        private const float MinViewWeight = 1e-3f, UncoveredLogProb = -30f;

        private const int InputRate = ModeCatalog.InputRate;                              // 8000 Hz from the SDR audio chain

        // ---- shared model
        private static readonly object ModelLock = new();
        private static InferenceSession? _session;
        private static string? _loadError;
        private static bool _loadTried;

        /// <summary>Where the model file is looked for: next to the program, then in the source tree (development).</summary>
        public static string? ModelPath
        {
            get
            {
                if (Neural.ModelHub.OverridePath("cw", "model.onnx") is { } over && File.Exists(over + ".json")) return over;   // a newer model from the ModelHub (needs its .json beside it)
                var p = Path.Combine(AppContext.BaseDirectory, "cw-neural", "model.onnx");
                if (File.Exists(p)) return p;
                for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
                {
                    p = Path.Combine(d.FullName, "tools", "cw-neural", "model.onnx");
                    if (File.Exists(p)) return p;
                }
                return null;
            }
        }

        private static InferenceSession? Session()
        {
            lock (ModelLock)
            {
                if (_loadTried) return _session;
                _loadTried = true;
                try
                {
                    var path = ModelPath ?? throw new FileNotFoundException("cw-neural/model.onnx");
                    using var opts = new SessionOptions { IntraOpNumThreads = 2, GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
                    _session = new InferenceSession(path, opts);
                }
                catch (Exception ex) { _loadError = ex.Message; AppLog.Write("CW", "modello neurale non caricato: " + ex.Message); }
                return _session;
            }
        }

        public static bool ModelAvailable => ModelPath != null;

        public event Action<string>? Text;
        public event Action<string>? Info;

        /// <summary>For tests and benchmarks: decode on the calling thread instead of the worker.</summary>
        public bool Synchronous { get; set; }

        private readonly object _lock = new();
        private readonly List<float> _audio = new();                 // 3200 Hz samples; index 0 is absolute sample _audioBase
        private long _audioBase;
        private long _total;                                         // absolute number of 3200 Hz samples received
        private long _lastStepEnd;
        private bool _pending;
        private int _busy;
        private bool _disposed;
        private bool _infoSent;
        private readonly StringBuilder _transcript = new();

        // resampler 8000 -> 3200 Hz: low-pass FIR, then linear interpolation at 2.5-sample steps
        private static readonly float[] Taps = DesignLowPass(63, 1400.0 / InputRate);
        private readonly float[] _hist = new float[Taps.Length];
        private int _histPos;
        private readonly List<float> _filtered = new();
        private long _filteredBase;
        private double _nextPos;

        // stitcher state (worker thread only)
        private int _rowBase;
        private readonly List<float[]> _sums = new();
        private readonly List<float> _weights = new();
        private int _coveredEnd, _frozenEnd, _committedEnd;
        private string _previousSymbol = "none";
        private int _blankFrames;
        private bool _hasCommitted;

        private static float[] DesignLowPass(int n, double cutoff)
        {
            var h = new float[n]; double sum = 0; var m = (n - 1) / 2.0;
            for (var i = 0; i < n; i++)
            {
                var x = i - m;
                var sinc = Math.Abs(x) < 1e-9 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * x) / (Math.PI * x);
                var win = 0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (n - 1));
                h[i] = (float)(sinc * win); sum += h[i];
            }
            for (var i = 0; i < n; i++) h[i] = (float)(h[i] / sum);
            return h;
        }

        public CwNeuralDecoder() { }

        public void Feed(ReadOnlySpan<short> pcm8k)
        {
            if (_disposed) return;
            if (!_infoSent)
            {
                _infoSent = true;
                Info?.Invoke(ModelAvailable ? Loc.T("CW neurale (DeepCW): in ascolto, 400-1200 Hz", "Neural CW (DeepCW): listening, 400-1200 Hz")
                                            : Loc.T("CW neurale: file del modello non trovato", "Neural CW: model file not found"));
            }
            if (!ModelAvailable) return;
            lock (_lock)
            {
                Resample(pcm8k);
                if (_total >= MinPendingSamples && _total - _lastStepEnd >= StepSamples) _pending = true;
            }
            if (_pending) Kick();
        }

        private void Resample(ReadOnlySpan<short> pcm)
        {
            var taps = Taps;
            foreach (var s in pcm)
            {
                _hist[_histPos] = s / 32768f;
                float acc = 0; var idx = _histPos;
                for (var k = 0; k < taps.Length; k++) { acc += taps[k] * _hist[idx]; if (--idx < 0) idx = _hist.Length - 1; }
                if (++_histPos == _hist.Length) _histPos = 0;
                _filtered.Add(acc);
            }
            var last = _filteredBase + _filtered.Count - 1;
            while (_nextPos + 1 <= last)
            {
                var i0 = (long)Math.Floor(_nextPos); var frac = (float)(_nextPos - i0);
                var a = _filtered[(int)(i0 - _filteredBase)]; var b = _filtered[(int)(i0 + 1 - _filteredBase)];
                _audio.Add(a * (1 - frac) + b * frac); _total++;
                _nextPos += (double)InputRate / ModelRate;
            }
            var drop = (int)((long)Math.Floor(_nextPos) - _filteredBase);
            if (drop > 4096) { _filtered.RemoveRange(0, drop); _filteredBase += drop; }
        }

        private void Kick()
        {
            if (Synchronous) { Work(); return; }
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
            Task.Run(() =>
            {
                try { Work(); }
                catch (Exception ex) { AppLog.Write("CW", "decodifica neurale: " + ex.Message); }
                finally { Interlocked.Exchange(ref _busy, 0); }
                if (_pending && !_disposed) Kick();
            });
        }

        private void Work()
        {
            while (!_disposed)
            {
                long end;
                lock (_lock)
                {
                    if (!_pending) return;
                    _pending = false; end = _total; _lastStepEnd = end;
                }
                var text = RunWindow(WindowStartFrame(end), end, false);
                if (text.Length > 0) Emit(text);
            }
        }

        private void Emit(string text) { _transcript.Append(text); Text?.Invoke(text); }

        /// <summary>Decodes whatever is still pending (end of a recording) and returns the rest of the text.</summary>
        public string Finish()
        {
            if (!ModelAvailable) return "";
            var output = new StringBuilder();
            while (true)
            {
                var startFrame = ContextStartFrame;
                long total; lock (_lock) total = _total;
                var end = Math.Min(total, (long)startFrame * OutHop + MaxSegmentSamples);
                var final = end >= total;
                var text = RunWindow(startFrame, end, final);
                if (text.Length > 0) { output.Append(text); Emit(text); }
                if (final) return output.ToString();
            }
        }

        /// <summary>Everything decoded so far.</summary>
        public string Transcript => _transcript.ToString();

        // ------------------------------------------------------------------ one model run

        private int ContextStartFrame => Math.Max(0, _frozenEnd - LeftContextFrames);
        private int WindowStartFrame(long endSample) =>
            Math.Max(ContextStartFrame, (int)Math.Ceiling((endSample - MaxSegmentSamples) / (double)OutHop));

        private string RunWindow(int startFrame, long endSample, bool isFinal)
        {
            var session = Session();
            if (session == null) return "";
            var startSample = (long)startFrame * OutHop;
            float[] seg;
            lock (_lock)
            {
                var from = (int)(startSample - _audioBase); var to = (int)(endSample - _audioBase);
                if (from < 0 || to > _audio.Count || to - from < FftLength) return "";
                seg = _audio.GetRange(from, to - from).ToArray();
                var keep = (long)ContextStartFrame * OutHop;                       // audio older than the context can go
                if (keep - _audioBase > 4 * ModelRate) { _audio.RemoveRange(0, (int)(keep - _audioBase)); _audioBase = keep; }
            }
            var spec = Spectrogram(seg, out var frames);
            var tensor = new DenseTensor<float>(spec, new[] { 1, 1, frames, Bins });
            using var results = session.Run(new[] { NamedOnnxValue.CreateFromTensor("spectrogram", tensor) });
            var output = results[0].AsTensor<float>();
            var outFrames = output.Dimensions[1];
            var logits = new float[outFrames][];
            for (var t = 0; t < outFrames; t++)
            {
                logits[t] = new float[Classes];
                for (var c = 0; c < Classes; c++) logits[t][c] = output[0, t, c];
            }
            AddWindow(startFrame, logits, isFinal);
            try { return Take(isFinal); }
            catch (IndexOutOfRangeException ex) { throw new InvalidOperationException($"Take: committed={_committedEnd} covered={_coveredEnd} frozen={_frozenEnd} rowBase={_rowBase} rows={_weights.Count} start={startFrame} outFrames={outFrames} :: {ex.StackTrace}", ex); }
        }

        /// <summary>Magnitude spectrogram of the 400-1200 Hz band, normalised by the noise level (log1p), as the model expects.</summary>
        private static float[] Spectrogram(float[] audio, out int frames)
        {
            var pad = FftLength / 2;
            var n = audio.Length + 2 * pad;
            var padded = new float[n];
            Array.Copy(audio, 0, padded, pad, audio.Length);
            for (var i = 0; i < pad; i++)                                          // reflect padding (numpy "reflect")
            {
                padded[pad - 1 - i] = audio[Math.Min(i + 1, audio.Length - 1)];
                padded[pad + audio.Length + i] = audio[Math.Max(audio.Length - 2 - i, 0)];
            }
            frames = 1 + (n - FftLength) / HopLength;
            var window = new double[FftLength];
            for (var i = 0; i < FftLength; i++) window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / FftLength);   // np.hanning(N + 1)[:-1]
            var spec = new float[frames * Bins];
            var re = new double[FftLength]; var im = new double[FftLength];
            for (var f = 0; f < frames; f++)
            {
                var start = f * HopLength;
                for (var i = 0; i < FftLength; i++) { re[i] = padded[start + i] * window[i]; im[i] = 0; }
                ModeDsp.Fft(re, im);
                for (var b = StartBin; b < StopBin; b++) spec[f * Bins + b - StartBin] = (float)Math.Sqrt(re[b] * re[b] + im[b] * im[b]);
            }
            var sorted = (float[])spec.Clone();
            Array.Sort(sorted);
            var q = sorted[(int)Math.Floor(NoiseQuantile * (sorted.Length - 1))];
            var rayleigh = Math.Sqrt(-2.0 * Math.Log(1.0 - NoiseQuantile));
            var noise = Math.Max(Math.Max(q / rayleigh, sorted[^1] * NoiseMinRelativeToPeak), NoiseMin);
            for (var i = 0; i < spec.Length; i++) spec[i] = (float)Math.Log(1.0 + spec[i] / noise);
            return spec;
        }

        // ------------------------------------------------------------------ posterior stitching

        private static float Smooth(double v) { var t = (float)Math.Clamp(v, 0.0, 1.0); return t * t * (3f - 2f * t); }

        private static void LogSoftmax(float[] v)
        {
            var peak = float.NegativeInfinity;
            foreach (var x in v) if (x > peak) peak = x;
            double sum = 0;
            foreach (var x in v) sum += Math.Exp(x - peak);
            var log = (float)(peak + Math.Log(sum));
            for (var i = 0; i < v.Length; i++) v[i] -= log;
        }

        private static float[][] ToDilatedLogProbs(float[][] logits)
        {
            var n = logits.Length;
            var lp = new float[n][];
            for (var t = 0; t < n; t++) { lp[t] = (float[])logits[t].Clone(); LogSoftmax(lp[t]); }
            var dilated = new float[n][];
            for (var t = 0; t < n; t++)
            {
                dilated[t] = new float[Classes];
                for (var c = 0; c < Classes; c++)
                {
                    var m = float.NegativeInfinity;
                    for (var o = -DilationFrames; o <= DilationFrames; o++)
                    {
                        var u = t + o;
                        if (u >= 0 && u < n && lp[u][c] > m) m = lp[u][c];
                    }
                    dilated[t][c] = m;
                }
                dilated[t][BlankIndex] = lp[t][BlankIndex];
                LogSoftmax(dilated[t]);
            }
            return dilated;
        }

        private void EnsureRows(int endFrame)
        {
            var missing = endFrame - _rowBase - _weights.Count;
            for (var i = 0; i < missing; i++) { _sums.Add(new float[Classes]); _weights.Add(0f); }
        }

        private void AddWindow(int startFrame, float[][] logits, bool isFinal)
        {
            var count = logits.Length;
            if (count <= 0) { if (isFinal) _frozenEnd = _coveredEnd; return; }
            var endFrame = startFrame + count;
            EnsureRows(endFrame);
            var lp = ToDilatedLogProbs(logits);
            for (var f = Math.Max(0, _frozenEnd - startFrame); f < count; f++)
            {
                var left = startFrame == 0 ? double.PositiveInfinity : f / FramesPerSecond;
                var right = isFinal ? double.PositiveInfinity : (count - 1 - f) / FramesPerSecond;
                var w = Math.Max(MinViewWeight, Smooth(left / LeftRampSeconds) * Smooth(right / RightRampSeconds));
                var row = startFrame + f - _rowBase;
                if (row < 0) continue;
                var s = _sums[row];
                for (var c = 0; c < Classes; c++) s[c] += w * lp[f][c];
                _weights[row] += w;
            }
            _coveredEnd = Math.Max(_coveredEnd, endFrame);
            _frozenEnd = isFinal ? _coveredEnd : Math.Max(_frozenEnd, endFrame - FreezeGuardFrames);
        }

        private sealed class Span { public char Char; public int Start, End; }

        private float[][] ReadScores(int startFrame, int endFrame)
        {
            var scores = new float[endFrame - startFrame][];
            for (var f = 0; f < scores.Length; f++)
            {
                var row = startFrame + f - _rowBase;
                var s = new float[Classes];
                if (row >= 0 && row < _weights.Count && _weights[row] > 0)
                    for (var c = 0; c < Classes; c++) s[c] = _sums[row][c] / _weights[row];
                else { Array.Fill(s, UncoveredLogProb); s[BlankIndex] = 0f; }
                scores[f] = s;
            }
            return scores;
        }

        private string Take(bool isFinal)
        {
            var startFrame = _committedEnd;
            if (_coveredEnd - startFrame <= 0) return "";
            var startsWord = !_hasCommitted || _previousSymbol == "space";

            var scores = ReadScores(startFrame, _coveredEnd);
            var n = scores.Length;
            var argmax = new int[n];
            for (var f = 0; f < n; f++) { var best = 0; for (var c = 1; c < Classes; c++) if (scores[f][c] > scores[f][best]) best = c; argmax[f] = best; }
            var indices = (int[])argmax.Clone();

            // a long blank between two letters is a word space
            var previous = _previousSymbol == "char" ? -2 : _previousSymbol == "space" ? SpaceIndex : -1;
            var frame = 0;
            while (frame < n)
            {
                if (indices[frame] != BlankIndex) { previous = indices[frame]; frame++; continue; }
                var runStart = frame;
                while (frame < n && indices[frame] == BlankIndex) frame++;
                var following = frame < n ? indices[frame] : -1;
                var runLength = frame - runStart + (runStart == 0 ? _blankFrames : 0);
                if (runLength >= WordBoundaryFrames && previous != -1 && previous != SpaceIndex && following >= 0 && following != SpaceIndex)
                    for (var i = runStart; i < frame; i++) indices[i] = SpaceIndex;
            }

            // CTC collapse: repeats merge unless a blank separates them
            var spans = new List<Span>();
            var prevIndex = -1; Span? active = null;
            for (var f = 0; f < n; f++)
            {
                var index = indices[f];
                if (index == BlankIndex) { prevIndex = -1; active = null; continue; }
                if (index == prevIndex) { if (active != null) active.End = f + startFrame; continue; }
                prevIndex = index;
                if (index >= Chars.Length) { active = null; continue; }
                active = new Span { Char = Chars[index], Start = f + startFrame, End = f + startFrame };
                spans.Add(active);
            }

            var commitLimit = isFinal ? int.MaxValue : _frozenEnd;
            var committedCount = 0;
            for (var i = 0; i < spans.Count; i++)
            {
                if (spans[i].End + 1 >= commitLimit) break;
                if (!char.IsWhiteSpace(spans[i].Char)) committedCount = i + 1;
            }

            var text = ""; var leadingSpace = false;
            if (committedCount > 0)
            {
                (text, leadingSpace) = LaneText(spans, committedCount, startsWord);
                _hasCommitted = true;
                _committedEnd = spans[committedCount - 1].End + 1;
                _previousSymbol = "char"; _blankFrames = 0;
            }

            Span? nextChar = null;
            for (var i = committedCount; i < spans.Count; i++) if (!char.IsWhiteSpace(spans[i].Char)) { nextChar = spans[i]; break; }
            var releaseEnd = Math.Min(isFinal ? _coveredEnd : _frozenEnd, nextChar != null ? nextChar.Start : int.MaxValue) - 1;
            var prevSym = _previousSymbol; var blank = _blankFrames;
            for (var f = _committedEnd; f < releaseEnd; f++)
            {
                if (argmax[f - startFrame] == SpaceIndex) { prevSym = "space"; blank = 0; } else blank++;
            }
            if (releaseEnd > _committedEnd) { _previousSymbol = prevSym; _blankFrames = blank; _committedEnd = releaseEnd; }

            var drop = Math.Min(_committedEnd - _rowBase, _weights.Count);
            if (drop > 0) { _sums.RemoveRange(0, drop); _weights.RemoveRange(0, drop); _rowBase += drop; }

            if (text.Length == 0) return "";
            return (leadingSpace && _transcript.Length > 0 ? " " : "") + text;
        }

        private static (string, bool) LaneText(List<Span> spans, int count, bool prependSpace)
        {
            var sb = new StringBuilder(); var pendingSpace = false; var leading = prependSpace;
            for (var i = 0; i < count; i++)
            {
                var s = spans[i];
                if (char.IsWhiteSpace(s.Char)) { if (sb.Length == 0) leading = true; else pendingSpace = true; continue; }
                if (pendingSpace) { sb.Append(' '); pendingSpace = false; }
                sb.Append(s.Char);
            }
            return (sb.ToString(), leading);
        }

        public void Dispose() { _disposed = true; }
    }
}
