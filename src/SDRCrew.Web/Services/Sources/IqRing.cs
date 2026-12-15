using System;
using System.IO;
using System.Text;

namespace SDRCrew.Web.Services.Sources
{
    /// <summary>
    /// "Time machine": the last few minutes of the raw 8-bit IQ the dongle delivers, kept in a ring file on disk (nothing in memory), so that what
    /// was just heard can be saved afterwards as a SigMF recording and decoded or analysed later. The ring starts again whenever the frequency or
    /// the sample rate changes (a recording has one centre and one rate), and covers at most 2 GB.
    /// </summary>
    internal sealed class IqRing : IDisposable
    {
        private const long MaxBytes = 2L * 1024 * 1024 * 1024;
        private readonly object _lock = new();
        private readonly string _path; private readonly int _minutes;
        private FileStream? _fs;
        private long _capacity, _written;               // _written: bytes since the last reset (the ring holds the last _capacity of them)
        private double _rate, _center; private DateTime _startUtc;

        public IqRing(string path, int minutes) { _path = path; _minutes = Math.Max(1, minutes); }

        /// <summary>Starts a new recording period: the file is sized for the new rate.</summary>
        public void Reset(double sampleRate, double centerHz)
        {
            lock (_lock)
            {
                _rate = sampleRate; _center = centerHz; _written = 0; _startUtc = DateTime.UtcNow;
                var want = (long)(_minutes * 60 * Math.Max(1, sampleRate) * 2);
                var cap = Math.Clamp(want, 1 << 20, MaxBytes);
                if (_fs == null || cap != _capacity)
                {
                    _fs?.Dispose();
                    Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                    _fs = new FileStream(_path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite, 1 << 16, FileOptions.DeleteOnClose);
                    _fs.SetLength(cap);
                    _capacity = cap;
                }
            }
        }

        public void Write(byte[] buf, int count)
        {
            lock (_lock)
            {
                if (_fs == null || count <= 0) return;
                var pos = _written % _capacity;
                var first = (int)Math.Min(count, _capacity - pos);
                _fs.Position = pos; _fs.Write(buf, 0, first);
                if (first < count) { _fs.Position = 0; _fs.Write(buf, first, count - first); }
                _written += count;
            }
        }

        public double SecondsAvailable { get { lock (_lock) return _rate > 0 ? Math.Min(_written, _capacity) / (_rate * 2) : 0; } }

        /// <summary>Saves the last <paramref name="seconds"/> (or what there is) as a SigMF pair: <paramref name="path"/> is the .sigmf-data file. Returns the bytes saved.</summary>
        public long Save(double seconds, string path)
        {
            lock (_lock)
            {
                if (_fs == null || _rate <= 0 || _written <= 0) throw new InvalidOperationException(Loc.T("Niente da salvare: nessun segnale registrato (il dongle deve avere un modulo in ascolto).", "Nothing to save: no signal recorded (a tab must be listening on the dongle)."));
                var avail = Math.Min(_written, _capacity);
                var want = Math.Min(avail, (long)(seconds * _rate * 2));
                want -= want % 2;
                var start = _written - want;                             // absolute position (since the reset) of the first byte to save
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                using (var o = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                {
                    var buf = new byte[1 << 20]; var done = 0L;
                    while (done < want)
                    {
                        var abs = start + done; var pos = abs % _capacity;
                        var n = (int)Math.Min(Math.Min(buf.Length, want - done), _capacity - pos);
                        _fs.Position = pos; var got = 0; while (got < n) { var r = _fs.Read(buf, got, n - got); if (r <= 0) break; got += r; }
                        o.Write(buf, 0, got); done += n;
                    }
                }
                var begin = _startUtc.AddSeconds(start / (_rate * 2));
                var metaPath = path.EndsWith(".sigmf-data", StringComparison.OrdinalIgnoreCase) ? path[..^".sigmf-data".Length] + ".sigmf-meta" : path + ".sigmf-meta";
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                File.WriteAllText(metaPath,
                    "{\n  \"global\": {\n    \"core:datatype\": \"cu8\",\n    \"core:sample_rate\": " + _rate.ToString("0", inv) + ",\n    \"core:version\": \"1.0.0\",\n    \"core:recorder\": \"SDRCrew time machine\",\n    \"core:description\": \"Last " + (want / (_rate * 2)).ToString("0.0", inv) + " s of the dongle stream\"\n  },\n" +
                    "  \"captures\": [\n    {\n      \"core:sample_start\": 0,\n      \"core:frequency\": " + _center.ToString("0", inv) + ",\n      \"core:datetime\": \"" + begin.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", inv) + "\"\n    }\n  ],\n  \"annotations\": []\n}\n", new UTF8Encoding(false));
                return want;
            }
        }

        public void Dispose() { lock (_lock) { _fs?.Dispose(); _fs = null; } }
    }
}
