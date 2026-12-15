using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.Whisper
{
    public sealed record TranscriptLine(DateTime UtcTime, long FrequencyHz, string Text, double Confidence, double Seconds);

    /// <summary>
    /// Listens to the demodulated audio of a receiver, cuts it into transmissions (speech, then about a second of quiet)
    /// and hands each one to Whisper. Whisper runs after the transmission ends, so a line appears a few seconds later.
    /// The audio comes from any source that can push 16-bit mono PCM chunks (a SpectrumEngine, or the Scanner's own audio event).
    /// </summary>
    public sealed class SpeechTranscriber : IDisposable
    {
        private const double MinSpeechSeconds = 0.8, MaxSegmentSeconds = 25, HangSeconds = 1.0;
        private const int Backlog = 4;

        private readonly Func<long> _frequency;
        private readonly Func<Action<byte[], int>, Action> _attach;
        private readonly Channel<(short[] Pcm, long Freq, DateTime Time, int Rate)> _jobs = Channel.CreateBounded<(short[], long, DateTime, int)>(
            new BoundedChannelOptions(Backlog) { FullMode = BoundedChannelFullMode.DropOldest });
        private CancellationTokenSource? _cts;
        private Action? _detach;
        private Timer? _idleTimer;

        // segmenter state (guarded by _lock)
        private readonly object _lock = new();
        private readonly List<short> _seg = new();
        private readonly List<double> _rmsSeg = new();   // 20 ms-ish chunk levels of the current transmission, to tell speech from steady noise
        private double _floor = 0.003, _quiet, _speech;
        private bool _active;
        private long _segFreq;
        private int _rate = 8_000;
        private DateTime _lastFeed = DateTime.UtcNow;

        public string Language { get; set; } = "auto";
        public bool Translate { get; set; }
        public bool Running { get; private set; }
        public int Pending => _jobs.Reader.Count;
        public event Action<TranscriptLine>? Line;
        public event Action<string>? Error;

        /// <param name="attach">Starts delivering (pcm chunk, sample rate) to the given handler and returns the action that stops it.</param>
        public SpeechTranscriber(Func<long> frequency, Func<Action<byte[], int>, Action> attach) { _frequency = frequency; _attach = attach; }

        public SpeechTranscriber(SpectrumEngine engine, Func<long> frequency) : this(frequency, handler =>
        {
            var (id, reader) = engine.SubscribeRawAudio();   // before the AI noise suppression: it helps the ear but not Whisper
            _ = Task.Run(async () => { try { await foreach (var c in reader.ReadAllAsync()) handler(c, engine.AudioSampleRateHz); } catch { } });
            return () => engine.UnsubscribeRawAudio(id);
        }) { }

        public void Start()
        {
            if (Running) return;
            if (!WhisperEngine.Ready) throw new InvalidOperationException("Whisper non è pronto.");
            _cts = new CancellationTokenSource(); var ct = _cts.Token;
            lock (_lock) { _seg.Clear(); _rmsSeg.Clear(); _active = false; _quiet = _speech = 0; }
            Running = true;
            _ = Task.Run(() => Worker(ct));
            _idleTimer = new Timer(_ => Idle(), null, 300, 300);
            _detach = _attach(Feed);
        }

        public void Stop()
        {
            if (!Running) return;
            Running = false;
            try { _detach?.Invoke(); } catch { }
            _idleTimer?.Dispose(); _idleTimer = null;
            _cts?.Cancel();
        }

        private void Feed(byte[] chunk, int rate)
        {
            if (!Running) return;
            var n = chunk.Length / 2; if (n == 0) return;
            var s = new short[n]; Buffer.BlockCopy(chunk, 0, s, 0, n * 2);
            double e = 0; foreach (var v in s) e += (v / 32768.0) * (v / 32768.0);
            var rms = Math.Sqrt(e / n);
            lock (_lock)
            {
                _rate = rate; _lastFeed = DateTime.UtcNow;
                var dt = (double)n / rate;
                // the noise floor follows the quiet stretches quickly downwards and slowly upwards
                _floor = rms < _floor ? _floor * 0.9 + rms * 0.1 : _floor * 0.999 + rms * 0.001;
                var loud = rms > Math.Max(0.012, _floor * 3);

                if (loud) { if (!_active) { _active = true; _seg.Clear(); _rmsSeg.Clear(); _speech = 0; _segFreq = _frequency(); } _speech += dt; _quiet = 0; }
                else if (_active) _quiet += dt;
                if (_active) { _seg.AddRange(s); _rmsSeg.Add(rms); }

                if (_active && (_quiet >= HangSeconds || _seg.Count > MaxSegmentSeconds * _rate)) Finish();
            }
        }

        // The scanner stops sending audio when it resumes scanning: close a transmission that has gone silent for good.
        private void Idle()
        {
            lock (_lock) { if (_active && (DateTime.UtcNow - _lastFeed).TotalSeconds >= HangSeconds) Finish(); }
        }

        private void Finish()   // caller holds _lock
        {
            if (_speech >= MinSpeechSeconds && LooksLikeSpeech(_rmsSeg)) _jobs.Writer.TryWrite((_seg.ToArray(), _segFreq, DateTime.UtcNow, _rate));
            _seg.Clear(); _rmsSeg.Clear(); _active = false; _quiet = 0; _speech = 0;
        }

        private async Task Worker(CancellationToken ct)
        {
            try
            {
                await foreach (var (pcm, freq, time, rate) in _jobs.Reader.ReadAllAsync(ct))
                {
                    try
                    {
                        var r = await WhisperEngine.TranscribeAsync(pcm, rate, Language, Translate, ct);
                        if (r == null) continue;
                        var cut = CutRepetition(r.Text); if (cut == null) continue;
                        r = r with { Text = cut };
                        if (IsHallucination(r)) continue;
                        Line?.Invoke(new TranscriptLine(time, freq, r.Text, r.Confidence, (double)pcm.Length / rate));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { Error?.Invoke(ex.Message); }
                }
            }
            catch (OperationCanceledException) { }
        }

        // Speech has syllables: its level swings a lot from one chunk to the next. Steady hiss, a carrier or a data tone does not, and
        // sending those to Whisper only produces invented text (and burns CPU).
        internal static bool LooksLikeSpeech(List<double> levels)
        {
            if (levels.Count < 8) return true;
            var mean = levels.Average(); if (mean <= 1e-6) return false;
            var sd = Math.Sqrt(levels.Average(v => (v - mean) * (v - mean)));
            return sd / mean >= 0.30;
        }

        /// <summary>Cuts a word or short phrase looped many times ("très très très ..."), a typical Whisper failure on noise. Returns null if little is left.</summary>
        internal static string? CutRepetition(string text)
        {
            var w = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (var n = 1; n <= 12; n++)
                for (var i = 0; i + n * 4 <= w.Length; i++)
                {
                    var reps = 1;
                    while (i + n * (reps + 1) <= w.Length && Enumerable.Range(0, n).All(k => string.Equals(w[i + k], w[i + n * reps + k], StringComparison.OrdinalIgnoreCase))) reps++;
                    if (reps >= (n == 1 ? 4 : 3)) { var kept = w.Take(i + n).ToArray(); return kept.Length >= 3 ? string.Join(" ", kept) : null; }
                }
            return text;
        }

        // Whisper invents stock phrases on noise; drop the ones that are both typical and not confident.
        private static bool IsHallucination(WhisperResult r)
        {
            var t = r.Text.Trim().Trim('.', '!', ' ').ToLowerInvariant();
            if (t.Length < 2) return true;
            if (t.Contains("amara.org")) return true;
            string[] stock = { "thank you", "thanks for watching", "grazie", "grazie a tutti", "sottotitoli", "you", "bye", "ok", "vielen dank", "danke", "untertitel", "untertitel im auftrag des zdf", "tschüss", "vielen dank fürs zuschauen", "danke fürs zuschauen", "merci", "sous-titres", "merci d'avoir regardé", "gracias", "gracias por ver", "subtítulos", "subtítulos realizados por la comunidad de amara.org", "adiós", "obrigado", "obrigada", "legendas", "legendas pela comunidade amara.org", "tchau", "obrigado por assistir" };
            var isStock = stock.Any(s => t == s || t.StartsWith(s + " ") && t.Length < s.Length + 12);
            return isStock ? r.Confidence < 0.75 : false;   // a stock phrase must be very sure; anything else is shown with its percentage
        }

        public void Dispose() { Stop(); _cts?.Dispose(); }
    }
}
