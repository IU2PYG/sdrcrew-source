using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Desktop.Infrastructure
{
    /// <summary>Writes 16-bit mono PCM to a WAV file; the header is completed when the file is closed.</summary>
    public sealed class WavWriter : IDisposable
    {
        private readonly FileStream _fs;
        private readonly int _rate;
        private long _bytes;
        private readonly object _lock = new();
        private bool _closed;

        public string Path { get; }
        public double Seconds => _bytes / 2.0 / _rate;

        public WavWriter(string path, int sampleRate)
        {
            Path = path; _rate = sampleRate;
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            _fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            _fs.Write(new byte[44], 0, 44);
        }

        public void Write(byte[] pcm)
        {
            lock (_lock) { if (_closed) return; _fs.Write(pcm, 0, pcm.Length); _bytes += pcm.Length; }
        }

        public void Close()
        {
            lock (_lock)
            {
                if (_closed) return;
                _closed = true;
                var h = new byte[44];
                void P(int o, string s) { for (var i = 0; i < s.Length; i++) h[o + i] = (byte)s[i]; }
                void I(int o, int v) { h[o] = (byte)v; h[o + 1] = (byte)(v >> 8); h[o + 2] = (byte)(v >> 16); h[o + 3] = (byte)(v >> 24); }
                P(0, "RIFF"); I(4, Size32(36 + _bytes)); P(8, "WAVE"); P(12, "fmt "); I(16, 16);
                h[20] = 1; h[22] = 1; I(24, _rate); I(28, _rate * 2); h[32] = 2; h[34] = 16; P(36, "data"); I(40, Size32(_bytes));
                _fs.Seek(0, SeekOrigin.Begin); _fs.Write(h, 0, 44); _fs.Dispose();
            }
        }

        private static int Size32(long n) => n > uint.MaxValue ? -1 : unchecked((int)(uint)n);   // longer than 4 GiB: the field stays at its maximum

        public void Dispose() => Close();
    }

    /// <summary>Plays one of our WAV files (16-bit mono) through the audio output, until it ends or the token is cancelled.</summary>
    public static class WavPlayer
    {
        public static async Task PlayAsync(string path, float volume, CancellationToken token)
        {
            var data = await File.ReadAllBytesAsync(path, token);
            if (data.Length < 44) return;
            var rate = data[24] | (data[25] << 8) | (data[26] << 16) | (data[27] << 24);
            using var player = new PcmAudioPlayer(rate) { Volume = volume };
            var chunk = rate / 5 * 2;                                      // 200 ms
            for (var off = 44; off < data.Length && !token.IsCancellationRequested; off += chunk)
            {
                var n = Math.Min(chunk, data.Length - off);
                var buf = new byte[n]; Array.Copy(data, off, buf, 0, n);
                while (player.BufferedMilliseconds > 600 && !token.IsCancellationRequested) await Task.Delay(50, token);
                player.Write(buf, n);
            }
            while (player.BufferedMilliseconds > 50 && !token.IsCancellationRequested) await Task.Delay(100, token);
        }
    }
}
