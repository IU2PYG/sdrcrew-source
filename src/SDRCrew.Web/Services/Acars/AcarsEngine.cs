using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Dsp;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Web.Services.Acars
{
    public class AcarsSettings
    {
        public int DeviceIndex { get; set; }

        /// <summary>"eu", "us" or "custom".</summary>
        public string Region { get; set; } = "eu";

        /// <summary>For "custom": frequencies in MHz separated by spaces or semicolons (they must fit in about 1.7 MHz).</summary>
        public string CustomFrequenciesMHz { get; set; } = "131.550";

        public bool GainAuto { get; set; } = true;
        public int GainTenthsDb { get; set; } = 400;
        public bool RtlAgc { get; set; }
        public int PpmError { get; set; }
    }

    public class AcarsSettingsStore
    {
        private readonly string _path = Path.Combine(Rtl433SettingsStore.AppDataDir, "acars_settings.json");
        private readonly object _lock = new();
        private AcarsSettings? _cached;

        public AcarsSettings Load()
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                try { if (File.Exists(_path)) _cached = JsonSerializer.Deserialize<AcarsSettings>(File.ReadAllText(_path)); }
                catch { /* corrupt file - defaults */ }
                if (_cached == null)
                {
                    // first run: start from the dongle calibration of the SDR tab
                    var d = DongleDefaults.FromSpectrum();
                    _cached = new AcarsSettings { PpmError = d.PpmError, GainAuto = d.GainAuto, GainTenthsDb = d.GainTenthsDb };
                }
                return _cached;
            }
        }

        public void Save(AcarsSettings s)
        {
            lock (_lock)
            {
                _cached = s;
                try { File.WriteAllText(_path, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true })); } catch { }
            }
        }
    }

    /// <summary>ACARS receiver: several VHF channels (131.xxx MHz in Europe) of one dongle demodulated at once.</summary>
    public class AcarsEngine : IDisposable
    {
        // VHF ACARS channels: Europe (SITA/ARINC secondary and primary), and the North-American set.
        public static readonly double[] EuropeMHz = { 131.525, 131.550, 131.725, 131.825, 131.850 };
        public static readonly double[] AmericasMHz = { 130.025, 130.425, 130.450, 131.125, 131.550 };

        private TcpClient? _client;
        private CancellationTokenSource? _cts;
        private long _blocks;
        private readonly Dictionary<string, DateTime> _recent = new();

        public AcarsSettingsStore SettingsStore { get; } = new();

        public event Action<AcarsMessage>? MessageDecoded;
        public event Action? StatusChanged;

        public bool IsRunning { get; private set; }
        public int DeviceIndex { get; private set; }
        public string? LastError { get; private set; }
        public IReadOnlyList<double> ChannelsMHz { get; private set; } = Array.Empty<double>();
        public long MessagesDecoded => Interlocked.Read(ref _blocks);

        public static IReadOnlyList<double> ChannelsFor(AcarsSettings s)
        {
            if (s.Region == "us") return AmericasMHz;
            if (s.Region == "custom")
            {
                var list = (s.CustomFrequenciesMHz ?? "").Split(new[] { ' ', ';', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(t => double.TryParse(t.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN)
                    .Where(v => !double.IsNaN(v) && v >= 118 && v <= 137).Distinct().OrderBy(v => v).ToList();
                return list.Count > 0 ? list : EuropeMHz;
            }
            return EuropeMHz;
        }

        // Sample rate and tuning for a set of channels: a rate that is a multiple of 48 kHz and covers them with room to spare.
        public static (int SampleRate, long CenterHz) PlanFor(IReadOnlyList<double> channelsMHz)
        {
            var min = channelsMHz.Min(); var max = channelsMHz.Max();
            var span = max - min;
            var rate = span <= 0.45 ? 960_000 : span <= 0.8 ? 1_440_000 : span <= 1.2 ? 1_920_000 : span <= 1.6 ? 2_400_000 : 0;
            if (rate == 0) throw new InvalidOperationException(Loc.T("I canali ACARS scelti sono troppo distanti per una sola chiavetta (al massimo circa 1,6 MHz).", "The chosen ACARS channels are too far apart for a single dongle (at most about 1.6 MHz)."));
            return (rate, (long)Math.Round((min + max) / 2 * 1e6));
        }

        public async Task StartAsync(int deviceIndex)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Il modulo ACARS è già in esecuzione.", "The ACARS module is already running."));
            var s = SettingsStore.Load();
            var channels = ChannelsFor(s);
            var (rate, center) = PlanFor(channels);
            DeviceIndex = deviceIndex;
            LastError = null;
            _blocks = 0;
            ChannelsMHz = channels;
            var client = await RtlTcp.ConnectAsync(deviceIndex);
            _client = client;
            _cts = new CancellationTokenSource();
            IsRunning = true;
            var token = _cts.Token;
            _ = Task.Run(() => ReadLoopAsync(client, s, channels, rate, center, token));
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

        private async Task ReadLoopAsync(TcpClient client, AcarsSettings s, IReadOnlyList<double> channels, int rate, long center, CancellationToken token)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    RtlTcp.Send(stream, RtlTcp.CmdSampleRate, rate);
                    RtlTcp.Send(stream, RtlTcp.CmdGainMode, s.GainAuto ? 0 : 1);
                    if (!s.GainAuto) RtlTcp.Send(stream, RtlTcp.CmdGain, s.GainTenthsDb);
                    RtlTcp.Send(stream, RtlTcp.CmdAgcMode, s.RtlAgc ? 1 : 0);
                    RtlTcp.Send(stream, RtlTcp.CmdDirectSampling, 0);
                    RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, s.PpmError);
                    RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, center);

                    const int frames = 16384;
                    var chains = channels.Select(mhz => new Chain(mhz, rate, mhz * 1e6 - center, frames, OnBlock)).ToArray();
                    var buffer = new byte[frames * 2];
                    while (!token.IsCancellationRequested)
                    {
                        await RtlTcp.ReadExactAsync(stream, buffer, token);
                        foreach (var chain in chains) chain.Process(buffer, frames);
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

        private sealed class Chain
        {
            private readonly double _mhz;
            private readonly ChannelDownconverter _down;
            private readonly AcarsDemodulator _demod = new(12000);
            private readonly float[] _re, _im;

            public Chain(double mhz, int rate, double offsetHz, int frames, Action<byte[], int, double, float[], bool> onBlock)
            {
                _mhz = mhz;
                // rate -> /boxcar -> 48 kS/s -> /4 -> 12 kS/s ; channel filter 5 kHz (AM, +- ~2.5 kHz of MSK sidebands)
                _down = new ChannelDownconverter(rate, offsetHz, boxcar: rate / 48000, firDecimation: 4, cutoffHz: 5_000, taps: 63);
                var outputs = frames / (rate / 12000) + 4;
                _re = new float[outputs]; _im = new float[outputs];
                _demod.BlockFramed += (b, n, soft, integrating) => onBlock(b, n, mhz, soft, integrating);
            }

            public void Process(byte[] iq, int frames)
            {
                var n = _down.Process(iq, frames, _re, _im);
                _demod.ProcessBaseband(_re, _im, n);
            }
        }

        public void InjectBlock(byte[] block, int length, double frequencyMHz) => OnBlock(block, length, frequencyMHz, null, true);

        private void OnBlock(byte[] block, int length, double frequencyMHz, float[]? soft, bool integrating)
        {
            var msg = AcarsDecoder.Decode(block, length, frequencyMHz, soft, integrating);
            if (msg == null) return;
            // every slicer and framing variant of the same transmission reports it
            var key = $"{msg.FrequencyMHz:0.000}|{msg.Registration}|{msg.Label}|{msg.BlockId}|{msg.Text}";
            lock (_recent)
            {
                var now = DateTime.Now;
                if (_recent.TryGetValue(key, out var at) && now - at < TimeSpan.FromSeconds(4)) return;
                _recent[key] = now;
                if (_recent.Count > 100)
                    foreach (var k in _recent.Where(kv => now - kv.Value > TimeSpan.FromSeconds(30)).Select(kv => kv.Key).ToList()) _recent.Remove(k);
            }
            Interlocked.Increment(ref _blocks);
            MessageDecoded?.Invoke(msg);
        }

        public void Dispose() => Stop();
    }
}
