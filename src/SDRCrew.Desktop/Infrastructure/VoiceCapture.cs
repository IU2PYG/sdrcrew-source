using System;
using System.Collections.Generic;
using NAudio.Wave;

namespace SDRCrew.Desktop.Infrastructure
{
    // One spoken sentence from the default microphone: 16 kHz mono, stops by itself after about a second of quiet once speech
    // was heard (or after MaxSeconds), or when Stop() is called. Finished fires once on the UI thread with the samples
    // (empty array when nothing was said).
    public sealed class VoiceCapture : IDisposable
    {
        public const double MaxSeconds = 8, QuietSeconds = 1.0, LoudRms = 0.02;
        private WaveInEvent? _in;
        private readonly List<short> _buf = new();
        private DateTime _start, _lastLoud;
        private bool _heard, _done;

        public event Action<short[]>? Finished;
        /// <summary>RMS (0..1) of each 60 ms block, for a level animation.</summary>
        public event Action<double>? Level;

        public static bool HasMicrophone => WaveInEvent.DeviceCount > 0;

        public void Start()
        {
            _in = new WaveInEvent { WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 60 };
            _in.DataAvailable += OnData;
            _start = _lastLoud = DateTime.UtcNow;
            _in.StartRecording();
        }

        private void OnData(object? s, WaveInEventArgs e)
        {
            if (_done) return;
            double sum = 0; var n = e.BytesRecorded / 2;
            for (var i = 0; i < n; i++)
            {
                var v = BitConverter.ToInt16(e.Buffer, i * 2);
                _buf.Add(v);
                sum += (v / 32768.0) * (v / 32768.0);
            }
            var now = DateTime.UtcNow;
            var rms = n > 0 ? Math.Sqrt(sum / n) : 0;
            Level?.Invoke(rms);
            if (rms > LoudRms) { _heard = true; _lastLoud = now; }
            if ((_heard && (now - _lastLoud).TotalSeconds > QuietSeconds) || (now - _start).TotalSeconds > MaxSeconds) Stop();
        }

        public void Stop()
        {
            if (_done) return;
            _done = true;
            try { _in?.StopRecording(); } catch { }
            Finished?.Invoke(_heard ? _buf.ToArray() : Array.Empty<short>());
        }

        public void Dispose()
        {
            _done = true;
            try { _in?.Dispose(); } catch { }
            _in = null;
        }
    }
}
