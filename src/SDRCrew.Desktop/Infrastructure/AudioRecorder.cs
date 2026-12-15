using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using NAudio.Wave;
using SDRCrew.Web.Services;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Infrastructure
{
    public enum RecordingFormat { Wav, Mp3, Flac }

    // Records what a PcmAudioPlayer plays (the demodulated/decoded audio, before volume and mute) into a file in
    // the user's Music\SDRCrew folder. It hooks the player's Tap, so it follows whichever source the Hi-Fi tab mirrors.
    // WAV is written directly (NAudio); FLAC and MP3 are encoded natively (Services/Codec: FlacEncoder, Mp3Encoder), no external program.
    public sealed class AudioRecorder : IDisposable
    {
        private static readonly System.Collections.Generic.List<AudioRecorder> Live = new();
        private readonly object _lock = new();
        private WaveFileWriter? _writer;
        private SDRCrew.Web.Services.Codec.FlacEncoder? _flac; private FileStream? _flacFile;
        private SDRCrew.Web.Services.Codec.Mp3Encoder? _mp3; private FileStream? _mp3File; private SDRCrew.Web.Services.Codec.PcmResampler[]? _mp3Rs; private int _mp3Channels;
        private PcmAudioPlayer? _player;
        private long _bytes;
        private int _bytesPerSecond = 1;
        private long _lastWriteTicks;

        public bool IsRecording => _writer != null || _flac != null || _mp3 != null;
        public string? FilePath { get; private set; }
        public TimeSpan Elapsed => TimeSpan.FromSeconds(_bytes / (double)_bytesPerSecond);
        // audio really arrived in the last moments (a recording of a stalled source keeps "armed" but the tape stops)
        public bool Flowing => IsRecording && (DateTime.UtcNow.Ticks - Interlocked_Read(ref _lastWriteTicks)) < TimeSpan.TicksPerMillisecond * 700;
        public PcmAudioPlayer? Source => _player;

        private static long Interlocked_Read(ref long v) => System.Threading.Interlocked.Read(ref v);

        private static string? _folderOverride;

        public static string DefaultRecordingsFolder =>
            SDRCrew.Web.Services.PlatformPaths.Under(SDRCrew.Web.Services.PlatformPaths.Music);

        // The Hi-Fi tab lets Juri pick a different destination folder (HiFiSettings); everything else about
        // recording - naming, format, the WAV/FLAC/MP3 writer - stays the same regardless of where it lands.
        public static string RecordingsFolder => string.IsNullOrWhiteSpace(_folderOverride) ? DefaultRecordingsFolder : _folderOverride;

        public static void SetRecordingsFolder(string? path) => _folderOverride = string.IsNullOrWhiteSpace(path) ? null : path;

        /// <param name="exactBaseName">When given, the file is named exactly that (plus a counter if it exists) instead of SDRCrew_label_date.</param>
        public void Start(PcmAudioPlayer player, string label, RecordingFormat format = RecordingFormat.Wav, string? exactBaseName = null)
        {
            Stop();
            Directory.CreateDirectory(RecordingsFolder);
            var safe = string.Concat(label.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Trim();
            if (safe.Length == 0) safe = "audio";
            if (safe.Length > 40) safe = safe[..40];
            var ext = format switch { RecordingFormat.Mp3 => "mp3", RecordingFormat.Flac => "flac", _ => "wav" };
            FilePath = exactBaseName != null ? SDRCrew.Web.Services.CallLog.UniquePath(RecordingsFolder, exactBaseName, ext) : Path.Combine(RecordingsFolder, $"SDRCrew_{safe}_{DateTime.Now:yyyyMMdd_HHmmss}.{ext}");

            var waveFormat = new WaveFormat(player.SampleRate, 16, player.Channels);
            lock (_lock)
            {
                if (format == RecordingFormat.Wav)
                {
                    _writer = new WaveFileWriter(FilePath, waveFormat);
                }
                else if (format == RecordingFormat.Flac)
                {
                    _flacFile = new FileStream(FilePath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
                    _flac = new SDRCrew.Web.Services.Codec.FlacEncoder(_flacFile, player.SampleRate, player.Channels);
                }
                else
                {
                    // MP3 supports 8-48 kHz sample rates; anything else is resampled to 48 kHz first
                    var rate = player.SampleRate; _mp3Channels = Math.Min(player.Channels, 2);
                    if (Array.IndexOf(new[] { 8000, 11025, 12000, 16000, 22050, 24000, 32000, 44100, 48000 }, rate) < 0)
                    {
                        _mp3Rs = new SDRCrew.Web.Services.Codec.PcmResampler[_mp3Channels];
                        for (var c = 0; c < _mp3Channels; c++) _mp3Rs[c] = new SDRCrew.Web.Services.Codec.PcmResampler(rate, 48000);
                        rate = 48000;
                    }
                    _mp3File = new FileStream(FilePath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
                    _mp3 = new SDRCrew.Web.Services.Codec.Mp3Encoder(_mp3File, rate, _mp3Channels, rate >= 32000 ? 192 : 96);
                }
                _bytes = 0;
                _bytesPerSecond = waveFormat.AverageBytesPerSecond;
            }
            Attach(player);
            lock (Live) { if (!Live.Contains(this)) Live.Add(this); }
        }

        // Finalises every open recording (WAV headers/MP3+FLAC trailers are written when the file is closed): called
        // when the app exits - unlike the interactive Stop(), this one waits for the encoder to actually finish writing,
        // since there is no "later" for it to catch up once the process itself is gone.
        public static void StopAll()
        {
            AudioRecorder[] all;
            lock (Live) { all = Live.ToArray(); }
            foreach (var r in all) r.Stop(waitForEncoder: true);
        }

        // The source's player was replaced (e.g. the radio changed demodulation rate): keep recording if the audio
        // format is the same, otherwise the caller starts a new file.
        public bool Follow(PcmAudioPlayer? player)
        {
            if (!IsRecording || ReferenceEquals(player, _player)) return true;
            Detach();
            if (player == null) return true; // source stopped: wait for the next one
            if (player.SampleRate * player.Channels * 2 != _bytesPerSecond) return false;
            Attach(player);
            return true;
        }

        private void Attach(PcmAudioPlayer player)
        {
            _player = player;
            player.Tap += OnTap;
        }

        private void Detach()
        {
            if (_player != null) _player.Tap -= OnTap;
            _player = null;
        }

        // channel reduction (more than two channels) and/or sample rate conversion before the MP3 encoder
        private void WriteMp3Converted(byte[] pcm, int count)
        {
            var inCh = _player?.Channels ?? _mp3Channels; var frames = count / (2 * inCh); if (frames == 0) return;
            var chans = new float[_mp3Channels][];
            for (var c = 0; c < _mp3Channels; c++) { chans[c] = new float[frames]; for (var i = 0; i < frames; i++) chans[c][i] = (short)(pcm[(i * inCh + c) * 2] | (pcm[(i * inCh + c) * 2 + 1] << 8)); }
            if (_mp3Rs != null) for (var c = 0; c < _mp3Channels; c++) chans[c] = _mp3Rs[c].Process(chans[c]);
            var n = chans[0].Length; var o = new byte[n * _mp3Channels * 2];
            for (var i = 0; i < n; i++) for (var c = 0; c < _mp3Channels; c++) { var v = (short)Math.Clamp((int)Math.Round(chans[c][i]), -32768, 32767); o[(i * _mp3Channels + c) * 2] = (byte)v; o[(i * _mp3Channels + c) * 2 + 1] = (byte)(v >> 8); }
            _mp3!.Write(o, 0, o.Length);
        }

        private void OnTap(byte[] pcm, int count)
        {
            lock (_lock)
            {
                if (_writer != null)
                {
                    _writer.Write(pcm, 0, count);
                }
                else if (_flac != null)
                {
                    _flac.Write(pcm, 0, count);
                }
                else if (_mp3 != null)
                {
                    if (_mp3Rs == null && _player != null && _player.Channels == _mp3Channels) _mp3.Write(pcm, 0, count);
                    else WriteMp3Converted(pcm, count);
                }
                else return;

                _bytes += count;
                System.Threading.Interlocked.Exchange(ref _lastWriteTicks, DateTime.UtcNow.Ticks);
            }
        }

        public void Stop(bool waitForEncoder = false)
        {
            Detach();
            WaveFileWriter? writer;
            SDRCrew.Web.Services.Codec.Mp3Encoder? mp3; FileStream? mp3File;
            SDRCrew.Web.Services.Codec.FlacEncoder? flac; FileStream? flacFile;
            lock (_lock)
            {
                flac = _flac; _flac = null; flacFile = _flacFile; _flacFile = null;
                writer = _writer; _writer = null;
                mp3 = _mp3; _mp3 = null; mp3File = _mp3File; _mp3File = null; _mp3Rs = null;
            }
            try { writer?.Dispose(); } catch { }
            try { flac?.Finish(); } catch { }
            try { flacFile?.Dispose(); } catch { }

            // finishing the encoders is quick (a fraction of a second), so the REC button does not need to wait on a background task
            try { mp3?.Finish(); } catch { }
            try { mp3File?.Dispose(); } catch { }

            lock (Live) { Live.Remove(this); }
        }

        public void Dispose() => Stop();
    }
}
