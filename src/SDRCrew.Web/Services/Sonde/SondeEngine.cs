using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Dsp;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Sonde
{
    public class SondeSettings
    {
        /// <summary>Sonde frequency in MHz (the band is 400.15-406).</summary>
        public double FrequencyMHz { get; set; } = 403.0;
        public int DeviceIndex { get; set; }
        public bool GainAuto { get; set; }
        public int GainTenthsDb { get; set; } = 400;
        public bool RtlAgc { get; set; }
        public int PpmError { get; set; }
        /// <summary>Look for sondes by itself over the whole 400.15-406 MHz band instead of listening on FrequencyMHz.</summary>
        public bool AutoScan { get; set; }
        /// <summary>Ask sondehub.org for the sondes in flight near the receiver (sends the position, rounded to ~10 km).</summary>
        public bool UseSondeHub { get; set; }
        /// <summary>Warn when a sonde is coming down within 150 km of the receiver.</summary>
        public bool DescentAlert { get; set; } = true;
        /// <summary>Keep the demodulated signal (96 kS/s IQ) of every sonde that answered, to decode it again later ("Open recording").</summary>
        public bool SaveRaw { get; set; }
        /// <summary>Send the packets this receiver decodes to SondeHub (needs a callsign).</summary>
        public bool UploadToSondeHub { get; set; }
        public string? UploadCallsign { get; set; }
        public string? UploadAntenna { get; set; }
        /// <summary>Point an antenna rotator (hamlib rotctld) at the followed sonde.</summary>
        public bool RotatorEnabled { get; set; }
        public string RotatorHost { get; set; } = "127.0.0.1";
        public int RotatorPort { get; set; } = 4533;
        /// <summary>Send the position of the followed sonde as NMEA (GPGGA, GPRMC) over UDP, like a GPS.</summary>
        public bool NmeaEnabled { get; set; }
        public string NmeaHost { get; set; } = "127.0.0.1";
        public int NmeaPort { get; set; } = 10110;
        /// <summary>The receiver's own position from a GPS: 0 = off (the locator of the ADS-B tab is used), 1 = serial port, 2 = NMEA over UDP.</summary>
        public int GpsMode { get; set; }
        public string GpsPort { get; set; } = "COM3";
        public int GpsBaud { get; set; } = 9600;
        public int GpsUdpPort { get; set; } = 10110;
        /// <summary>Start listening by itself around the launch times (00 and 12 UTC, half an hour before to two and a half hours after).</summary>
        public bool ScheduledListen { get; set; }
    }

    public class SondeSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "sonde_settings.json");
        private readonly object _lock = new();
        private SondeSettings? _cached;

        public SondeSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try { if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<SondeSettings>(File.ReadAllText(_path)); }
                catch { /* corrupt file - defaults */ }
                if (_cached == null)
                {
                    var d = DongleDefaults.FromSpectrum();
                    _cached = new SondeSettings { PpmError = d.PpmError };
                }
                return _cached;
            }
        }

        public void Save(SondeSettings s)
        {
            lock (_lock)
            {
                _cached = s;
                try { File.WriteAllText(_path, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true })); } catch { }
            }
        }
    }

    /// <summary>A carrier the band search found: frequency and how far it stands out of the noise.</summary>
    public sealed record SondeCarrier(long Hz, double SnrDb);

    /// <summary>One position report of a weather balloon's radiosonde.</summary>
    public sealed class SondeFrame
    {
        public string Type { get; init; } = "";
        public string Id { get; init; } = "";
        public int Frame { get; init; }
        public DateTime TimeUtc { get; init; }
        public double? Latitude { get; init; }
        public double? Longitude { get; init; }
        public double? AltitudeM { get; init; }
        /// <summary>Horizontal speed, m/s.</summary>
        public double? VelH { get; init; }
        public double? Heading { get; init; }
        /// <summary>Vertical speed, m/s (negative while falling).</summary>
        public double? VelV { get; init; }
        public int? Sats { get; init; }
        public double? Battery { get; init; }
        public double? TempC { get; init; }
        public double? Humidity { get; init; }
        public double? PressureHpa { get; init; }
        /// <summary>RS41: seconds left on the burst-kill timer (the sonde cuts the balloon free by itself); null when not armed or not reported.</summary>
        public int? BurstKillSeconds { get; init; }
        public double FrequencyMHz { get; init; }
        public bool HasPosition => Latitude.HasValue && Longitude.HasValue && !(Latitude == 0 && Longitude == 0);
    }

    /// <summary>
    /// Weather-balloon radiosondes (RS41, DFM-06/09, M10/M20, iMet-4, LMS6, Meisei, GTH3) on 400-406 MHz. The dongle (shared through the hub)
    /// is tuned 100 kHz away from the sonde, the channel is brought to 96 kS/s IQ, FM demodulated once and the same stream feeds every native receiver (all of them are in Services/Sonde/Native): whichever type of sonde is in the air answers.
    /// </summary>
    public class SondeEngine : IDisposable
    {
        private const int SampleRate = 1_152_000;
        private const double TuneOffsetHz = 100_000;

        /// <summary>External decoder programs: none left, every sonde type is decoded by native code.</summary>
        private static readonly (string Exe, string Args)[] Decoders = Array.Empty<(string, string)>();

        private TcpClient? _client;
        private readonly List<Process> _processes = new();
        private CancellationTokenSource? _cts;
        private long _frames;
        private volatile float _level;
        private double _currentMHz;
        private long _lastFrameTicks;
        private readonly List<(long Hz, DateTime Until)> _ignored = new();
        private FileStream? _raw; private string? _rawPath; private long _rawFramesAtOpen;
        private bool _playback;
        // RS41 is decoded here (Services/Sonde/Native); the IQ the other decoders get is read by this receiver as well
        private SDRCrew.Web.Services.Sonde.Native.Rs41Receiver? _rs41; private SDRCrew.Web.Services.Sonde.Native.FmDiscriminator? _fm;
        private float[] _fmIn = new float[0], _fmOut = new float[0], _fmIm = new float[0];
        private SDRCrew.Web.Services.Sonde.Native.Dfm09Receiver? _dfm;
        private SDRCrew.Web.Services.Sonde.Native.M10Receiver? _m10;
        private SDRCrew.Web.Services.Sonde.Native.Imet54Receiver? _imet;
        private SDRCrew.Web.Services.Sonde.Native.Lms6Receiver? _lms;
        private SDRCrew.Web.Services.Sonde.Native.MeiseiReceiver? _meisei;
        private SDRCrew.Web.Services.Sonde.Native.GthReceiver? _gth;

        public SondeEngine()
        {
            Uploader = new SondeHubUploader(SettingsStore);
            Outputs = new SondeOutputs(SettingsStore);
        }

        public SondeHubUploader Uploader { get; }
        public SondeOutputs Outputs { get; }
        public static string RawDir => Path.Combine(Rtl433SettingsStore.AppDataDir, "sonde", "raw");
        /// <summary>True while an old recording is being decoded again (nothing is received, nothing is sent to SondeHub).</summary>
        public bool IsPlayback => _playback;

        public SondeSettingsStore SettingsStore { get; } = new();

        public event Action<SondeFrame>? FrameDecoded;
        public event Action? StatusChanged;

        public static string DecoderDir => Path.Combine(AppContext.BaseDirectory, "radiosonde");
        /// <summary>The RS41 decoder is native, so the module is always available; the other sonde types still use their programs when these are installed.</summary>
        public static bool IsAvailable => true;
        public bool IsRunning { get; private set; }
        public int DeviceIndex { get; private set; }
        public string? LastError { get; private set; }
        public long FrameCount => Interlocked.Read(ref _frames);
        public float AudioLevel => _level;
        /// <summary>What the scan is doing now (empty when listening on a fixed frequency).</summary>
        public string ScanText { get; private set; } = "";
        /// <summary>Frequency (MHz) the receiver is on now: the fixed one, or the sonde the scan locked onto / is trying.</summary>
        public double CurrentMHz => _currentMHz;

        public async Task StartAsync(int deviceIndex)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Il modulo radiosonde è già in esecuzione.", "The radiosonde module is already running."));
            if (!IsAvailable) throw new FileNotFoundException(Loc.T("Decoder delle radiosonde non trovati (installazione danneggiata? prova a reinstallare SDRCrew).", "Radiosonde decoders not found (damaged installation? Try reinstalling SDRCrew)."), DecoderDir);
            DeviceIndex = deviceIndex; LastError = null; _frames = 0;
            var s = SettingsStore.Load();
            var client = await RtlTcp.ConnectAsync(deviceIndex);
            _client = client;

            LaunchDecoders();

            _cts = new CancellationTokenSource();
            IsRunning = true;
            _currentMHz = s.FrequencyMHz; ScanText = ""; _ignored.Clear();
            if (s.AutoScan) _ = Task.Run(() => ScanLoopAsync(client, s, _cts.Token));
            else _ = Task.Run(() => ReadLoopAsync(client, s, _cts.Token));
            StatusChanged?.Invoke();
        }

        private void LaunchDecoders()
        {
            _fm = new SDRCrew.Web.Services.Sonde.Native.FmDiscriminator();
            var rx = new SDRCrew.Web.Services.Sonde.Native.Rs41Receiver(96000);
            rx.FrameReceived += OnRs41Frame; _rs41 = rx;
            var dfm = new SDRCrew.Web.Services.Sonde.Native.Dfm09Receiver(96000);
            dfm.FrameReceived += OnDfmFrame; _dfm = dfm;
            var m10 = new SDRCrew.Web.Services.Sonde.Native.M10Receiver(96000);
            m10.FrameReceived += OnM10Frame; _m10 = m10;
            var imet = new SDRCrew.Web.Services.Sonde.Native.Imet54Receiver(96000);
            imet.FrameReceived += OnImetFrame; _imet = imet;
            var lms = new SDRCrew.Web.Services.Sonde.Native.Lms6Receiver(96000);
            lms.FrameReceived += OnLmsFrame; _lms = lms;
            var meisei = new SDRCrew.Web.Services.Sonde.Native.MeiseiReceiver(96000);
            meisei.FrameReceived += OnMeiseiFrame; _meisei = meisei;
            var gth = new SDRCrew.Web.Services.Sonde.Native.GthReceiver(96000);
            gth.FrameReceived += OnGthFrame; _gth = gth;
            var started = new List<Process>();
            foreach (var (exe, args) in Decoders)
            {
                var path = PlatformPaths.ToolIn(DecoderDir, exe);
                if (!File.Exists(path)) continue;
                var psi = new ProcessStartInfo
                {
                    FileName = path, Arguments = args, WorkingDirectory = DecoderDir,
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                };
                try
                {
                    var p = ExternalTool.Start(psi);
                    if (p == null) continue;
                    p.ErrorDataReceived += (_, __) => { };
                    p.BeginErrorReadLine();
                    started.Add(p);
                    _ = Task.Run(() => ReadOutputAsync(p));
                }
                catch { /* a decoder that cannot start only costs its own sonde type */ }
            }
            lock (_processes) { _processes.Clear(); _processes.AddRange(started); }
        }

        /// <summary>Decodes a recording made with "Save the raw signal" again, as if it were arriving now.</summary>
        public Task StartFromFileAsync(string path)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Il modulo radiosonde è già in esecuzione.", "The radiosonde module is already running."));
            if (!IsAvailable) throw new FileNotFoundException(Loc.T("Decoder delle radiosonde non trovati.", "Radiosonde decoders not found."), DecoderDir);
            LastError = null; _frames = 0; DeviceIndex = -1; _playback = true;
            var m = Regex.Match(Path.GetFileName(path), @"(\d{3}\.\d+)MHz", RegexOptions.IgnoreCase);
            _currentMHz = m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var mhz) ? mhz : 403.0;
            LaunchDecoders();
            _cts = new CancellationTokenSource();
            IsRunning = true; ScanText = Loc.T("Rielaboro la registrazione: ", "Decoding the recording: ") + Path.GetFileName(path);
            var token = _cts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var fs = File.OpenRead(path);
                    var buf = new byte[96000 * 4 / 4];                                 // a quarter of a second of 16-bit IQ
                    int n;
                    while ((n = await fs.ReadAsync(buf.AsMemory(), token)) > 0) SinkToDecoders(buf, n);
                    await Task.Delay(3000, token);                                      // let the decoders finish what they have
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { LastError = ex.Message; }
                finally { IsRunning = false; _playback = false; ScanText = ""; KillDecoders(); StatusChanged?.Invoke(); }
            });
            StatusChanged?.Invoke();
            return Task.CompletedTask;
        }

        /// <summary>Starts the file of the raw signal for what is being received now (when "Save the raw signal" is on).</summary>
        private void OpenRaw(double mhz)
        {
            CloseRaw(true);
            if (!SettingsStore.Load().SaveRaw || _playback) return;
            try
            {
                Directory.CreateDirectory(RawDir);
                _rawPath = Path.Combine(RawDir, $"sonde_{DateTime.Now:yyyyMMdd_HHmmss}_{mhz.ToString("0.000", CultureInfo.InvariantCulture)}MHz.iq16");
                _raw = new FileStream(_rawPath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
                _rawFramesAtOpen = Interlocked.Read(ref _frames);
            }
            catch { _raw = null; _rawPath = null; }
        }

        /// <summary>Closes the raw file; one in which nothing was decoded (a carrier that was not a sonde) is deleted.</summary>
        private void CloseRaw(bool keepIfDecoded)
        {
            var fs = _raw; var path = _rawPath; _raw = null; _rawPath = null;
            if (fs == null) return;
            try { fs.Dispose(); if (path != null && (!keepIfDecoded || Interlocked.Read(ref _frames) == _rawFramesAtOpen)) File.Delete(path); } catch { }
        }

        public void Stop()
        {
            CloseRaw(true);
            _cts?.Cancel();
            IsRunning = false;
            var client = _client; _client = null;
            try { client?.Dispose(); } catch { }
            KillDecoders();
            StatusChanged?.Invoke();
        }

        private void KillDecoders()
        {
            lock (_processes)
            {
                foreach (var p in _processes) { try { if (!p.HasExited) p.Kill(true); } catch { } try { p.Dispose(); } catch { } }
                _processes.Clear();
            }
        }

        private async Task ReadLoopAsync(TcpClient client, SondeSettings s, CancellationToken token)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    OpenRaw(s.FrequencyMHz);
                    var tune = (long)Math.Round(s.FrequencyMHz * 1e6 - TuneOffsetHz);
                    RtlTcp.Send(stream, RtlTcp.CmdSampleRate, SampleRate);
                    RtlTcp.Send(stream, RtlTcp.CmdGainMode, s.GainAuto ? 0 : 1);
                    if (!s.GainAuto) RtlTcp.Send(stream, RtlTcp.CmdGain, s.GainTenthsDb);
                    RtlTcp.Send(stream, RtlTcp.CmdAgcMode, s.RtlAgc ? 1 : 0);
                    RtlTcp.Send(stream, RtlTcp.CmdDirectSampling, 0);
                    RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, s.PpmError);
                    RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, tune);

                    // 1,152,000 -> /6 -> 192,000 -> /2 -> 96,000 S/s, the channel 100 kHz above the centre moved to 0 Hz
                    var down = new ChannelDownconverter(SampleRate, TuneOffsetHz, boxcar: 6, firDecimation: 2, cutoffHz: 30_000, taps: 63);
                    const int frames = 16464;                     // a multiple of 12
                    var buffer = new byte[frames * 2];
                    var re = new float[frames / 12 + 4]; var im = new float[re.Length];
                    var outBytes = new byte[re.Length * 4];
                    while (!token.IsCancellationRequested)
                    {
                        await RtlTcp.ReadExactAsync(stream, buffer, token);
                        FeedDecoders(down, buffer, frames, re, im, outBytes);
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
                CloseRaw(true);
                KillDecoders();
                StatusChanged?.Invoke();
            }
        }

        // one block of IQ from the dongle -> the channel -> every decoder
        private void FeedDecoders(ChannelDownconverter down, byte[] buffer, int frames, float[] re, float[] im, byte[] outBytes)
        {
            var n = down.Process(buffer, frames, re, im);
            float peak = 0;
            for (var i = 0; i < n; i++)
            {
                var vi = (short)Math.Clamp(re[i] * 4096f, -32767f, 32767f); var vq = (short)Math.Clamp(im[i] * 4096f, -32767f, 32767f);
                outBytes[4 * i] = (byte)(vi & 0xFF); outBytes[4 * i + 1] = (byte)((vi >> 8) & 0xFF);
                outBytes[4 * i + 2] = (byte)(vq & 0xFF); outBytes[4 * i + 3] = (byte)((vq >> 8) & 0xFF);
                var m = Math.Max(Math.Abs(re[i]), Math.Abs(im[i])); if (m > peak) peak = m;
            }
            _level = Math.Min(peak * 4, 1f);
            if (_raw is { } rw) { try { rw.Write(outBytes, 0, n * 4); } catch { } }
            SinkToDecoders(outBytes, n * 4);
        }

        // the channel (96 kS/s, 16-bit I and Q) goes to every decoder
        private void OnRs41Frame(SDRCrew.Web.Services.Sonde.Native.Rs41Frame r)
        {
            if (r.Serial.Length == 0 || !r.StatusOk) return;
            var f = new SondeFrame
            {
                Type = "RS41", Id = r.Serial, Frame = r.FrameNumber, TimeUtc = r.TimeUtc ?? DateTime.UtcNow,
                Latitude = r.Latitude, Longitude = r.Longitude, AltitudeM = r.AltitudeM, VelH = r.SpeedHorizontal, Heading = r.Heading, VelV = r.SpeedVertical,
                Sats = r.Satellites, Battery = r.BatteryV, TempC = r.TemperatureC, Humidity = r.HumidityPercent, PressureHpa = r.PressureHpa, FrequencyMHz = _currentMHz,
            };
            Interlocked.Increment(ref _frames);
            Interlocked.Exchange(ref _lastFrameTicks, DateTime.UtcNow.Ticks);
            FrameDecoded?.Invoke(f);
            if (!_playback) Uploader.Enqueue(f);
        }

        private void OnM10Frame(SDRCrew.Web.Services.Sonde.Native.M10Frame r)
        {
            if (r.Serial.Length == 0 || !r.HasPosition) return;                  // a sonde that has no GPS fix yet tells nothing worth showing
            var f = new SondeFrame
            {
                Type = r.Model, Id = r.Serial, Frame = r.Sequence, TimeUtc = r.TimeUtc ?? DateTime.UtcNow,
                Latitude = r.Latitude, Longitude = r.Longitude, AltitudeM = r.AltitudeM, VelH = r.SpeedHorizontal, Heading = r.Heading, VelV = r.SpeedVertical,
                Sats = r.Satellites, Battery = r.BatteryV, TempC = r.TemperatureC, Humidity = r.HumidityPercent, FrequencyMHz = _currentMHz,
            };
            Interlocked.Increment(ref _frames);
            Interlocked.Exchange(ref _lastFrameTicks, DateTime.UtcNow.Ticks);
            FrameDecoded?.Invoke(f);
            if (!_playback) Uploader.Enqueue(f);
        }

        private void OnLmsFrame(SDRCrew.Web.Services.Sonde.Native.Lms6Frame r)
        {
            var f = new SondeFrame
            {
                Type = "LMS6", Id = r.Serial, Frame = r.Sequence, TimeUtc = r.TimeUtc,
                Latitude = r.Latitude, Longitude = r.Longitude, AltitudeM = r.AltitudeM, VelH = r.SpeedHorizontal, Heading = r.Heading, VelV = r.SpeedVertical, FrequencyMHz = _currentMHz,
            };
            Interlocked.Increment(ref _frames);
            Interlocked.Exchange(ref _lastFrameTicks, DateTime.UtcNow.Ticks);
            FrameDecoded?.Invoke(f);
            if (!_playback) Uploader.Enqueue(f);
        }

        private void OnMeiseiFrame(SDRCrew.Web.Services.Sonde.Native.MeiseiFrame r)
        {
            if (r.Serial.Length == 0) return;                          // the serial number arrives with calibration value 0, up to 32 s after the first frame: until then there is no stable identity
            var f = new SondeFrame
            {
                Type = r.Subtype, Id = r.Serial, Frame = r.Counter, TimeUtc = r.TimeUtc,
                Latitude = r.Latitude, Longitude = r.Longitude, AltitudeM = r.AltitudeM, VelH = r.SpeedMs, Heading = r.Heading, VelV = r.ClimbMs, TempC = r.TemperatureC, Humidity = r.HumidityPercent,
                FrequencyMHz = _currentMHz,
            };
            Interlocked.Increment(ref _frames);
            Interlocked.Exchange(ref _lastFrameTicks, DateTime.UtcNow.Ticks);
            FrameDecoded?.Invoke(f);
            if (!_playback) Uploader.Enqueue(f);
        }

        private void OnGthFrame(SDRCrew.Web.Services.Sonde.Native.GthFrame r)
        {
            var f = new SondeFrame
            {
                Type = "GTH3", Id = r.Serial, Frame = r.Sequence, TimeUtc = r.TimeUtc(DateTime.UtcNow),
                Latitude = r.Latitude, Longitude = r.Longitude, AltitudeM = r.AltitudeM, VelH = r.SpeedHorizontal, Heading = r.Heading, VelV = r.SpeedVertical,
                TempC = r.TemperatureC, Humidity = r.HumidityPercent, PressureHpa = r.PressureHpa, FrequencyMHz = _currentMHz,
            };
            Interlocked.Increment(ref _frames);
            Interlocked.Exchange(ref _lastFrameTicks, DateTime.UtcNow.Ticks);
            FrameDecoded?.Invoke(f);
            if (!_playback) Uploader.Enqueue(f);                                // not uploaded: SondeHub's name for this type is not confirmed
        }

        private void OnImetFrame(SDRCrew.Web.Services.Sonde.Native.Imet54Frame r)
        {
            var f = new SondeFrame
            {
                Type = r.Subtype, Id = r.Serial, Frame = r.Sequence, TimeUtc = r.TimeUtc,
                Latitude = r.Latitude, Longitude = r.Longitude, AltitudeM = r.AltitudeM, TempC = r.TemperatureC, Humidity = r.HumidityPercent, FrequencyMHz = _currentMHz,
            };
            Interlocked.Increment(ref _frames);
            Interlocked.Exchange(ref _lastFrameTicks, DateTime.UtcNow.Ticks);
            FrameDecoded?.Invoke(f);
            if (!_playback) Uploader.Enqueue(f);
        }

        private void OnDfmFrame(SDRCrew.Web.Services.Sonde.Native.DfmFrame r)
        {
            if (r.Serial.Length == 0 || !r.HasPosition) return;
            var f = new SondeFrame
            {
                Type = "DFM", Id = r.Serial, Frame = r.Sequence, TimeUtc = r.TimeUtc ?? DateTime.UtcNow,
                Latitude = r.Latitude, Longitude = r.Longitude, AltitudeM = r.AltitudeM, VelH = r.Speed, Heading = r.Heading, VelV = r.Climb, TempC = r.TemperatureC, FrequencyMHz = _currentMHz,
            };
            Interlocked.Increment(ref _frames);
            Interlocked.Exchange(ref _lastFrameTicks, DateTime.UtcNow.Ticks);
            FrameDecoded?.Invoke(f);
            if (!_playback) Uploader.Enqueue(f);
        }

        // 16 bit IQ (I, Q interleaved, little endian) at 96 kS/s -> FM demodulated -> RS41 receiver
        private void NativeRs41(byte[] bytes, int count)
        {
            var rx = _rs41; var fm = _fm; if (rx == null || fm == null) return;        // the same FM-demodulated stream feeds every native decoder
            var n = count / 4; if (n == 0) return;
            if (_fmIn.Length < n) { _fmIn = new float[n]; _fmIm = new float[n]; _fmOut = new float[n]; }
            for (var i = 0; i < n; i++) { _fmIn[i] = BitConverter.ToInt16(bytes, 4 * i) / 4096f; _fmIm[i] = BitConverter.ToInt16(bytes, 4 * i + 2) / 4096f; }
            fm.Process(_fmIn.AsSpan(0, n), _fmIm.AsSpan(0, n), _fmOut);
            rx.Process(_fmOut.AsSpan(0, n));
            _dfm?.Process(_fmOut.AsSpan(0, n));
            _m10?.Process(_fmOut.AsSpan(0, n));
            _imet?.Process(_fmOut.AsSpan(0, n));
            _lms?.Process(_fmOut.AsSpan(0, n));
            _meisei?.Process(_fmOut.AsSpan(0, n));
            _gth?.Process(_fmIn.AsSpan(0, n), _fmIm.AsSpan(0, n));          // takes the IQ: it has its own, narrower channel
        }

        private void SinkToDecoders(byte[] bytes, int count)
        {
            try { NativeRs41(bytes, count); } catch { /* a bad chunk must not stop the other decoders */ }
            lock (_processes)
            {
                foreach (var p in _processes)
                {
                    try { if (!p.HasExited) { var sink = p.StandardInput.BaseStream; sink.Write(bytes, 0, count); sink.Flush(); } } catch { }
                }
            }
        }

        // ------------------------------------------------------------------ automatic search of the band

        public const double BandLowMHz = 400.15, BandHighMHz = 406.0;
        private const int ScanFft = 2048;
        private const double WindowStepHz = 800_000, UsableHz = 430_000;
        private const int DecodeSeconds = 14, LockLostSeconds = 20;

        private void SetScan(string text) { ScanText = text; StatusChanged?.Invoke(); }

        private bool IsIgnored(long hz)
        {
            _ignored.RemoveAll(i => i.Until < DateTime.UtcNow);
            return _ignored.Any(i => Math.Abs(i.Hz - hz) < 10_000);
        }

        public event Action<IReadOnlyList<SondeCarrier>>? CandidatesFound;

        /// <summary>
        /// Looks for sondes over the whole band: the dongle hops over the 400.15-406 MHz window by window (about a second each), the
        /// carriers that stand out of the noise are tried one after the other with the decoders, and a sonde that answers is followed
        /// until it has been silent for 20 s. Whatever did not answer within 14 s is not tried again for 5 minutes.
        /// </summary>
        private async Task ScanLoopAsync(TcpClient client, SondeSettings s, CancellationToken token)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    RtlTcp.Send(stream, RtlTcp.CmdSampleRate, SampleRate);
                    RtlTcp.Send(stream, RtlTcp.CmdGainMode, s.GainAuto ? 0 : 1);
                    if (!s.GainAuto) RtlTcp.Send(stream, RtlTcp.CmdGain, s.GainTenthsDb);
                    RtlTcp.Send(stream, RtlTcp.CmdAgcMode, s.RtlAgc ? 1 : 0);
                    RtlTcp.Send(stream, RtlTcp.CmdDirectSampling, 0);
                    RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, s.PpmError);

                    var centers = new List<long>();
                    for (var c = (long)(BandLowMHz * 1e6) + (long)UsableHz; ; c += (long)WindowStepHz) { centers.Add(c); if (c + UsableHz >= BandHighMHz * 1e6) break; }

                    const int frames = 16464;
                    var buffer = new byte[frames * 2];
                    var re = new float[frames / 12 + 4]; var im = new float[re.Length];
                    var outBytes = new byte[re.Length * 4];
                    var window = new double[ScanFft];
                    for (var i = 0; i < ScanFft; i++) window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (ScanFft - 1));
                    var settle = new byte[SampleRate / 5 * 2];
                    var chunk = new byte[ScanFft * 2 * 32];

                    while (!token.IsCancellationRequested)
                    {
                        // 1. one sweep of the band
                        var found = new List<SondeCarrier>();
                        foreach (var c in centers)
                        {
                            token.ThrowIfCancellationRequested();
                            SetScan(Loc.T($"Ricerca… {c / 1e6:0.00} MHz", $"Searching… {c / 1e6:0.00} MHz"));
                            RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, c);
                            await RtlTcp.ReadExactAsync(stream, settle, token);              // the tuner settles: throw these samples away
                            var power = new double[ScanFft]; var buf = new System.Numerics.Complex[ScanFft];
                            for (var rep = 0; rep < 4; rep++)
                            {
                                await RtlTcp.ReadExactAsync(stream, chunk, token);
                                for (var b = 0; b < 32; b++)
                                {
                                    for (var i = 0; i < ScanFft; i++)
                                        buf[i] = new System.Numerics.Complex((chunk[(b * ScanFft + i) * 2] - 127.5) / 127.5 * window[i], (chunk[(b * ScanFft + i) * 2 + 1] - 127.5) / 127.5 * window[i]);
                                    Fft.Forward(buf);
                                    for (var i = 0; i < ScanFft; i++) power[i] += buf[i].Real * buf[i].Real + buf[i].Imaginary * buf[i].Imaginary;
                                }
                            }
                            found.AddRange(FindCarriers(power, SampleRate, c));
                        }
                        // the same sonde can be seen from two overlapping windows: keep the stronger
                        var cands = new List<SondeCarrier>();
                        foreach (var f in found.OrderByDescending(x => x.SnrDb))
                            if (!cands.Any(k => Math.Abs(k.Hz - f.Hz) < 8_000) && !IsIgnored(f.Hz)) cands.Add(f);
                        cands = cands.Take(8).ToList();
                        CandidatesFound?.Invoke(cands);

                        // 2. try the carriers, strongest first
                        foreach (var cand in cands)
                        {
                            token.ThrowIfCancellationRequested();
                            _currentMHz = Math.Round(cand.Hz / 1e6, 3);
                            OpenRaw(_currentMHz);
                            SetScan(Loc.T($"Provo {_currentMHz:0.000} MHz (segnale {cand.SnrDb:0} dB sopra il rumore)", $"Trying {_currentMHz:0.000} MHz (signal {cand.SnrDb:0} dB above the noise)"));
                            RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, cand.Hz - (long)TuneOffsetHz);
                            await RtlTcp.ReadExactAsync(stream, settle, token);
                            var down = new ChannelDownconverter(SampleRate, TuneOffsetHz, boxcar: 6, firDecimation: 2, cutoffHz: 30_000, taps: 63);
                            var since = DateTime.UtcNow; var start = Interlocked.Read(ref _lastFrameTicks);
                            var locked = false;
                            while (!token.IsCancellationRequested)
                            {
                                await RtlTcp.ReadExactAsync(stream, buffer, token);
                                FeedDecoders(down, buffer, frames, re, im, outBytes);
                                var last = Interlocked.Read(ref _lastFrameTicks);
                                if (!locked && last != start && last >= since.Ticks)
                                {
                                    locked = true;
                                    SetScan(Loc.T($"Agganciata una sonda su {_currentMHz:0.000} MHz", $"Locked on a sonde at {_currentMHz:0.000} MHz"));
                                }
                                if (!locked && (DateTime.UtcNow - since).TotalSeconds >= DecodeSeconds) break;
                                if (locked && (DateTime.UtcNow - new DateTime(last, DateTimeKind.Utc)).TotalSeconds >= LockLostSeconds) break;
                            }
                            CloseRaw(true);
                            _ignored.Add((cand.Hz, DateTime.UtcNow.AddMinutes(locked ? 0.75 : 5)));
                        }
                        if (cands.Count == 0) SetScan(Loc.T("Nessuna sonda trovata, ricomincio…", "No sonde found, starting again…"));
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
            catch (Exception ex) { LastError = ex.Message; }
            finally
            {
                IsRunning = false; ScanText = "";
                CloseRaw(true);
                KillDecoders();
                StatusChanged?.Invoke();
            }
        }

        /// <summary>
        /// Carriers of a sonde (FSK about 10 kHz wide) in one window: the power summed over 12 kHz stands out of the median by 8 dB and is the
        /// strongest within 12 kHz; the centre of the window (the dongle's own spike) and its edges are left out.
        /// </summary>
        public static List<SondeCarrier> FindCarriers(double[] power, int rateHz, long centerHz)
        {
            var res = new List<SondeCarrier>();
            var n = power.Length; var bw = rateHz / (double)n;
            var w = Math.Max(3, (int)Math.Round(12_000 / bw));
            // spectrum in "bins from the window centre" order (the FFT output is 0..+rate/2, then -rate/2..0)
            var p = new double[n];
            for (var i = 0; i < n; i++) p[(i + n / 2) % n] = power[i];
            var sum = new double[n];
            double run = 0;
            for (var i = 0; i < n; i++) { run += p[i]; if (i >= w) run -= p[i - w]; if (i >= w - 1) sum[i - w / 2] = run; }
            bool Usable(int i) { var d = Math.Abs((i + 0.5 - n / 2.0) * bw); return d >= 15_000 && d <= UsableHz; }
            var vals = new List<double>();
            for (var i = 0; i < n; i++) if (Usable(i) && sum[i] > 0) vals.Add(sum[i]);
            if (vals.Count < 20) return res;
            vals.Sort();
            var floor = vals[vals.Count / 2];
            for (var i = 0; i < n; i++)
            {
                if (!Usable(i) || sum[i] <= 0) continue;
                var snr = 10 * Math.Log10(sum[i] / floor);
                if (snr < 8) continue;
                var isMax = true;
                for (var j = Math.Max(0, i - w); j <= Math.Min(n - 1, i + w); j++) if (sum[j] > sum[i] || (sum[j] == sum[i] && j < i)) { isMax = false; break; }
                if (!isMax) continue;
                double sw = 0, sf = 0;
                for (var j = Math.Max(0, i - w / 2); j <= Math.Min(n - 1, i + w / 2); j++) { sw += p[j]; sf += p[j] * ((j + 0.5 - n / 2.0) * bw); }
                res.Add(new SondeCarrier(centerHz + (long)Math.Round(sf / sw), snr));
            }
            return res;
        }

        private async Task ReadOutputAsync(Process p)
        {
            try
            {
                string? line;
                while ((line = await p.StandardOutput.ReadLineAsync()) != null)
                {
                    var f = Parse(line, _currentMHz);
                    if (f == null) continue;
                    Interlocked.Increment(ref _frames);
                    Interlocked.Exchange(ref _lastFrameTicks, DateTime.UtcNow.Ticks);
                    FrameDecoded?.Invoke(f);
                    if (!_playback) Uploader.Enqueue(f);
                }
            }
            catch { /* the process ended */ }
        }

        public void InjectLine(string json, double frequencyMHz = 403.0) { if (Parse(json, frequencyMHz) is { } f) FrameDecoded?.Invoke(f); }

        /// <summary>One JSON line of a decoder (rs1729/RS) -> report (null for anything else).</summary>
        public static SondeFrame? Parse(string line, double frequencyMHz)
        {
            var i = line.IndexOf('{');
            if (i < 0) return null;
            try
            {
                using var doc = JsonDocument.Parse(line[i..]);
                var r = doc.RootElement;
                if (r.ValueKind != JsonValueKind.Object) return null;
                string Str(string n) => r.TryGetProperty(n, out var x) ? (x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.ToString()) : "";
                double? Num(string n) => r.TryGetProperty(n, out var x) && x.ValueKind == JsonValueKind.Number && x.TryGetDouble(out var d) ? d : null;
                var id = Str("id");
                if (id.Length == 0) return null;
                var type = Str("subtype") is { Length: > 0 } st ? st : Str("type");
                DateTime.TryParse(Str("datetime"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t);
                return new SondeFrame
                {
                    Type = type, Id = id, Frame = (int)(Num("frame") ?? 0), TimeUtc = t == default ? DateTime.UtcNow : t,
                    Latitude = Num("lat"), Longitude = Num("lon"), AltitudeM = Num("alt"),
                    VelH = Num("vel_h"), Heading = Num("heading"), VelV = Num("vel_v"),
                    Sats = Num("sats") is double s ? (int)s : null, Battery = Num("batt"), TempC = Num("temp"),
                    Humidity = Num("humidity"), PressureHpa = Num("pressure"),
                    BurstKillSeconds = Num("bt") is double bt && bt >= 0 && bt < 65535 ? (int)bt : null,
                    FrequencyMHz = frequencyMHz,
                };
            }
            catch (JsonException) { return null; }
        }

        public void Dispose() { Stop(); Uploader.Dispose(); Outputs.Dispose(); }
    }
}
