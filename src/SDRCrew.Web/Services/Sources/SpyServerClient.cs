using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.Sources
{
    /// <summary>
    /// Client of an Airspy SpyServer (network IQ streaming, default port 5555): a hello with the protocol version, a device description, then settings
    /// (IQ format, decimation stage, gain, frequency, streaming on) and a push of IQ messages. All numbers are 32-bit little-endian.
    /// Receive only. The sample rate is the server's maximum divided by two for each decimation stage.
    /// </summary>
    public sealed class SpyServerClient : IDisposable
    {
        public const uint ProtocolVersion = (2u << 24) | (0u << 16) | 1700;
        private const int MaxBody = 1 << 20;

        public sealed record DeviceInfo(uint DeviceType, uint Serial, uint MaximumSampleRate, uint MaximumBandwidth, uint DecimationStageCount, uint GainStageCount, uint MaximumGainIndex,
                                        uint MinimumFrequency, uint MaximumFrequency, uint Resolution, uint MinimumIQDecimation, uint ForcedIQFormat)
        {
            public string TypeName => DeviceType switch { 1 => "Airspy One", 2 => "Airspy HF+", 3 => "RTL-SDR", _ => "?" };
            /// <summary>Sample rates the server can stream: the maximum, halved once per stage.</summary>
            public double RateOfStage(int stage) => MaximumSampleRate / Math.Pow(2, stage);
        }

        public sealed record SyncInfo(uint CanControl, uint Gain, uint DeviceCenterFrequency, uint IqCenterFrequency, uint FftCenterFrequency, uint MinIq, uint MaxIq, uint MinFft, uint MaxFft);

        private readonly TcpClient _tcp = new(); private NetworkStream? _stream; private readonly CancellationTokenSource _cts = new(); private Task? _reader;
        private readonly object _sendLock = new();
        public DeviceInfo? Info { get; private set; }
        public SyncInfo? Sync { get; private set; }
        public int Stage { get; private set; } = -1;
        public int Format { get; private set; } = 1;
        public bool Connected => _tcp.Connected && !_cts.IsCancellationRequested;
        public long Messages { get; private set; }
        /// <summary>Interleaved I,Q floats (-1..1) of one IQ message.</summary>
        public event Action<float[], int>? Iq;
        public event Action<string>? Closed;

        public async Task ConnectAsync(string host, int port, string clientName = "SDRCrew", CancellationToken ct = default)
        {
            using var to = CancellationTokenSource.CreateLinkedTokenSource(ct); to.CancelAfter(TimeSpan.FromSeconds(8));
            await _tcp.ConnectAsync(host, port, to.Token); _tcp.NoDelay = true; _stream = _tcp.GetStream();
            var name = Encoding.UTF8.GetBytes(clientName); var body = new byte[4 + name.Length];
            BitConverter.GetBytes(ProtocolVersion).CopyTo(body, 0); name.CopyTo(body, 4);
            SendCommand(0, body);
            // the device description comes first, then (usually) the client sync
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (Info == null && DateTime.UtcNow < deadline) { if (!await ReadMessageAsync(to.Token)) break; }
            if (Info == null) throw new InvalidOperationException("SpyServer: no device description (not a SpyServer, or it is full)");
            _reader = Task.Run(ReadLoop);
        }

        private void SendCommand(uint type, byte[] body)
        {
            var buf = new byte[8 + body.Length]; BitConverter.GetBytes(type).CopyTo(buf, 0); BitConverter.GetBytes((uint)body.Length).CopyTo(buf, 4); body.CopyTo(buf, 8);
            lock (_sendLock) _stream!.Write(buf, 0, buf.Length);
        }

        public void SetSetting(uint setting, uint value)
        {
            var b = new byte[8]; BitConverter.GetBytes(setting).CopyTo(b, 0); BitConverter.GetBytes(value).CopyTo(b, 4); SendCommand(2, b);
        }

        /// <summary>IQ only, the given format (1 uint8, 2 int16, 4 float), decimation stage, then start.</summary>
        public void Start(int format, int stage, long frequencyHz, int gainIndex = -1)
        {
            Format = format; Stage = stage;
            SetSetting(100, (uint)format); SetSetting(0, 1); SetSetting(102, (uint)stage);
            if (gainIndex >= 0 && (Sync?.CanControl ?? 0) != 0) SetSetting(2, (uint)gainIndex);
            SetSetting(101, (uint)frequencyHz); SetSetting(1, 1);
        }

        public void SetFrequency(long hz) => SetSetting(101, (uint)hz);
        public void SetStage(int stage) { Stage = stage; SetSetting(102, (uint)stage); }
        public void SetGainIndex(int index) { if ((Sync?.CanControl ?? 0) != 0) SetSetting(2, (uint)index); }
        public void Stop() { try { SetSetting(1, 0); } catch { } }

        private async Task<bool> ReadExactAsync(byte[] buf, int count, CancellationToken ct)
        {
            var got = 0; while (got < count) { var n = await _stream!.ReadAsync(buf.AsMemory(got, count - got), ct); if (n == 0) return false; got += n; }
            return true;
        }

        private readonly byte[] _hdr = new byte[20]; private byte[] _body = new byte[4096];

        private async Task<bool> ReadMessageAsync(CancellationToken ct)
        {
            if (!await ReadExactAsync(_hdr, 20, ct)) return false;
            var type = BitConverter.ToUInt32(_hdr, 4) & 0xFFFF; var size = (int)BitConverter.ToUInt32(_hdr, 16);
            if (size < 0 || size > MaxBody) throw new InvalidDataException("SpyServer: body too large");
            if (_body.Length < size) _body = new byte[size];
            if (size > 0 && !await ReadExactAsync(_body, size, ct)) return false;
            Messages++;
            switch (type)
            {
                case 0 when size >= 48:
                    { uint U(int i) => BitConverter.ToUInt32(_body, i * 4); Info = new DeviceInfo(U(0), U(1), U(2), U(3), U(4), U(5), U(6), U(7), U(8), U(9), U(10), U(11)); break; }
                case 1 when size >= 36:
                    { uint U(int i) => BitConverter.ToUInt32(_body, i * 4); Sync = new SyncInfo(U(0), U(1), U(2), U(3), U(4), U(5), U(6), U(7), U(8)); break; }
                case 100: case 101: case 102: case 103: ToFloat(type, size); break;
            }
            return true;
        }

        private float[] _f = new float[0];
        private void ToFloat(uint type, int size)
        {
            var bps = type switch { 100 => 1, 101 => 2, 102 => 3, _ => 4 }; var n = size / bps; if (n < 2) return; n &= ~1;
            if (_f.Length < n) _f = new float[n];
            switch (type)
            {
                case 100: for (var i = 0; i < n; i++) _f[i] = (_body[i] - 128) / 128f; break;
                case 101: for (var i = 0; i < n; i++) _f[i] = BitConverter.ToInt16(_body, 2 * i) / 32768f; break;
                case 102: for (var i = 0; i < n; i++) { var v = _body[3 * i] | (_body[3 * i + 1] << 8) | (_body[3 * i + 2] << 16); if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000); _f[i] = v / 8388608f; } break;
                default: for (var i = 0; i < n; i++) _f[i] = BitConverter.ToSingle(_body, 4 * i); break;
            }
            Iq?.Invoke(_f, n / 2);
        }

        private async Task ReadLoop()
        {
            try { while (!_cts.IsCancellationRequested) if (!await ReadMessageAsync(_cts.Token)) break; Closed?.Invoke("closed by the server"); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Closed?.Invoke(ex.Message); }
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            try { _tcp.Dispose(); } catch { }
            try { _reader?.Wait(500); } catch { }
        }
    }
}
