using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services.Rtl433;
using SDRCrew.Web.Services.Rtl433Native;

namespace SDRCrew.Web.Services
{
    // 433/868 MHz sensor monitor: decodes the always-open dongle hub (rtl_tcp) with SDRCrew's own C# port of rtl_433 (Services/Rtl433Native),
    // turns each message into a decoded reading (JSON), an "unknown signal" (pulse-analyzer block that matched no decoder) or a raw diagnostic
    // line, and keeps a per-device store (history, custom names) for the UI. Ported from the earlier standalone RTL433Monitor project; the events
    // below feed the native desktop tab, while the original "rtl433.reading" SSE event is still published for the web tab.
    // The external rtl_433.exe is no longer used: the pulse analyzer, the raw recording (-S), frequency hopping and the "@" syntax are native too.
    public class Rtl433Engine : IDisposable
    {
        // A real transmission is tens to hundreds of pulses; the analyzer fires constantly on pure noise as single-pulse blocks.
        private const int MinPulseCountForRealSignal = 10;

        private readonly EventBroadcaster _broadcaster;
        private bool _stoppedByUser;
        private Rtl433UnknownSignal? _pendingSignal;
        private int? _pendingPulseCount;
        private System.Net.Sockets.TcpClient? _nativeClient;
        private CancellationTokenSource? _nativeCts;
        private bool _nativeRunning;
        private int _recordingCount;

        public Rtl433SettingsStore SettingsStore { get; } = new();
        public Rtl433DeviceStore Devices { get; } = new();

        public event Action<Rtl433DeviceState>? ReadingReceived;
        public event Action<string>? LogLine;
        public event Action<Rtl433UnknownSignal>? UnknownSignalDetected;
        public event Action? StatusChanged;

        public bool IsRunning => _nativeRunning;
        public int DeviceIndex { get; private set; }
        public Rtl433CaptureMode? CurrentMode { get; private set; }
        public string StatusText { get; private set; } = Loc.T("Non avviato", "Not started");

        public Rtl433Engine(EventBroadcaster broadcaster)
        {
            _broadcaster = broadcaster;
        }

        public Task StartAsync(int deviceIndex, string frequency) =>
            StartAsync(deviceIndex, Rtl433CaptureMode.Monitor, frequency);

        public async Task StartAsync(int deviceIndex, Rtl433CaptureMode mode = Rtl433CaptureMode.Monitor, string? frequencyOverride = null)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Il modulo 433 MHz è già in esecuzione.", "The 433 MHz module is already running."));
            var settings = SettingsStore.Load();
            var frequency = string.IsNullOrWhiteSpace(frequencyOverride) ? settings.Frequency : frequencyOverride!;
            DeviceIndex = deviceIndex;
            await StartNativeAsync(deviceIndex, settings, frequency, mode);
        }

        private async Task StartNativeAsync(int deviceIndex, Rtl433Settings settings, string frequency, Rtl433CaptureMode mode)
        {
            var opts = Rtl433Options.Parse(settings, frequency);
            var notes = new List<string>();
            var devices = opts.BuildDevices(settings.NativeAllDecoders, notes);
            foreach (var n in notes) LogLine?.Invoke(n);
            if (opts.Ignored.Count > 0) LogLine?.Invoke(Loc.T("Opzioni ignorate (non hanno senso nel decoder nativo): ", "Options ignored (they mean nothing in the native decoder): ") + string.Join(" ", opts.Ignored));

            string? recFolder = null;
            if (mode == Rtl433CaptureMode.RawRecording)
            {
                recFolder = string.IsNullOrWhiteSpace(settings.RecordingFolder) ? Path.Combine(Path.GetTempPath(), "registrazioni-433") : settings.RecordingFolder;
                Directory.CreateDirectory(recFolder);
                _recordingCount = 0;
            }

            await RtlTcpHub.Instance.EnsureAsync(deviceIndex);
            var client = await RtlTcp.ConnectAsync(deviceIndex);
            _nativeClient = client; _nativeCts = new CancellationTokenSource(); _nativeRunning = true; _stoppedByUser = false;
            _pendingSignal = null; _pendingPulseCount = null;
            CurrentMode = mode;
            var hopping = opts.Frequencies.Count > 1;
            var hz = opts.Frequencies[0];
            var rate = opts.Frequencies.Max(f => opts.RateFor(f)); if (settings.NativeLora && rate < 1_000_000) rate = 1_000_000;
            Rtl433Native.Rtl433Native.SetVivintSeeds(settings.VivintSeeds ?? "");
            foreach (var bad in Rtl433Native.Rtl433Native.SetLoraWanKeys(settings.LoraWanKeys)) LogLine?.Invoke(Loc.T("Chiavi LoRaWAN, opzione non valida: ", "LoRaWAN keys, invalid option: ") + bad);
            var listening = string.Join(", ", opts.Frequencies.Select(f => (f / 1e6).ToString("0.###", CultureInfo.InvariantCulture) + "M"));
            StatusText = mode == Rtl433CaptureMode.Monitor
                ? Loc.T($"In ascolto su {listening} (decoder nativo)...", $"Listening on {listening} (native decoder)...")
                : Loc.T($"Registrazione segnali grezzi in {recFolder}...", $"Recording raw signals to {recFolder}...");
            StatusChanged?.Invoke();
            if (mode == Rtl433CaptureMode.Monitor) StartSummaryLoop(listening, native: true);
            var token = _nativeCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        RtlTcp.Send(stream, RtlTcp.CmdSampleRate, rate);
                        var gain = opts.Gain?.Trim() ?? "auto";
                        if (double.TryParse(gain, NumberStyles.Float, CultureInfo.InvariantCulture, out var db)) { RtlTcp.Send(stream, RtlTcp.CmdGainMode, 1); RtlTcp.Send(stream, RtlTcp.CmdGain, (long)Math.Round(db * 10)); }
                        else RtlTcp.Send(stream, RtlTcp.CmdGainMode, 0);
                        RtlTcp.Send(stream, RtlTcp.CmdAgcMode, 0);
                        RtlTcp.Send(stream, RtlTcp.CmdDirectSampling, 0);
                        RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, opts.Ppm ?? 0);
                        RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, hz);
                        var decoder = new Rtl433Native.Rtl433Stream(rate, settings.NativeAllDecoders, settings.NativeLora, hz, opts.Tuning, keepRaw: mode == Rtl433CaptureMode.RawRecording, devices: devices);
                        decoder.Package += (pkg, msgs) => OnPackage(decoder, pkg, msgs, mode, opts.Analyze, recFolder, settings.RecordingSignalFilter, hz, rate);
                        var buffer = new byte[65536]; var hopIndex = 0; var lastHop = DateTime.UtcNow;
                        while (!token.IsCancellationRequested)
                        {
                            await RtlTcp.ReadExactAsync(stream, buffer, token);
                            var found = decoder.Feed(buffer);
                            if (mode == Rtl433CaptureMode.Monitor) foreach (var m in found) HandleLine(NativeToJson(m));
                            if (hopping && (DateTime.UtcNow - lastHop).TotalSeconds >= opts.HopSeconds)
                            {
                                lastHop = DateTime.UtcNow; hopIndex = (hopIndex + 1) % opts.Frequencies.Count; hz = opts.Frequencies[hopIndex];
                                RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, hz);
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (System.IO.IOException) { }
                catch (Exception ex) { LogLine?.Invoke("Native decoder: " + ex.Message); }
                finally
                {
                    _nativeRunning = false; _nativeClient = null; CurrentMode = null;
                    StatusText = _stoppedByUser ? Loc.T("Fermato.", "Stopped.") : Loc.T("Decoder nativo terminato. Controlla che la chiavetta sia collegata.", "Native decoder ended. Check that the dongle is plugged in.");
                    StatusChanged?.Invoke();
                }
            });
        }

        // every package of pulses the detector closes: the pulse analyzer ("-A") and the raw recording ("-S all|unknown|known")
        private void OnPackage(Rtl433Native.Rtl433Stream decoder, Rtl433Native.PulseData pkg, List<Rtl433Native.Rtl433Message> msgs, Rtl433CaptureMode mode, bool analyze, string? recFolder, string? recFilter, long hz, int rate)
        {
            if (pkg.Num < 4) return;
            if (mode == Rtl433CaptureMode.Monitor)
            {
                if (!analyze) return;
                foreach (var line in Rtl433Native.PulseAnalyzer.Analyze(pkg, out _))
                {
                    LogLine?.Invoke(line);
                    DetectUnknownSignal(line.TrimStart());
                }
                return;
            }
            if (recFolder == null || pkg.Num < MinPulseCountForRealSignal) return;
            var filter = string.IsNullOrWhiteSpace(recFilter) ? "unknown" : recFilter.Trim().ToLowerInvariant();
            var known = msgs.Count > 0;
            if (filter == "unknown" && known) return;
            if (filter == "known" && !known) return;
            var raw = decoder.Grab(pkg.StartSample, pkg.EndSample, rate / 50);
            if (raw == null) return;
            try
            {
                var name = string.Format(CultureInfo.InvariantCulture, "g{0:000}_{1}M_{2}k.cu8", ++_recordingCount, (hz / 1e6).ToString("0.######", CultureInfo.InvariantCulture), (rate / 1e3).ToString("0.###", CultureInfo.InvariantCulture));
                File.WriteAllBytes(Path.Combine(recFolder, name), raw);
                LogLine?.Invoke(Loc.T($"Segnale salvato: {name} ({pkg.Num} impulsi, {(known ? "riconosciuto" : "sconosciuto")})", $"Signal saved: {name} ({pkg.Num} pulses, {(known ? "recognised" : "unknown")})"));
            }
            catch (Exception ex) { LogLine?.Invoke("Recording: " + ex.Message); }
        }

        // like rtl_433's "-M level": rssi, snr and noise of the burst the message came from
        private static string NativeToJson(Rtl433Native.Rtl433Message m)
        {
            var d = new Dictionary<string, object> { ["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") };
            foreach (var kv in m) d[kv.Key] = kv.Value is float f ? (double)f : kv.Value;
            if (m.Source is { } s && s.HighEstimate > 0 && s.LowEstimate > 0 && !d.ContainsKey("rssi"))
            {
                var cap = Math.Min(s.HighEstimate, 16384);
                d["snr"] = Math.Round(10 * Math.Log10((double)cap / s.LowEstimate), 1);
                d["noise"] = Math.Round(10 * Math.Log10(s.LowEstimate) - 42.1442, 1);
                d["rssi"] = Math.Round(10 * Math.Log10(cap) - 42.1442, 1);
            }
            return JsonSerializer.Serialize(d);
        }

        public void Stop()
        {
            if (!_nativeRunning) return;
            _stoppedByUser = true;
            StatusText = Loc.T("Arresto in corso...", "Stopping...");
            StatusChanged?.Invoke();
            try { _nativeCts?.Cancel(); _nativeClient?.Dispose(); } catch { }
        }

        // Once a minute while running, one line in the app log: how many messages and which sensor models arrived. It is what lets a problem
        // report (or the alpha testers' technical logs) tell a receiver that hears many sensors from one that hears two.
        private readonly object _sumLock = new();
        private readonly Dictionary<string, int> _sumModels = new();
        private int _sumMessages, _sumGeneration;

        private void CountForSummary(string? model)
        {
            lock (_sumLock)
            {
                _sumMessages++;
                var k = string.IsNullOrWhiteSpace(model) ? "?" : model!;
                _sumModels[k] = _sumModels.TryGetValue(k, out var n) ? n + 1 : 1;
            }
        }

        private void StartSummaryLoop(string frequency, bool native)
        {
            int gen;
            lock (_sumLock) { _sumMessages = 0; _sumModels.Clear(); gen = ++_sumGeneration; }
            var device = DeviceIndex;
            _ = Task.Run(async () =>
            {
                var minutes = 0;
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(60));
                    lock (_sumLock) { if (gen != _sumGeneration) return; }
                    if (!IsRunning) return;
                    minutes++;
                    int msgs; string top; int models;
                    lock (_sumLock)
                    {
                        msgs = _sumMessages; models = _sumModels.Count;
                        top = string.Join(", ", _sumModels.OrderByDescending(kv => kv.Value).Take(8).Select(kv => $"{kv.Key} x{kv.Value}"));
                        _sumMessages = 0; _sumModels.Clear();
                    }
                    AppLog.Write("rtl433", $"dispositivo #{device}, {frequency}, decoder {(native ? "nativo" : "rtl_433")}: ultimo minuto (n. {minutes}): {msgs} messaggi, {models} modelli distinti" + (top.Length > 0 ? $" ({top})" : ""));
                }
            });
        }

        private void HandleLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;

            var trimmed = line.TrimStart();
            if (trimmed[0] == '{')
            {
                try
                {
                    var reading = JsonSerializer.Deserialize<Rtl433Reading>(trimmed);
                    if (reading != null)
                    {
                        reading.RawJson = trimmed;
                        reading.ReceivedAt = DateTime.Now;
                        var state = Devices.AddReading(reading);
                        CountForSummary(reading.Model);
                        PublishLegacyReading(trimmed);
                        ReadingReceived?.Invoke(state);
                        return;
                    }
                }
                catch (JsonException) { /* not actually JSON - shown as raw */ }
            }

            DetectUnknownSignal(trimmed);
            LogLine?.Invoke(line);
        }

        // The web tab still consumes the original slim "rtl433.reading" event.
        private void PublishLegacyReading(string json)
        {
            try
            {
                var legacy = JsonSerializer.Deserialize<SensorReading>(json);
                if (legacy == null) return;
                legacy.RawJson = json;
                _broadcaster.Publish("rtl433.reading", legacy);
            }
            catch (JsonException) { }
        }

        // The pulse analyzer prints a diagnostic block for every pulse burst - decoded or not - starting
        // with "Analyzing pulses...", a "Total count: N" line, and later "Guessing modulation: ...".
        // Pair those into one "something transmitted just now" event, dropping the noise blocks.
        private void DetectUnknownSignal(string trimmed)
        {
            if (trimmed.StartsWith("Analyzing pulses", StringComparison.Ordinal))
            {
                _pendingSignal = new Rtl433UnknownSignal { Time = DateTime.Now };
                _pendingPulseCount = null;
                return;
            }

            if (_pendingSignal == null) return;

            if (_pendingPulseCount == null && trimmed.StartsWith("Total count:", StringComparison.Ordinal))
            {
                var afterLabel = trimmed.Substring("Total count:".Length).TrimStart();
                var digits = new string(afterLabel.TakeWhile(char.IsDigit).ToArray());
                _pendingPulseCount = int.TryParse(digits, out var n) ? n : 0;
                return;
            }

            const string guessPrefix = "Guessing modulation:";
            if (trimmed.StartsWith(guessPrefix, StringComparison.Ordinal))
            {
                var guess = trimmed.Substring(guessPrefix.Length).Trim();
                var looksReal = (_pendingPulseCount ?? 0) >= MinPulseCountForRealSignal
                                && !guess.Contains("noise", StringComparison.OrdinalIgnoreCase);
                if (looksReal)
                {
                    _pendingSignal.ModulationGuess = guess;
                    UnknownSignalDetected?.Invoke(_pendingSignal);
                }
                _pendingSignal = null;
                _pendingPulseCount = null;
            }
        }

        public void Dispose()
        {
            try { _nativeCts?.Cancel(); _nativeClient?.Dispose(); } catch { }
        }
    }
}
