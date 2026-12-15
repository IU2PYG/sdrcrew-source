using System;
using System.IO;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Dsp;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Aprs
{
    public class AprsSettings
    {
        /// <summary>APRS frequency in MHz (144.800 = Europe and Africa).</summary>
        public double FrequencyMHz { get; set; } = 144.800;
        public int DeviceIndex { get; set; }
        public bool GainAuto { get; set; } = true;
        public int GainTenthsDb { get; set; } = 400;
        public bool RtlAgc { get; set; }
        public int PpmError { get; set; }
    }

    public class AprsSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "aprs_settings.json");
        private readonly object _lock = new();
        private AprsSettings? _cached;

        public AprsSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try { if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<AprsSettings>(File.ReadAllText(_path)); }
                catch { /* corrupt file - defaults */ }
                if (_cached == null)
                {
                    // first run: start from the dongle calibration of the SDR tab
                    var d = DongleDefaults.FromSpectrum();
                    _cached = new AprsSettings { PpmError = d.PpmError, GainAuto = d.GainAuto, GainTenthsDb = d.GainTenthsDb };
                }
                return _cached;
            }
        }

        public void Save(AprsSettings s)
        {
            lock (_lock)
            {
                _cached = s;
                try { File.WriteAllText(_path, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true })); } catch { }
            }
        }
    }

    /// <summary>
    /// APRS receiver: the dongle (shared through the hub) is tuned 100 kHz away from the APRS channel so the receiver's own
    /// DC spike stays out of it; the channel is filtered and FM-demodulated to 22.05 kHz audio, which the AFSK demodulator
    /// turns into AX.25 frames and AprsParser into packets.
    /// </summary>
    public class AprsEngine : IDisposable
    {
        public const int AudioRate = 22050;
        private const int SampleRate = AudioRate * 48;      // 1,058,400 S/s: an exact multiple of the audio rate
        private const double TuneOffsetHz = 100_000;

        private TcpClient? _client;
        private CancellationTokenSource? _cts;
        private long _frames;
        private volatile float _level;

        public AprsSettingsStore SettingsStore { get; } = new();

        public event Action<AprsPacket>? PacketReceived;
        public event Action? StatusChanged;

        public bool IsRunning { get; private set; }
        public int DeviceIndex { get; private set; }
        public string? LastError { get; private set; }
        public long FrameCount => Interlocked.Read(ref _frames);

        /// <summary>Recent audio level 0..1 (peak of the last block): shows that the channel carries something.</summary>
        public float AudioLevel => _level;

        public async Task StartAsync(int deviceIndex)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Il modulo APRS è già in esecuzione.", "The APRS module is already running."));
            DeviceIndex = deviceIndex;
            LastError = null;
            _frames = 0;
            _level = 0;
            var client = await RtlTcp.ConnectAsync(deviceIndex);
            _client = client;
            _cts = new CancellationTokenSource();
            IsRunning = true;
            var token = _cts.Token;
            var s = SettingsStore.Load();
            _ = Task.Run(() => ReadLoopAsync(client, s, token));
            StatusChanged?.Invoke();
        }

        public void Stop()
        {
            _cts?.Cancel();
            IsRunning = false;
            var client = _client;
            _client = null;
            try { client?.Dispose(); } catch { }
            StatusChanged?.Invoke();
        }

        private async Task ReadLoopAsync(TcpClient client, AprsSettings s, CancellationToken token)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var tune = (long)Math.Round(s.FrequencyMHz * 1e6 - TuneOffsetHz);
                    RtlTcp.Send(stream, RtlTcp.CmdSampleRate, SampleRate);
                    RtlTcp.Send(stream, RtlTcp.CmdGainMode, s.GainAuto ? 0 : 1);
                    if (!s.GainAuto) RtlTcp.Send(stream, RtlTcp.CmdGain, s.GainTenthsDb);
                    RtlTcp.Send(stream, RtlTcp.CmdAgcMode, s.RtlAgc ? 1 : 0);
                    RtlTcp.Send(stream, RtlTcp.CmdDirectSampling, 0);
                    RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, s.PpmError);
                    RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, tune);

                    // 1,058,400 -> /24 -> 44,100 -> /2 -> 22,050 ; channel filter 8 kHz (APRS is +-3 kHz deviation)
                    var down = new ChannelDownconverter(SampleRate, TuneOffsetHz, boxcar: 24, firDecimation: 2, cutoffHz: 8_000, taps: 63);
                    var demod = new AfskDemodulator(AudioRate);
                    demod.FrameDecoded += OnFrame;

                    const int frames = 16464;                   // a multiple of 48, so every block gives whole audio samples
                    var buffer = new byte[frames * 2];
                    var re = new float[frames / 48 + 4];
                    var im = new float[re.Length];
                    var audio = new float[re.Length];
                    double pr = 0, pi = 0;
                    while (!token.IsCancellationRequested)
                    {
                        await RtlTcp.ReadExactAsync(stream, buffer, token);
                        var n = down.Process(buffer, frames, re, im);
                        float peak = 0;
                        for (var i = 0; i < n; i++)
                        {
                            // FM discriminator: phase step between samples, scaled so +-3 kHz deviation is about +-1
                            var d = Math.Atan2(im[i] * pr - re[i] * pi, re[i] * pr + im[i] * pi);
                            pr = re[i]; pi = im[i];
                            var a = (float)(d / 0.85);
                            audio[i] = a;
                            var m = Math.Abs(a);
                            if (m > peak) peak = Math.Min(m, 1f);
                        }
                        _level = peak;
                        demod.Process(audio.AsSpan(0, n));
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
            catch (Exception ex) { LastError = ex.Message; }
            finally
            {
                IsRunning = false;
                StatusChanged?.Invoke();
            }
        }

        private void OnFrame(byte[] frame)
        {
            if (!Ax25Frame.TryParse(frame, out var ax)) return;
            var packet = AprsParser.Parse(ax, DateTime.Now);
            Interlocked.Increment(ref _frames);
            PacketReceived?.Invoke(packet);
        }

        public void InjectPacket(AprsPacket p) => PacketReceived?.Invoke(p);

        public void Dispose() => Stop();
    }
}
