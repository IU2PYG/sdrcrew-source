using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Dsp;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Drm
{
    public class DrmSettings
    {
        public int DeviceIndex { get; set; }
        public double FrequencyKHz { get; set; } = 13690;
        public bool GainAuto { get; set; }
        public int GainTenthsDb { get; set; } = 364;
        public int PpmError { get; set; }
        public bool RtlAgc { get; set; }
        /// <summary>0 = tuner, 1 = direct sampling I, 2 = direct sampling Q.</summary>
        public int DirectSamplingMode { get; set; } = 2;
        /// <summary>Swap the sidebands (the signal comes out mirrored with some receivers).</summary>
        public bool FlipSpectrum { get; set; }
    }

    public class DrmSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "drm_settings.json");
        private readonly object _lock = new();
        private DrmSettings? _cached;

        public DrmSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try { if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<DrmSettings>(File.ReadAllText(_path)); }
                catch { /* corrupt file - defaults */ }
                if (_cached == null)
                {
                    var d = DongleDefaults.FromSpectrum();
                    var sp = new SpectrumSettingsStore().Load();
                    _cached = new DrmSettings { PpmError = d.PpmError, DirectSamplingMode = sp.DirectSamplingMode };
                }
                return _cached;
            }
        }

        public void Save(DrmSettings s)
        {
            lock (_lock)
            {
                _cached = s;
                try { File.WriteAllText(_path, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true })); } catch { }
            }
        }
    }

    /// <summary>
    /// DRM (Digital Radio Mondiale) reception in real time, all native. The dongle's IQ (shared hub) is brought down to 48 kS/s complex around the DRM carrier and fed to
    /// <see cref="DrmReceiver"/> (acquisition, FAC/SDC/MSC) whose audio frames go through <see cref="DrmAudioPipeline"/> (xHE-AAC and classic AAC) to the player.
    /// </summary>
    public class DrmEngine : IDisposable
    {
        private const int HubRate = 240_000;
        private const double TuneOffsetHz = 100_000;
        private const int NativeRate = 48000;

        private TcpClient? _client;
        private CancellationTokenSource? _cts;
        private volatile float _level;
        private DateTime _lastAudio = DateTime.MinValue;
        private long _audioBytes;
        private DrmReceiver? _native; private DrmAudioPipeline? _pipeline; private System.Threading.Channels.Channel<System.Numerics.Complex[]>? _queue;

        public DrmSettingsStore SettingsStore { get; } = new();
        /// <summary>Decoded audio: 16-bit stereo little-endian PCM, with its sample rate.</summary>
        public event Action<byte[], int>? AudioReady;
        public event Action? StatusChanged;
        public event Action<string>? LogLine;
        /// <summary>A slideshow picture (JPEG, PNG, GIF or BMP bytes with its name) came in over the data service.</summary>
        public event Action<byte[], string>? SlideReceived;

        public bool IsRunning { get; private set; }
        public int DeviceIndex { get; private set; }
        public string? LastError { get; private set; }
        public float Level => _level;
        public bool HasAudio => DateTime.UtcNow - _lastAudio < TimeSpan.FromSeconds(3);
        public long AudioSeconds => _audioBytes / (48000L * 4);
        /// <summary>One line for the UI: what the receiver sees (service, codec, mode, SNR, text).</summary>
        public string NativeInfo { get; private set; } = "";
        /// <summary>Language, country, transmitter clock, services and data applications from the SDC (empty until it is decoded).</summary>
        public string NativeDetails => _pipeline?.ServiceDetails ?? "";
        /// <summary>The Journaline text service received so far (null while the receiver is not running).</summary>
        public DrmJournalineService? Journaline => _pipeline?.Journaline;
        public DrmEpgService? Epg => _pipeline?.Epg;
        /// <summary>Audio services of the received multiplex (empty until the SDC is decoded).</summary>
        public IReadOnlyList<DrmServiceEntry> Services => _pipeline?.Services ?? Array.Empty<DrmServiceEntry>();
        /// <summary>Short id of the service to play (-1 = the first); kept across receiver restarts.</summary>
        public int SelectedService { get => _selectedService; set { _selectedService = value; if (_pipeline != null) _pipeline.SelectedService = value; NativeInfo = Describe(); StatusChanged?.Invoke(); } }
        private int _selectedService = -1;
        public int ActiveServiceId => _pipeline?.ActiveService?.ShortId ?? -1;
        public bool NativeLocked => _native?.Locked == true;
        public double NativeSnrDb => _native?.SnrDb ?? 0;

        public async Task StartAsync(int deviceIndex)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Il ricevitore DRM è già in esecuzione.", "The DRM receiver is already running."));
            DeviceIndex = deviceIndex; LastError = null; _audioBytes = 0; _lastAudio = DateTime.MinValue; NativeInfo = "";
            var s = SettingsStore.Load();
            var client = await RtlTcp.ConnectAsync(deviceIndex);
            _client = client;

            _native = new DrmReceiver(NativeRate); _pipeline = new DrmAudioPipeline(_native) { SelectedService = _selectedService };
            _pipeline.AudioReady += (b, r) => { _audioBytes += b.Length; _lastAudio = DateTime.UtcNow; AudioReady?.Invoke(b, r); };
            _pipeline.UnsupportedCoding += c =>
            {
                LastError = c >= 100 ? Loc.T("Questa trasmissione usa xHE-AAC stereo a due canali separati, non ancora supportato.", "This broadcast uses xHE-AAC with two separate channels, which is not supported yet.")
                                     : Loc.T("Codifica audio non supportata dal ricevitore DRM.", "Audio coding not supported by the DRM receiver.");
                StatusChanged?.Invoke();
            };
            _pipeline.ObjectReceived += o => SlideReceived?.Invoke(o.Body, o.Name);
            _native.Log += m => LogLine?.Invoke(m);
            _native.SdcDecoded += _ => { NativeInfo = Describe(); StatusChanged?.Invoke(); };
            _pipeline.TextChanged += t => { NativeInfo = Describe(); StatusChanged?.Invoke(); };

            _cts = new CancellationTokenSource();
            IsRunning = true;
            var token = _cts.Token;
            var queue = System.Threading.Channels.Channel.CreateBounded<System.Numerics.Complex[]>(new System.Threading.Channels.BoundedChannelOptions(200) { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest });
            _queue = queue;
            _ = Task.Run(() => ProcessAsync(queue.Reader, token));
            _ = Task.Run(() => FeedAsync(client, s, token));
            StatusChanged?.Invoke();
        }

        private string Describe()
        {
            var n = _native; var p = _pipeline; if (n == null || p == null || !n.Locked) return "";
            var label = string.IsNullOrEmpty(p.ServiceLabel) ? "" : p.ServiceLabel + " - ";
            return $"{label}{p.CodecName} (mode {n.Mode}, SNR {n.SnrDb:0} dB){(string.IsNullOrEmpty(p.Text) ? "" : " - " + p.Text)}";
        }

        private async Task ProcessAsync(System.Threading.Channels.ChannelReader<System.Numerics.Complex[]> reader, CancellationToken token)
        {
            try { await foreach (var block in reader.ReadAllAsync(token)) _native?.Push(block); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { LogLine?.Invoke("DRM: " + ex.Message); }
        }

        public void Stop()
        {
            _cts?.Cancel();
            IsRunning = false;
            var client = _client; _client = null;
            try { client?.Dispose(); } catch { }
            StatusChanged?.Invoke();
        }

        private async Task FeedAsync(TcpClient client, DrmSettings s, CancellationToken token)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var tune = (long)Math.Round(s.FrequencyKHz * 1000 - TuneOffsetHz);
                    RtlTcp.Send(stream, RtlTcp.CmdSampleRate, HubRate);
                    RtlTcp.Send(stream, RtlTcp.CmdGainMode, s.GainAuto ? 0 : 1);
                    if (!s.GainAuto) RtlTcp.Send(stream, RtlTcp.CmdGain, s.GainTenthsDb);
                    RtlTcp.Send(stream, RtlTcp.CmdAgcMode, s.RtlAgc ? 1 : 0);
                    RtlTcp.Send(stream, RtlTcp.CmdDirectSampling, s.DirectSamplingMode);
                    RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, s.PpmError);
                    RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, tune);

                    // 240 kS/s -> /5 -> 48 kS/s complex, the DRM carrier (100 kHz above the tuned centre) moved to 0 Hz; DRM is up to 10 kHz wide
                    var down = new ChannelDownconverter(HubRate, TuneOffsetHz, boxcar: 5, firDecimation: 1, cutoffHz: 6000, taps: 63);
                    const int frames = 12000;
                    var buffer = new byte[frames * 2];
                    var re = new float[frames / 5 + 4]; var im = new float[re.Length];
                    while (!token.IsCancellationRequested)
                    {
                        await RtlTcp.ReadExactAsync(stream, buffer, token);
                        var n = down.Process(buffer, frames, re, im);
                        float peak = 0; var block = new System.Numerics.Complex[n]; var flip = s.FlipSpectrum;
                        for (var i = 0; i < n; i++)
                        {
                            block[i] = new System.Numerics.Complex(re[i], flip ? -im[i] : im[i]);
                            var m = Math.Max(Math.Abs(re[i]), Math.Abs(im[i])); if (m > peak) peak = m;
                        }
                        _level = Math.Min(peak * 4, 1f);
                        _queue?.Writer.TryWrite(block);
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

        public void Dispose() => Stop();
    }
}
