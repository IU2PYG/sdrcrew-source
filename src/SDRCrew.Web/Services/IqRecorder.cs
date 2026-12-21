using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services
{
    // Records the raw IQ stream of the spectrum engine to a WAV file (8-bit unsigned PCM, 2 channels = I and Q), the same
    // layout SDR#, SDR++ and HDSDR read: the centre frequency is in the file name ("..._100000000Hz_IQ.wav") and in the
    // "auxi" chunk, the sample rate in the fmt chunk. At 2.048 MS/s that is 4 MB per second, so a WAV (32-bit sizes) is
    // closed and a new one started at about 3.8 GB (a little over 15 minutes), with no gap.
    public sealed class IqRecorder : IDisposable
    {
        private const int ChunkBytes = 64 * 1024;
        private const long MaxFileBytes = 3_800_000_000;
        private const long MinFreeBytes = 1_000_000_000;
        private const int HeaderBytes = 216;       // RIFF(12) + fmt(24) + auxi(8+164) + data(8)

        private readonly object _gate = new();
        private Channel<byte[]>? _queue;
        private Task? _writer;
        private byte[] _acc = new byte[ChunkBytes];
        private int _accLen;
        private long _totalBytes;
        private long _droppedBytes;
        private int _sampleRate;
        private long _centerHz;
        private string _folder = "";
        private DateTime _startUtc;
        private string? _filePath;
        private volatile string? _error;

        /// <summary>Compress while recording ("..._IQ.wav.sbr", see <see cref="IqCompressor"/>). Read when a recording starts.</summary>
        public bool Compress { get; set; }
        private bool _compress; private long _diskBytes;
        public bool IsCompressing => _compress;
        /// <summary>Size of the current file on disk (smaller than <see cref="BytesWritten"/> when compressing).</summary>
        public long DiskBytes => Interlocked.Read(ref _diskBytes);

        public bool IsRecording { get; private set; }
        public string? FilePath => _filePath;
        public long BytesWritten => Interlocked.Read(ref _totalBytes);
        public long DroppedBytes => Interlocked.Read(ref _droppedBytes);
        public string? Error => _error;
        public TimeSpan Elapsed => _sampleRate > 0 ? TimeSpan.FromSeconds(BytesWritten / 2.0 / _sampleRate) : TimeSpan.Zero;

        public static string DefaultFolder =>
            PlatformPaths.Under(PlatformPaths.Documents, "Registrazioni IQ");

        public static string FileNameFor(DateTime utc, long centerHz) =>
            $"SDRCrew_{utc:yyyyMMdd_HHmmss}Z_{centerHz.ToString(CultureInfo.InvariantCulture)}Hz_IQ.wav";

        public string Start(string folder, long centerHz, int sampleRate)
        {
            lock (_gate)
            {
                if (IsRecording) throw new InvalidOperationException(Loc.T("Registrazione già in corso.", "Recording already in progress."));
                Directory.CreateDirectory(folder);
                _folder = folder;
                _centerHz = centerHz;
                _sampleRate = sampleRate;
                _totalBytes = 0;
                _droppedBytes = 0;
                _accLen = 0;
                _error = null;
                _compress = Compress; _diskBytes = 0;
                _startUtc = DateTime.UtcNow;
                var path = UniquePath(folder, _startUtc, centerHz, _compress);
                _filePath = path;
                _queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(512) { FullMode = BoundedChannelFullMode.Wait, SingleWriter = true });
                var queue = _queue;
                IsRecording = true;
                _writer = Task.Run(() => WriterLoop(queue, path));
                return path;
            }
        }

        private static string UniquePath(string folder, DateTime utc, long centerHz, bool compress)
        {
            var path = Path.Combine(folder, FileNameFor(utc, centerHz));
            for (var i = 1; File.Exists(path) || File.Exists(path + IqCompressor.Extension); i++)
                path = Path.Combine(folder, FileNameFor(utc, centerHz).Replace("_IQ.wav", $"_IQ_{i}.wav"));
            return compress ? path + IqCompressor.Extension : path;
        }

        // Called from the read loop only. Copies the block; never blocks (a full queue drops the data and counts it).
        public void Write(byte[] data, int count)
        {
            var queue = _queue;
            if (!IsRecording || queue == null) return;
            var offset = 0;
            while (offset < count)
            {
                var n = Math.Min(count - offset, ChunkBytes - _accLen);
                Buffer.BlockCopy(data, offset, _acc, _accLen, n);
                _accLen += n; offset += n;
                if (_accLen == ChunkBytes)
                {
                    if (!queue.Writer.TryWrite(_acc)) Interlocked.Add(ref _droppedBytes, ChunkBytes);
                    _acc = new byte[ChunkBytes];
                    _accLen = 0;
                }
            }
        }

        // A new file at another centre frequency (the dongle was retuned): the old file is closed first.
        public string Restart(long centerHz)
        {
            var folder = _folder;
            var rate = _sampleRate;
            Stop();
            return Start(folder, centerHz, rate);
        }

        // Ends the recording; the file is complete (header patched) when this returns.
        public void Stop()
        {
            Task? writer;
            lock (_gate)
            {
                if (!IsRecording) return;
                IsRecording = false;
                var queue = _queue;
                if (queue != null)
                {
                    if (_accLen > 0)
                    {
                        var rest = new byte[_accLen];
                        Buffer.BlockCopy(_acc, 0, rest, 0, _accLen);
                        queue.Writer.TryWrite(rest);
                    }
                    queue.Writer.TryComplete();
                }
                _accLen = 0;
                writer = _writer;
                _queue = null;
            }
            try { writer?.Wait(TimeSpan.FromSeconds(15)); } catch { /* the writer reports its own errors through Error */ }
        }

        private async Task WriterLoop(Channel<byte[]> queue, string firstPath)
        {
            FileStream? fs = null;
            Stream? data = null;                // the file itself, or the compressor writing into it
            long fileData = 0;
            var lastPatch = DateTime.UtcNow;
            try
            {
                fs = OpenFile(firstPath, _startUtc);
                data = DataStream(fs);
                await foreach (var chunk in queue.Reader.ReadAllAsync())
                {
                    if (fileData + chunk.Length > MaxFileBytes)
                    {
                        CloseData(fs, data!, fileData);
                        var now = DateTime.UtcNow;
                        var path = UniquePath(_folder, now, _centerHz, _compress);
                        _filePath = path;
                        fs = OpenFile(path, now);
                        data = DataStream(fs);
                        fileData = 0;
                    }
                    if (new DriveInfo(Path.GetPathRoot(fs.Name)!).AvailableFreeSpace < MinFreeBytes)
                    {
                        _error = Loc.T("Spazio su disco quasi esaurito: registrazione fermata.", "Disk space almost full: recording stopped.");
                        IsRecording = false;
                        break;
                    }
                    await data!.WriteAsync(chunk);
                    Interlocked.Exchange(ref _diskBytes, fs.Position);
                    fileData += chunk.Length;
                    Interlocked.Add(ref _totalBytes, chunk.Length);
                    if (DateTime.UtcNow - lastPatch > TimeSpan.FromSeconds(5))
                    {
                        lastPatch = DateTime.UtcNow;
                        data.Flush();                                     // what is compressed so far can be read back
                        PatchHeader(fs, fileData, withStopTime: false); // a crash leaves a file players can still open
                    }
                }
            }
            catch (Exception ex)
            {
                _error = ex.Message;
                IsRecording = false;
            }
            finally
            {
                if (fs != null && data != null) { try { CloseData(fs, data, fileData); } catch (Exception ex) { _error = ex.Message; fs.Dispose(); } }
                else fs?.Dispose();
            }
        }

        private Stream DataStream(FileStream fs) => _compress ? new System.IO.Compression.BrotliStream(fs, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true) : fs;

        private void CloseData(FileStream fs, Stream data, long dataBytes)
        {
            if (!ReferenceEquals(data, fs)) data.Dispose();          // writes the end of the compressed stream
            Interlocked.Exchange(ref _diskBytes, fs.Position);
            FinishFile(fs, dataBytes);
            fs.Dispose();
        }

        private FileStream OpenFile(string path, DateTime startUtc)
        {
            var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20);
            using var w = new BinaryWriter(fs, Encoding.ASCII, leaveOpen: true);
            if (_compress) { w.Write(IqCompressor.StreamMagic); w.Write((long)HeaderBytes); }     // the WAV header stays uncompressed, so it can be patched
            w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(0); w.Write(Encoding.ASCII.GetBytes("WAVE"));
            w.Write(Encoding.ASCII.GetBytes("fmt ")); w.Write(16);
            w.Write((short)1);                 // PCM
            w.Write((short)2);                 // I, Q
            w.Write(_sampleRate);
            w.Write(_sampleRate * 2);          // byte rate
            w.Write((short)2);                 // block align
            w.Write((short)8);                 // unsigned 8-bit
            w.Write(Encoding.ASCII.GetBytes("auxi")); w.Write(164);
            WriteSystemTime(w, startUtc);
            WriteSystemTime(w, startUtc);      // stop time, patched when the file is closed
            w.Write((int)_centerHz);           // centre frequency
            w.Write(_sampleRate);              // A/D sampling frequency
            w.Write(0);                        // IF frequency
            w.Write(_sampleRate);              // bandwidth
            w.Write(0);                        // I/Q offset
            for (var i = 0; i < 4; i++) w.Write(0);
            w.Write(new byte[96]);             // next file name
            w.Write(Encoding.ASCII.GetBytes("data")); w.Write(0);
            w.Flush();
            return fs;
        }

        private static void WriteSystemTime(BinaryWriter w, DateTime t)
        {
            w.Write((ushort)t.Year); w.Write((ushort)t.Month); w.Write((ushort)t.DayOfWeek); w.Write((ushort)t.Day);
            w.Write((ushort)t.Hour); w.Write((ushort)t.Minute); w.Write((ushort)t.Second); w.Write((ushort)t.Millisecond);
        }

        private static void FinishFile(FileStream fs, long dataBytes) => PatchHeader(fs, dataBytes, withStopTime: true);

        /// <summary>A RIFF size field: the real size, or 0xFFFFFFFF when the file is longer than the field can say.</summary>
        internal static int Size32(long n) => n > uint.MaxValue ? -1 : unchecked((int)(uint)n);

        private static void PatchHeader(FileStream fs, long dataBytes, bool withStopTime)
        {
            var end = fs.Position;
            var at = fs.Name.EndsWith(IqCompressor.Extension, StringComparison.OrdinalIgnoreCase) ? IqCompressor.StreamPrefixBytes : 0;
            using var w = new BinaryWriter(fs, Encoding.ASCII, leaveOpen: true);
            fs.Flush();
            fs.Position = at + 4; w.Write(Size32(HeaderBytes - 8 + dataBytes));   // past 4 GiB the field stays at its maximum: players then read to the end of the file
            fs.Position = at + HeaderBytes - 4; w.Write(Size32(dataBytes));
            if (withStopTime) { fs.Position = at + 36 + 8 + 16; WriteSystemTime(w, DateTime.UtcNow); }
            w.Flush();
            fs.Position = end;
        }

        public void Dispose() => Stop();
    }
}
