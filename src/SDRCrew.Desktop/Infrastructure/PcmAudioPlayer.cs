using System;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace SDRCrew.Desktop.Infrastructure
{
    // Plays a live 16-bit little-endian PCM stream (the demodulated audio the engines produce) on the
    // default Windows output device, and keeps a short history of the samples for meters/scopes.
    // Write() may be called from any thread; volume/mute are applied on the fly.
    public sealed class PcmAudioPlayer : IDisposable
    {
        private const int HistorySize = 8192;
        private const double DefaultMaxLatencyMs = 300;
        private readonly double _maxLatencyMs;
        private readonly GatedSource _gate;

        private readonly BufferedWaveProvider _buffer;
        private readonly VolumeSampleProvider _volume;
        private readonly WaveOutEvent _output;
        private readonly int _channels;
        private readonly object _lock = new();
        private readonly float[] _history = new float[HistorySize];
        // left / right (a mono stream feeds both) for the Hi-Fi meters
        private readonly float[][] _chHistory = { new float[HistorySize], new float[HistorySize] };
        private int _historyPos;
        private float _peak;
        private double _rms;
        private bool _muted;
        private static readonly bool Diag = Environment.GetEnvironmentVariable("SDRCREW_RTL_DIAG") == "1";
        private readonly System.Diagnostics.Stopwatch _diagClock = System.Diagnostics.Stopwatch.StartNew();
        private long _diagBytes; private double _diagMin = double.MaxValue, _diagMax; private int _diagClears, _diagLow;
        private float _gain = 0.8f;
        private readonly EqProcessor _eq;
        private byte[] _eqScratch = Array.Empty<byte>();

        // prebufferMs > 0 turns on a jitter buffer for sources that deliver audio in bursts (DAB+ arrives as 120 ms
        // superframes): playback starts only once that much audio is queued and, after an underrun, waits for it
        // again instead of chopping the sound into pieces every burst.
        public PcmAudioPlayer(int sampleRate, int channels = 1, int prebufferMs = 0, int rePrimeMs = -1)
        {
            _maxLatencyMs = prebufferMs > 0 ? prebufferMs + 1000 : DefaultMaxLatencyMs;
            SampleRate = sampleRate;
            _channels = channels;
            var format = new WaveFormat(sampleRate, 16, channels);
            _buffer = new BufferedWaveProvider(format)
            {
                BufferDuration = TimeSpan.FromMilliseconds(prebufferMs > 0 ? prebufferMs + 1500 : 600),
                DiscardOnBufferOverflow = true, // a live stream: dropping is better than drifting into latency
                ReadFully = false,              // the gate below supplies the silence and notices underruns
            };
            _eq = new EqProcessor(sampleRate, channels);
            _gate = new GatedSource(_buffer, format, prebufferMs, rePrimeMs < 0 ? prebufferMs : rePrimeMs);
            _volume = new VolumeSampleProvider(_gate.ToSampleProvider()) { Volume = _gain };
            _output = new WaveOutEvent { DesiredLatency = 120 };
            _output.Init(_volume.ToWaveProvider16());
            _output.Play();
        }

        public int SampleRate { get; }
        public int Channels => _channels;
        public PlaybackState State => _output.PlaybackState;
        public double BufferedMilliseconds => _buffer.BufferedDuration.TotalMilliseconds;
        /// <summary>Times the queue ran dry, and times it was thrown away for having grown too long: both are heard as gaps.</summary>
        public int Underruns => _gate.TotalUnderruns;
        public int Overflows { get; private set; }

        // 0..1
        public float Volume
        {
            get => _gain;
            set { _gain = Math.Clamp(value, 0f, 1f); Apply(); }
        }

        public bool Muted
        {
            get => _muted;
            set { _muted = value; Apply(); }
        }

        private void Apply() => _volume.Volume = _muted ? 0f : _gain;
        /// <summary>When set, this player's audio is not sent to the phone (another player is the one to listen to).</summary>
        public bool SuppressRemote { get; set; }

        // Peak (0..1, decays) and RMS (0..1) of the audio written recently, before volume/mute.
        public float Peak { get { lock (_lock) { var p = _peak; _peak *= 0.85f; return p; } } }
        public double Rms { get { lock (_lock) { return _rms; } } }

        // Raised for every block written (before volume/mute, on the writer's thread): used by the Hi-Fi recorder.
        public event Action<byte[], int>? Tap;

        public void Write(byte[] pcm16, int count)
        {
            if (count <= 1) return;
            Tap?.Invoke(pcm16, count);
            // The shared equalizer (ParametricEq) acts on what is heard, wherever it is heard: here on the PC and, below, on the phone too.
            // The Tap above (the recorders) stays unfiltered. The filtered copy is made once, before anything that plays or sends the block.
            if (ParametricEq.Shared.Active)
            {
                if (_eqScratch.Length < count) _eqScratch = new byte[count];
                Buffer.BlockCopy(pcm16, 0, _eqScratch, 0, count);
                _eq.Process(_eqScratch, count, ParametricEq.Shared);
                pcm16 = _eqScratch;
            }
            // phone listening (RemoteListen): send it this block, and keep the PC quiet while it is connected
            if (!SuppressRemote) RemoteListen.Feed(this, pcm16, count, SampleRate, _channels);
            _volume.Volume = (_muted || RemoteListen.LocalSilenced) ? 0f : _gain;
            // The dongle's sample clock and the sound card's never match exactly, so the queue slowly grows
            // (and the start-up IQ backlog adds to it): drop it when the delay gets audible.
            var queued = _buffer.BufferedDuration.TotalMilliseconds;
            if (Diag)
            {
                _diagBytes += count; _diagMin = Math.Min(_diagMin, queued); _diagMax = Math.Max(_diagMax, queued);
                if (queued < 20) _diagLow++;
                if (_diagClock.Elapsed.TotalSeconds >= 5)
                {
                    var line = $"[audio {SampleRate} Hz x{_channels}] {_diagBytes / _diagClock.Elapsed.TotalSeconds:F0} B/s (real-time {SampleRate * _channels * 2}), queue min {_diagMin:F0} / max {_diagMax:F0} ms, writes with <20 ms queued: {_diagLow}, buffer clears: {_diagClears}, underruns: {_gate.TakeUnderruns()}";
                    Console.WriteLine(line);
                    try { System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sdrcrew-audio-diag.txt"), DateTime.Now.ToString("HH:mm:ss ") + line + Environment.NewLine); } catch { }
                    _diagClock.Restart(); _diagBytes = 0; _diagMin = double.MaxValue; _diagMax = 0; _diagLow = 0; _diagClears = 0;
                }
            }
            if (queued > _maxLatencyMs) { _buffer.ClearBuffer(); _diagClears++; Overflows++; }
            _buffer.AddSamples(pcm16, 0, count);

            var frames = count / (2 * _channels);
            double sumSq = 0;
            float peak = 0;
            lock (_lock)
            {
                for (var i = 0; i < frames; i++)
                {
                    // mono mix of the frame, normalised to -1..1
                    var acc = 0f;
                    for (var c = 0; c < _channels; c++)
                        acc += BitConverter.ToInt16(pcm16, (i * _channels + c) * 2) / 32768f;
                    var s = acc / _channels;
                    _history[_historyPos] = s;
                    _chHistory[0][_historyPos] = BitConverter.ToInt16(pcm16, (i * _channels) * 2) / 32768f;
                    _chHistory[1][_historyPos] = BitConverter.ToInt16(pcm16, (i * _channels + (_channels > 1 ? 1 : 0)) * 2) / 32768f;
                    _historyPos = (_historyPos + 1) % HistorySize;
                    sumSq += s * s;
                    var a = Math.Abs(s);
                    if (a > peak) peak = a;
                }
                if (peak > _peak) _peak = peak;
                if (frames > 0) _rms = 0.7 * _rms + 0.3 * Math.Sqrt(sumSq / frames);
            }
        }

        // Copies the most recent samples (oldest first) into dest; missing history is left as silence.
        public void CopyRecent(float[] dest)
        {
            lock (_lock)
            {
                var n = Math.Min(dest.Length, HistorySize);
                var start = (_historyPos - n + HistorySize) % HistorySize;
                for (var i = 0; i < n; i++) dest[dest.Length - n + i] = _history[(start + i) % HistorySize];
                for (var i = 0; i < dest.Length - n; i++) dest[i] = 0;
            }
        }

        // Same as CopyRecent for one channel (0 = left, 1 = right).
        public void CopyRecentChannel(int channel, float[] dest)
        {
            var src = _chHistory[channel == 0 ? 0 : 1];
            lock (_lock)
            {
                var n = Math.Min(dest.Length, HistorySize);
                var start = (_historyPos - n + HistorySize) % HistorySize;
                for (var i = 0; i < n; i++) dest[dest.Length - n + i] = src[(start + i) % HistorySize];
                for (var i = 0; i < dest.Length - n; i++) dest[i] = 0;
            }
        }

        // Silence until the prebuffer is full, then plain pass-through; an underrun goes back to waiting.
        private sealed class GatedSource : IWaveProvider
        {
            private readonly BufferedWaveProvider _source;
            private readonly int _prebufferMs;
            private readonly int _rePrimeMs;
            private int _needMs; // the first start waits for the full prebuffer, a restart after an underrun for less (rePrimeMs)
            private bool _primed;
            private int _underruns;
            public int TotalUnderruns { get; private set; }

            public GatedSource(BufferedWaveProvider source, WaveFormat format, int prebufferMs, int rePrimeMs)
            {
                _rePrimeMs = rePrimeMs; _source = source; WaveFormat = format; _prebufferMs = prebufferMs; _needMs = prebufferMs; _primed = prebufferMs <= 0;
            }

            public WaveFormat WaveFormat { get; }
            public int TakeUnderruns() => System.Threading.Interlocked.Exchange(ref _underruns, 0);

            public int Read(byte[] buffer, int offset, int count)
            {
                if (!_primed)
                {
                    if (_source.BufferedDuration.TotalMilliseconds < _needMs)
                    {
                        Array.Clear(buffer, offset, count);
                        return count;
                    }
                    _primed = true;
                }
                var n = _source.Read(buffer, offset, count);
                if (n < count)
                {
                    Array.Clear(buffer, offset + n, count - n);
                    if (_prebufferMs > 0) { _primed = false; _needMs = Math.Min(_rePrimeMs, 2500); System.Threading.Interlocked.Increment(ref _underruns); TotalUnderruns++; }
                }
                return count;
            }
        }

        public void Dispose()
        {
            try { _output.Stop(); } catch { }
            _output.Dispose();
        }
    }
}
