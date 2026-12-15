using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Acars;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Vdl
{
    public class VdlSettings
    {
        public int DeviceIndex { get; set; }

        /// <summary>"eu" or "custom".</summary>
        public string Region { get; set; } = "eu";

        /// <summary>For "custom": VDL2 channels in MHz separated by spaces or semicolons (within about 1.2 MHz of each other).</summary>
        public string CustomFrequenciesMHz { get; set; } = "136.975";

        public bool GainAuto { get; set; } = true;
        public int GainTenthsDb { get; set; } = 400;
        public bool RtlAgc { get; set; }
        public int PpmError { get; set; }
    }

    public class VdlSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "vdl2_settings.json");
        private readonly object _lock = new();
        private VdlSettings? _cached;

        public VdlSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try { if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<VdlSettings>(File.ReadAllText(_path)); }
                catch { /* corrupt file - defaults */ }
                if (_cached == null)
                {
                    var d = DongleDefaults.FromSpectrum();
                    _cached = new VdlSettings { PpmError = d.PpmError, GainAuto = d.GainAuto, GainTenthsDb = d.GainTenthsDb };
                }
                return _cached;
            }
        }

        public void Save(VdlSettings s)
        {
            lock (_lock)
            {
                _cached = s;
                try { File.WriteAllText(_path, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true })); } catch { }
            }
        }
    }

    public enum VdlKind { Acars, Cpdlc, AdsC, DataLink, Acknowledge, Link, Other }

    /// <summary>One VDL Mode 2 frame as decoded by dumpvdl2.</summary>
    public sealed class VdlMessage
    {
        public DateTime Time { get; init; }
        public double FrequencyMHz { get; init; }
        public double? SignalDbfs { get; init; }
        public double? NoiseDbfs { get; init; }
        public string SourceAddress { get; init; } = "";
        public string SourceType { get; init; } = "";
        public string SourceStatus { get; init; } = "";
        public string DestinationAddress { get; init; } = "";
        public string DestinationType { get; init; } = "";
        public string FrameType { get; init; } = "";
        public string Command { get; init; } = "";
        public VdlKind Kind { get; init; }
        /// <summary>The ACARS block carried by the frame, when it carries one.</summary>
        public AcarsMessage? Acars { get; init; }
        /// <summary>The whole decoded frame (dumpvdl2's JSON), for the detail view.</summary>
        public JsonElement Frame { get; init; }

        public bool FromAircraft => SourceType.Contains("Aircraft", StringComparison.OrdinalIgnoreCase) || SourceStatus.Length > 0;
        public double? SnrDb => SignalDbfs.HasValue && NoiseDbfs.HasValue ? SignalDbfs - NoiseDbfs : null;
    }

    /// <summary>
    /// VDL Mode 2 receiver (the digital aircraft data link, D8PSK at 10.5 kbaud on 136.xxx MHz): native demodulation, Reed-Solomon and AVLC
    /// (Services/Vdl/Native); ACARS blocks are read, CPDLC / ADS-C / X.25 frames are reported with their octets only.
    /// </summary>
    public class VdlEngine : IDisposable
    {
        public static readonly double[] EuropeMHz = { 136.725, 136.775, 136.825, 136.875, 136.975 };

        private TcpClient? _client;
        private CancellationTokenSource? _cts;
        private long _messages;

        /// <summary>Tests only: supplies the IQ connection (an rtl_tcp stand-in) instead of a real dongle.</summary>
        public static Func<int, Task<TcpClient>>? ConnectorForTests { get; set; }

        public VdlSettingsStore SettingsStore { get; } = new();

        public event Action<VdlMessage>? MessageDecoded;
        public event Action? StatusChanged;

        public static bool IsAvailable => true;
        public bool IsRunning { get; private set; }
        public int DeviceIndex { get; private set; }
        public string? LastError { get; private set; }
        public long MessagesDecoded => Interlocked.Read(ref _messages);
        public IReadOnlyList<double> ChannelsMHz { get; private set; } = Array.Empty<double>();

        public static IReadOnlyList<double> ChannelsFor(VdlSettings s)
        {
            if (s.Region == "custom")
            {
                var list = (s.CustomFrequenciesMHz ?? "").Split(new[] { ' ', ';', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(t => double.TryParse(t.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN)
                    .Where(v => !double.IsNaN(v) && v >= 118 && v <= 137).Distinct().OrderBy(v => v).ToList();
                return list.Count > 0 ? list : EuropeMHz;
            }
            return EuropeMHz;
        }

        // the sample rate is a multiple of 105 kS/s (10 or 20 of them here), so that every channel comes down to exactly 4 samples per symbol
        public static (int Oversample, long CenterHz) PlanFor(IReadOnlyList<double> channelsMHz)
        {
            var span = channelsMHz.Max() - channelsMHz.Min();
            var oversample = span <= 0.55 ? 10 : span <= 1.3 ? 20 : 0;
            if (oversample == 0) throw new InvalidOperationException(Loc.T("I canali VDL2 scelti sono troppo distanti per una sola chiavetta (al massimo circa 1,3 MHz).", "The chosen VDL2 channels are too far apart for a single dongle (at most about 1.3 MHz)."));
            return (oversample, (long)Math.Round((channelsMHz.Min() + channelsMHz.Max()) / 2 * 1e6));
        }

        public async Task StartAsync(int deviceIndex)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Il modulo VDL2 è già in esecuzione.", "The VDL2 module is already running."));
            var s = SettingsStore.Load();
            var channels = ChannelsFor(s);
            var (oversample, center) = PlanFor(channels);
            var sampleRate = 105_000 * oversample;
            DeviceIndex = deviceIndex;
            LastError = null;
            _messages = 0;
            ChannelsMHz = channels;
            _recent.Clear();

            // one chain per channel: shift to baseband, filter, bring to 4 samples per symbol; two receivers (with and without the matched filter) because
            // the better one depends on how much shaping the radio front end already applied
            _chains.Clear();
            foreach (var mhz in channels)
            {
                var offset = (mhz * 1e6) - center;
                var down = new Dsp.ChannelDownconverter(sampleRate, offset, boxcar: sampleRate / 42000, firDecimation: 1, cutoffHz: 9000, taps: 63);
                var chain = new Chain { Mhz = mhz, Down = down, Re = new float[32768 / (sampleRate / 42000) + 8], Im = new float[32768 / (sampleRate / 42000) + 8] };
                chain.Rx = new[] { new Native.VdlReceiver(42000, 0.6, true), new Native.VdlReceiver(42000, 0.6, false) };
                foreach (var rx in chain.Rx) { var c = chain; rx.BurstReceived += b => OnBurst(c, b); }
                _chains.Add(chain);
            }

            var client = ConnectorForTests != null ? await ConnectorForTests(deviceIndex) : await RtlTcp.ConnectAsync(deviceIndex);
            _client = client;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            IsRunning = true;
            AppLog.Write("VDL2", $"avvio: dongle #{deviceIndex}, centro {center / 1e6:0.####} MHz, {sampleRate / 1e6:0.###} MS/s, canali {string.Join(" ", channels.Select(c => c.ToString("0.000", CultureInfo.InvariantCulture)))}, guadagno {(s.GainAuto ? "auto" : (s.GainTenthsDb / 10.0).ToString("0.#", CultureInfo.InvariantCulture) + " dB")}");
            _ = Task.Run(() => PumpIqAsync(client, sampleRate, center, s, token));
            StatusChanged?.Invoke();
        }

        public void Stop()
        {
            _cts?.Cancel();
            IsRunning = false;
            var client = _client; _client = null;
            try { client?.Dispose(); } catch { }
            StatusChanged?.Invoke();
        }

        private sealed class Chain
        {
            public double Mhz; public Dsp.ChannelDownconverter Down = null!; public float[] Re = null!, Im = null!; public Native.VdlReceiver[] Rx = null!;
        }

        private long _bytesRead, _nextStat, _bursts, _badFrames;
        private readonly List<Chain> _chains = new();
        private readonly Dictionary<string, DateTime> _recent = new();

        private async Task PumpIqAsync(TcpClient client, int sampleRate, long center, VdlSettings s, CancellationToken token)
        {
            try
            {
                var stream = client.GetStream();
                RtlTcp.Send(stream, RtlTcp.CmdSampleRate, sampleRate);
                RtlTcp.Send(stream, RtlTcp.CmdGainMode, s.GainAuto ? 0 : 1);
                if (!s.GainAuto) RtlTcp.Send(stream, RtlTcp.CmdGain, s.GainTenthsDb);
                RtlTcp.Send(stream, RtlTcp.CmdAgcMode, s.RtlAgc ? 1 : 0);
                RtlTcp.Send(stream, RtlTcp.CmdDirectSampling, 0);
                RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, s.PpmError);
                RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, center);

                var buffer = new byte[65536];
                var frames = buffer.Length / 2;
                var chains = _chains.ToArray();
                while (!token.IsCancellationRequested)
                {
                    await RtlTcp.ReadExactAsync(stream, buffer, token);
                    _bytesRead += buffer.Length;
                    if (Environment.TickCount64 >= _nextStat) { _nextStat = Environment.TickCount64 + 30_000; AppLog.Write("VDL2", $"stato: {_bytesRead / 2 / 1e6:0.0} M campioni letti, burst {Interlocked.Read(ref _bursts)}, frame con CRC buono {Interlocked.Read(ref _messages)}, frame con CRC errato {Interlocked.Read(ref _badFrames)}"); }
                    Parallel.ForEach(chains, ch =>
                    {
                        var n = ch.Down.Process(buffer, frames, ch.Re, ch.Im);
                        foreach (var rx in ch.Rx) rx.Process(ch.Re.AsSpan(0, n), ch.Im.AsSpan(0, n));
                    });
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

        private void OnBurst(Chain ch, Native.VdlBurst b)
        {
            Interlocked.Increment(ref _bursts);
            foreach (var f in b.Frames)
            {
                if (!f.CrcOk) { Interlocked.Increment(ref _badFrames); continue; }
                // the same burst may be read by both receivers
                var key = ch.Mhz.ToString("0.000", CultureInfo.InvariantCulture) + Convert.ToHexString(f.Octets);
                lock (_recent)
                {
                    var now = DateTime.Now;
                    if (_recent.TryGetValue(key, out var at) && now - at < TimeSpan.FromSeconds(2)) continue;
                    _recent[key] = now;
                    if (_recent.Count > 200) foreach (var k in _recent.Where(kv => now - kv.Value > TimeSpan.FromSeconds(10)).Select(kv => kv.Key).ToList()) _recent.Remove(k);
                }
                var msg = Native.VdlAvlc.Parse(f.Octets, DateTime.Now, ch.Mhz);
                if (msg == null) continue;
                Interlocked.Increment(ref _messages);
                MessageDecoded?.Invoke(msg);
            }
        }

        public void InjectLine(string json) { if (Parse(json) is { } m) MessageDecoded?.Invoke(m); }

        /// <summary>One line of dumpvdl2's JSON output -> message (null for anything else).</summary>
        public static VdlMessage? Parse(string line)
        {
            if (string.IsNullOrWhiteSpace(line) || line[0] != '{') return null;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); } catch (JsonException) { return null; }
            using (doc)
            {
                if (!doc.RootElement.TryGetProperty("vdl2", out var v) || !v.TryGetProperty("avlc", out var avlc)) return null;
                string Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : "";
                double? Num(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var x) && x.TryGetDouble(out var d) ? d : null;

                var time = DateTime.Now;
                if (v.TryGetProperty("t", out var t) && t.TryGetProperty("sec", out var sec) && sec.TryGetInt64(out var secs))
                    time = DateTimeOffset.FromUnixTimeSeconds(secs).LocalDateTime;

                avlc.TryGetProperty("src", out var src);
                avlc.TryGetProperty("dst", out var dst);
                var raw = avlc.GetRawText();
                var frameType = Str(avlc, "frame_type");
                var kind = VdlKind.Other;
                AcarsMessage? acars = null;

                if (avlc.TryGetProperty("acars", out var ac) && ac.ValueKind == JsonValueKind.Object)
                {
                    kind = VdlKind.Acars;
                    var blk = Str(ac, "blk_id");
                    var msgNo = Str(ac, "msg_num") + Str(ac, "msg_num_seq");
                    acars = new AcarsMessage
                    {
                        Time = time,
                        FrequencyMHz = (Num(v, "freq") ?? 0) / 1e6,
                        Mode = Str(ac, "mode").FirstOrDefault(),
                        Registration = Str(ac, "reg").TrimStart('.'),
                        Ack = Str(ac, "ack").FirstOrDefault(),
                        Label = Str(ac, "label"),
                        BlockId = blk.FirstOrDefault(),
                        Text = Str(ac, "msg_text"),
                        MessageNumber = msgNo.Length > 0 ? msgNo : null,
                        FlightId = Str(ac, "flight") is { Length: > 0 } f ? f : null,
                        EndOfMessage = !(ac.TryGetProperty("more", out var more) && more.ValueKind == JsonValueKind.True),
                    };
                }
                else if (raw.Contains("\"cpdlc\"", StringComparison.Ordinal)) kind = VdlKind.Cpdlc;
                else if (raw.Contains("\"adsc\"", StringComparison.Ordinal)) kind = VdlKind.AdsC;
                else if (avlc.TryGetProperty("x25", out _)) kind = VdlKind.DataLink;
                else if (frameType == "S") kind = VdlKind.Acknowledge;
                else if (frameType == "U") kind = VdlKind.Link;

                return new VdlMessage
                {
                    Time = time,
                    FrequencyMHz = (Num(v, "freq") ?? 0) / 1e6,
                    SignalDbfs = Num(v, "sig_level"),
                    NoiseDbfs = Num(v, "noise_level"),
                    SourceAddress = Str(src, "addr"),
                    SourceType = Str(src, "type"),
                    SourceStatus = Str(src, "status"),
                    DestinationAddress = Str(dst, "addr"),
                    DestinationType = Str(dst, "type"),
                    FrameType = frameType,
                    Command = Str(avlc, "cmd"),
                    Kind = kind,
                    Acars = acars,
                    Frame = avlc.Clone(),
                };
            }
        }

        public void Dispose() => Stop();
    }
}
