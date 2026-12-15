using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Services.Lora.Native;

namespace SDRCrew.Web.Services.Lora
{
    /// <summary>
    /// LoRa receiver: the IQ of the dongle (from the shared RTL-SDR hub, so it takes part in the normal one-module-per-dongle sharing) goes straight into the
    /// native <see cref="SDRCrew.Web.Services.Lora.Native.LoraReceiver"/> (one channelizer per channel and bandwidth, one demodulator per spreading factor), whose frames
    /// become classified <see cref="LoraFrame"/>s. The automatic scan walks through every known band plan, retuning the dongle and restarting the receiver for each one.
    /// </summary>
    public class LoraEngine : IDisposable
    {
        /// <summary>The tuner sits this far above the middle of the channels, so that the dongle's centre spike is not on a channel.</summary>
        private const double TuneOffsetHz = 100_000;

        private CancellationTokenSource? _cts;
        private double? _singleFrequencyMHz;
        private int _frames;
        private volatile string _status = "";

        public LoraSettingsStore SettingsStore { get; } = new();

        public event Action<LoraFrame>? FrameReceived;
        public event Action<string>? LogLine;
        public event Action? StatusChanged;

        /// <summary>The receiver is part of the program: nothing to install.</summary>
        public static bool IsAvailable => true;
        public bool IsRunning { get; private set; }
        public bool IsScanning { get; private set; }
        public int DeviceIndex { get; private set; }
        public string? LastError { get; private set; }
        public string StatusText => _status;

        public async Task StartAsync(int deviceIndex)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Il ricevitore LoRa è già in esecuzione.", "The LoRa receiver is already running."));
            DeviceIndex = deviceIndex; LastError = null; _frames = 0;
            var settings = SettingsStore.Load();
            var client = await RtlTcp.ConnectAsync(deviceIndex);
            var cts = _cts = new CancellationTokenSource();
            IsRunning = true;
            IsScanning = settings.Preset == LoraPreset.AutoScan;
            SetStatus(Loc.T("In avvio…", "Starting…"));
            _ = Task.Run(() => RunAsync(client, settings, cts.Token));
        }

        public void Stop()
        {
            _cts?.Cancel();
        }

        private void SetStatus(string s) { _status = s; StatusChanged?.Invoke(); }

        private async Task RunAsync(TcpClient client, LoraSettings settings, CancellationToken token)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    if (settings.Preset == LoraPreset.AutoScan)
                    {
                        var dwell = TimeSpan.FromMinutes(Math.Clamp(settings.ScanMinutes, 1, 120));
                        var plans = LoraBandPlan.All;
                        for (var i = 0; !token.IsCancellationRequested; i = (i + 1) % plans.Count)
                        {
                            var plan = plans[i];
                            var planSettings = new LoraSettings { Preset = plan.Preset, GainTenthsDb = settings.GainTenthsDb, PpmError = settings.PpmError };
                            var until = DateTime.UtcNow + dwell;
                            await RunOneAsync(stream, planSettings, until, token, s => SetStatus(string.Format(CultureInfo.InvariantCulture,
                                Loc.T("Scansione {0}/{1}: {2} · restano {3}:{4:00} · pacchetti trovati: {5}", "Scan {0}/{1}: {2} · {3}:{4:00} left · packets found: {5}"),
                                i + 1, plans.Count, plan.Label, (int)s.TotalMinutes, s.Seconds, _frames)));
                        }
                    }
                    else
                    {
                        SetStatus(Loc.T($"In ascolto LoRa ({Describe(settings)})…", $"Listening for LoRa ({Describe(settings)})…"));
                        await RunOneAsync(stream, settings, DateTime.MaxValue, token, null);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
            catch (Exception ex) { LastError = ex.Message; }
            finally
            {
                IsRunning = false; IsScanning = false;
                SetStatus("");
            }
        }

        /// <summary>Tunes the dongle for one band plan, runs the receiver on it until <paramref name="until"/> and feeds it the IQ.</summary>
        private async Task RunOneAsync(NetworkStream stream, LoraSettings s, DateTime until, CancellationToken token, Action<TimeSpan>? progress)
        {
            var cfg = BuildConfig(s);
            _singleFrequencyMHz = cfg.SingleFrequencyMHz;
            RtlTcp.Send(stream, RtlTcp.CmdSampleRate, cfg.Rate);
            RtlTcp.Send(stream, RtlTcp.CmdGainMode, 1);
            RtlTcp.Send(stream, RtlTcp.CmdGain, s.GainTenthsDb > 0 ? s.GainTenthsDb : 490);
            RtlTcp.Send(stream, RtlTcp.CmdAgcMode, 0);
            RtlTcp.Send(stream, RtlTcp.CmdDirectSampling, 0);
            RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, s.PpmError);
            RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, cfg.TuneHz);

            var rx = new LoraReceiver(cfg.Rate, cfg.TuneHz, cfg.FreqsMHz.Select(f => f * 1e6), cfg.BwsHz, cfg.Sfs, cfg.SyncWord);
            rx.PacketReceived += OnPacket;
            rx.Trace = l => LogLine?.Invoke(l);

            var buffer = new byte[1 << 17];
            var lastTick = DateTime.MinValue;
            while (!token.IsCancellationRequested)
            {
                var left = until - DateTime.UtcNow;
                if (left <= TimeSpan.Zero) break;
                if (progress != null && DateTime.UtcNow - lastTick > TimeSpan.FromSeconds(1)) { lastTick = DateTime.UtcNow; progress(left); }
                await RtlTcp.ReadExactAsync(stream, buffer, token);
                rx.ProcessU8(buffer, buffer.Length);
            }
        }

        public static string Describe(LoraSettings s) =>
            s.Preset == LoraPreset.AutoScan ? Loc.T("scansione automatica", "automatic scan") : LoraBandPlan.For(s.Preset)?.Label ?? $"{s.CustomFrequenciesMHz} MHz";

        /// <summary>What the receiver must listen to for one preset, plus the tuner frequency and sample rate for the dongle.</summary>
        internal record LoraRunConfig(IReadOnlyList<double> FreqsMHz, IReadOnlyList<int> Sfs, IReadOnlyList<int> BwsHz, int SyncWord, int Rate, long TuneHz, double? SingleFrequencyMHz);

        internal static LoraRunConfig BuildConfig(LoraSettings s)
        {
            IReadOnlyList<double> freqsMHz;
            IReadOnlyList<int> sfs;
            IReadOnlyList<int> bwsHz;
            string sync;
            var rate = 1_000_000;

            if (LoraBandPlan.For(s.Preset) is { } plan)
            {
                freqsMHz = plan.FreqsMHz; sfs = plan.Sfs; bwsHz = plan.BwsHz; sync = plan.Sync;
                rate = plan.SampleRateHz;
            }
            else
            {
                freqsMHz = ParseDoubles(s.CustomFrequenciesMHz);
                sfs = ParseInts(s.CustomSpreadingFactors).Where(v => v is >= 5 and <= 12).ToArray();
                bwsHz = ParseDoubles(s.CustomBandwidthsKHz).Select(k => (int)Math.Round(k * 1000)).ToArray();
                sync = string.IsNullOrWhiteSpace(s.CustomSyncWordHex) ? "0" : s.CustomSyncWordHex.Trim();
                if (freqsMHz.Count == 0) freqsMHz = new[] { 868.1 };
                if (sfs.Count == 0) sfs = new[] { 7 };
                if (bwsHz.Count == 0) bwsHz = new[] { 125000 };
                var span = freqsMHz.Max() - freqsMHz.Min();
                rate = (int)Math.Clamp(Math.Ceiling((span + 0.6) / 0.25) * 0.25 * 1e6, 1_000_000, 2_400_000);
            }
            var syncWord = int.TryParse(sync.Replace("0x", "", StringComparison.OrdinalIgnoreCase), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var sw) ? sw & 0xFF : 0;
            var tune = (long)Math.Round((freqsMHz.Min() + freqsMHz.Max()) / 2 * 1e6 + TuneOffsetHz);
            return new LoraRunConfig(freqsMHz, sfs, bwsHz, syncWord, rate, tune, freqsMHz.Count == 1 ? freqsMHz[0] : null);
        }

        // decimal numbers separated by ';' or spaces, so that ',' can be the (Italian) decimal separator: "868,1; 868,3"
        private static List<double> ParseDoubles(string text) =>
            (text ?? "").Split(new[] { ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => double.TryParse(t.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN)
                .Where(v => !double.IsNaN(v) && v > 0).ToList();

        private static List<int> ParseInts(string text) =>
            (text ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : -1)
                .Where(v => v >= 0).ToList();

        private void OnPacket(LoraPacket p)
        {
            if (p.HasCrc && !p.CrcValid) return;               // a frame whose CRC fails is noise or a collision: not shown (the old receiver did the same)
            var frame = new LoraFrame
            {
                Time = DateTime.Now, Payload = p.Payload, CrcValid = p.HasCrc, SnrDb = p.SnrDb, Cfo = p.Cfo, SyncWord = p.SyncWord,
                SpreadingFactor = p.SpreadingFactor, BandwidthHz = p.BandwidthHz,
                FrequencyMHz = p.FrequencyHz > 0 ? p.FrequencyHz / 1e6 : _singleFrequencyMHz,
            };
            LoraClassifier.Classify(frame);
            Interlocked.Increment(ref _frames);
            FrameReceived?.Invoke(frame);
        }

        /// <summary>Test aid: runs a recording (u8 IQ file) through the receiver exactly as the live path does.</summary>
        public async Task ReplayFileAsync(string iqFile, LoraSettings s, int rate, long tuneHz)
        {
            var cfg = BuildConfig(s);
            _singleFrequencyMHz = cfg.SingleFrequencyMHz;
            var rx = new LoraReceiver(rate, tuneHz, cfg.FreqsMHz.Select(f => f * 1e6), cfg.BwsHz, cfg.Sfs, cfg.SyncWord);
            rx.PacketReceived += OnPacket; rx.Trace = l => LogLine?.Invoke(l);
            await using var fs = File.OpenRead(iqFile);
            var buf = new byte[1 << 17]; int n;
            while ((n = await fs.ReadAsync(buf)) > 0) rx.ProcessU8(buf, n & ~1);
        }

        public void Dispose() => Stop();
    }
}
