using System;
using System.Collections.Concurrent;
using System.Threading.Channels;
using SDRCrew.Web.Services.Aac;
using SDRCrew.Web.Services.Codec;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// Live DAB+ listening: decodes the LATM-wrapped AAC access units produced by the DAB chain (one per selected service) with the native AAC decoder
    /// (<see cref="AacDecoder"/>: AAC-LC, SBR and parametric stereo, 960-sample frames), converts them to 48 kHz stereo 16-bit PCM and fans the PCM out to any number
    /// of subscribed HTTP responses / the desktop player. No external program is involved.
    /// </summary>
    public class DabAudioListener : IDisposable
    {
        public const int SampleRateHz = 48_000;
        public const int Channels = 2;

        private readonly ConcurrentDictionary<Guid, Channel<byte[]>> _subscribers = new();
        private readonly object _lock = new();
        private AacDecoder? _dec; private AacConfig? _decCfg; private PcmResampler?[] _rs = new PcmResampler?[2]; private int _rsRate;
        private Mp2Decoder? _mp2; private readonly float[] _mp2Pcm = new float[2 * Mp2Decoder.SamplesPerFrame];
        private bool _running; private long _frames, _errors; private string _lastError = "";

        // The player empties at a constant rate, so every stretch that gives no audio (lost samples, a resync, a bad superframe) must still take its time
        // in the output, or the reserve in the player shrinks at each one until the sound breaks up. Lost frames are replaced where they fall
        // (FeedLost); what goes missing altogether is made up by KeepTimeline, which compares the audio produced with the samples received.
        private const int IqRate = 2_048_000;
        private long _outSamples, _anchorOut, _anchorIq = -1;
        private double _drift; // slow difference between the two clocks, followed so that it is not mistaken for missing audio
        private byte[]? _last; // the last decoded block, faded out to cover a loss without a click
        /// <summary>Seconds of silence or fade inserted since Start in place of audio that could not be decoded.</summary>
        public double ConcealedSeconds { get; private set; }
        /// <summary>Seconds of audio delivered to the players since Start, the inserted ones included.</summary>
        public double AudioSeconds => _outSamples / (double)SampleRateHz;

        public bool IsRunning => _running;
        public uint? ServiceId { get; private set; }
        /// <summary>Audio frames decoded and decode errors since Start.</summary>
        public (long frames, long errors) Counters => (_frames, _errors);

        public void Start(uint serviceId)
        {
            Stop();
            lock (_lock) { ServiceId = serviceId; _dec = null; _decCfg = null; _mp2 = null; _frames = 0; _errors = 0; _lastError = ""; _outSamples = 0; _anchorIq = -1; _drift = 0; _last = null; ConcealedSeconds = 0; _running = true; }
        }

        /// <summary>Raised for every LATM frame produced by the DAB+ chain (before it is decoded): used by tests and tools that record the AAC stream.</summary>
        public event Action<byte[]>? LatmFrame;

        /// <summary>Called from DabEngine's live read loop with each LATM frame DabMscLiveDecoder produces. Best-effort: a frame that cannot be decoded is skipped.</summary>
        public void FeedLatmFrame(byte[] latmFrame)
        {
            LatmFrame?.Invoke(latmFrame);
            if (!_running) return;
            try
            {
                lock (_lock)
                {
                    if (!_running) return;
                    if (!AacLatm.TryParse(latmFrame, out var cfg, out var au) || cfg == null) { _errors++; return; }
                    if (_dec == null || _decCfg == null || _decCfg.SampleRateIndex != cfg.SampleRateIndex || _decCfg.ChannelConfig != cfg.ChannelConfig || _decCfg.Frame960 != cfg.Frame960 || _decCfg.Sbr != cfg.Sbr)
                    {
                        _dec = new AacDecoder(cfg); _decCfg = cfg;
                        AppLog.Write("DAB", $"decodificatore AAC nativo: nucleo {cfg.CoreRate} Hz, canali {cfg.ChannelConfig}, SBR {(cfg.Sbr ? "si" : "no")}, frame {cfg.FrameLength}");
                    }
                    var pcm = _dec.DecodeFrame(au, 0, au.Length);
                    _frames++;
                    Emit(ToPcm48k(pcm, _dec.OutRate));
                }
            }
            catch (AacException ex) { _errors++; Note(ex.Message); }
            catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or InvalidOperationException or NullReferenceException) { _errors++; Note(ex.GetType().Name + ": " + ex.Message); }
        }

        /// <summary>Classic DAB: one MPEG Layer II frame (24 ms, 48 kHz) per CIF. Decoded natively and fanned out as 48 kHz stereo 16-bit PCM like the DAB+ audio.</summary>
        public void FeedMp2Frame(byte[] frame)
        {
            if (!_running) return;
            try
            {
                lock (_lock)
                {
                    if (!_running) return;
                    _mp2 ??= new Mp2Decoder();
                    if (!_mp2.TryDecode(frame, frame.Length, _mp2Pcm) || _mp2.SampleRate != SampleRateHz) { _errors++; return; }
                    _frames++;
                    var bytes = new byte[Mp2Decoder.SamplesPerFrame * 4];
                    for (var i = 0; i < Mp2Decoder.SamplesPerFrame * 2; i++)
                    {
                        var v = (short)Math.Clamp((int)Math.Round(_mp2Pcm[i] * 32767f), -32768, 32767);
                        bytes[2 * i] = (byte)v; bytes[2 * i + 1] = (byte)(v >> 8);
                    }
                    Emit(bytes);
                }
            }
            catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or InvalidOperationException) { _errors++; Note(ex.GetType().Name + ": " + ex.Message); }
        }

        private void Emit(byte[] pcm)
        {
            _last = pcm;
            _outSamples += pcm.Length / 4;
            foreach (var kv in _subscribers) kv.Value.Writer.TryWrite(pcm);
        }

        /// <summary>An audio frame that could not be decoded: its duration (in 48 kHz samples) is filled with the previous frame fading out, then silence.</summary>
        public void FeedLost(int samples)
        {
            lock (_lock) { if (_running && _outSamples > 0) Conceal(samples); }
        }

        private void Conceal(int samples)
        {
            var o = new byte[samples * 4];
            if (_last is { } l)
            {
                var n = Math.Min(o.Length, l.Length) / 4;
                for (var i = 0; i < n * 2; i++)
                {
                    var v = (short)((short)(l[2 * i] | (l[2 * i + 1] << 8)) * (1.0 - (double)(i / 2) / n));
                    o[2 * i] = (byte)v; o[2 * i + 1] = (byte)(v >> 8);
                }
            }
            _last = null; // only once: a long gap is silence, not an echo
            _outSamples += samples;
            ConcealedSeconds += samples / (double)SampleRateHz;
            foreach (var kv in _subscribers) kv.Value.Writer.TryWrite(o);
        }

        /// <summary>Called once per received frame with the number of IQ samples consumed so far: fills the audio that never arrived.</summary>
        public void KeepTimeline(long iqSamples)
        {
            lock (_lock)
            {
                if (!_running || _outSamples == 0) return;
                if (_anchorIq < 0) { _anchorIq = iqSamples; _anchorOut = _outSamples; return; }
                var missing = (iqSamples - _anchorIq) * (double)SampleRateHz / IqRate - (_outSamples - _anchorOut);
                // audio comes in 120 ms superframes against 96 ms frames: up to about a quarter of a second of difference is normal
                if (missing - _drift > 0.3 * SampleRateHz)
                {
                    var fill = missing - _drift - 0.12 * SampleRateHz;
                    // after a long outage the player has run dry anyway: start counting again instead of playing seconds of silence
                    if (fill <= 4 * SampleRateHz) Conceal((int)fill);
                    else { _anchorIq = iqSamples; _anchorOut = _outSamples; _drift = 0; }
                }
                else if (missing - _drift < -SampleRateHz) { _anchorIq = iqSamples; _anchorOut = _outSamples; _drift = 0; }
                else _drift += 0.002 * (missing - _drift);
            }
        }

        private void Note(string m)
        {
            if (m != _lastError) { _lastError = m; AppLog.Write("DAB", "audio AAC: " + m + $" (frame {_frames}, errori {_errors})"); }
        }

        private byte[] ToPcm48k(float[][] pcm, int rate)
        {
            var left = pcm[0]; var right = pcm.Length > 1 ? pcm[1] : pcm[0];
            if (rate != SampleRateHz)
            {
                if (_rsRate != rate || _rs[0] == null) { _rs[0] = new PcmResampler(rate, SampleRateHz); _rs[1] = new PcmResampler(rate, SampleRateHz); _rsRate = rate; }
                left = _rs[0]!.Process(left); right = ReferenceEquals(pcm[0], right) && pcm.Length == 1 ? left : _rs[1]!.Process(right);
            }
            var n = Math.Min(left.Length, right.Length); var o = new byte[n * 4];
            for (var i = 0; i < n; i++)
            {
                var l = (short)Math.Clamp((int)Math.Round(left[i]), -32768, 32767); var r = (short)Math.Clamp((int)Math.Round(right[i]), -32768, 32767);
                o[4 * i] = (byte)l; o[4 * i + 1] = (byte)(l >> 8); o[4 * i + 2] = (byte)r; o[4 * i + 3] = (byte)(r >> 8);
            }
            return o;
        }

        public void Stop()
        {
            lock (_lock)
            {
                _running = false; ServiceId = null; _dec = null; _decCfg = null; _mp2 = null; _rs[0] = null; _rs[1] = null; _rsRate = 0;
                foreach (var kv in _subscribers) kv.Value.Writer.TryComplete();
                _subscribers.Clear();
            }
        }

        public (Guid Id, ChannelReader<byte[]> Reader) Subscribe()
        {
            var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
            var id = Guid.NewGuid();
            _subscribers[id] = channel;
            return (id, channel.Reader);
        }

        public void Unsubscribe(Guid id)
        {
            if (_subscribers.TryRemove(id, out var channel)) channel.Writer.TryComplete();
        }

        public void Dispose() => Stop();
    }
}
