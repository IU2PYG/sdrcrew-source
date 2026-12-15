using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Models;

namespace SDRCrew.Web.Services.Scanner
{
    // Frequency scanner on the always-open dongle hub. It measures a whole ~1.6 MHz window at once (a short IQ capture and
    // an averaged 2048-point spectrum give the power in every configured channel), so a range or a list of memories is
    // checked in a fraction of a second per window instead of one retune per channel. A channel above its squelch (dB over
    // the window's noise floor) stops the scan: the dongle is tuned exactly on it, the signal must stay above the squelch
    // (confirmation), then the audio is played and CTCSS/DCS are analysed. When the signal is gone for the resume delay the
    // scan continues.
    public sealed class ScannerEngine : IDisposable
    {
        private const int SampleRate = Demodulator.InputSampleRateHz;
        private const int FftSize = 2048;
        private const int BlockSamples = 4096;              // demodulator / tone-analyser block (2 FFTs)
        private const double UsableHalfWidthHz = 800_000;   // the dongle's filter rolls off beyond this
        private const double DcHoleHz = 10_000;             // the RTL-SDR's DC spike
        private const double SettleSeconds = 0.30;          // retune: stale block in the pipeline + tuner settling
        private const int SegmentBlocks = 32;               // ~32 ms per averaged spectrum
        private const int MeasureSegments = 3;
        private const double NoiseFloorDb = 3.0;            // below this a channel is "no signal"
        private const double HysteresisDb = 3.0;
        private const int SignalLostMs = 300;
        private const double ConfirmSeconds = 0.25;

        // ---- settings (may be changed while running) ----
        public int ResumeDelayMs { get; set; } = 2000;
        public int GeneralSquelchDb { get; set; } = 12;
        public int PriorityIntervalMs { get; set; } = 10_000;
        public bool Verbose { get; set; }

        // ---- events (raised on the engine thread) ----
        public event Action<ScannerStatus>? StatusChanged;
        public event Action<byte[], int>? RawAudio;          // the same audio before the AI noise suppression (for speech-to-text)
        public event Action<byte[], int>? Audio;            // 16-bit mono PCM, sample rate
        public event Action<ScanHit, SDRCrew.Web.Services.SigId.SignalMeasurement>? HitMeasured;   // the signal of a hit, measured after 3 s of reception (the dongle sits on the channel)
        public event Action<ScanHit>? HitChanged;           // a transmission started / got tones / ended
        public event Action<string>? LogLine;
        public event Action<ToneScanResult>? ToneScanFinished;

        private TcpClient? _client;
        private NetworkStream? _stream;
        private CancellationTokenSource? _cts;
        private readonly object _controlLock = new();
        private volatile bool _running;
        private volatile bool _paused;
        private volatile bool _skipRequested;
        private readonly ConcurrentDictionary<long, byte> _locked = new();
        private readonly Dictionary<long, DateTime> _skipUntil = new();

        private readonly Demodulator _demod = new();
        private readonly ToneAnalyzer _tone = new();
        private readonly byte[] _blockBuffer = new byte[BlockSamples * 2];
        private readonly double[] _hann = new double[FftSize];
        private readonly Complex[] _fft = new Complex[FftSize];
        private readonly List<short> _pcm = new(2048);
        private readonly List<short> _rawPcm = new(2048);

        private void FlushRaw(int rate)
        {
            if (_rawPcm.Count < rate / 50) return;
            var b = new byte[_rawPcm.Count * 2];
            Buffer.BlockCopy(_rawPcm.ToArray(), 0, b, 0, b.Length);
            _rawPcm.Clear();
            RawAudio?.Invoke(b, rate);
        }

        private List<Window> _windows = new();
        private long _currentCenter = -1;
        private long _hitId;
        private DateTime _lastStatus = DateTime.MinValue;
        private int _cycle;

        // current status fields
        private ScannerState _state = ScannerState.Stopped;
        private string _stateText = "STOPPED";
        private ScanTarget? _current;
        private double _snr;
        private SignalClass _class = SignalClass.None;
        private bool _held;
        private string _scanInfo = "";
        private double _resumeCountdown;
        private bool _toneScanMode;
        private ToneReport _latched = ToneReport.Empty;

        public bool IsRunning => _running;
        public int DeviceIndex { get; private set; }
        public bool IsPaused => _paused;
        /// <summary>What is being scanned and where it is stopped, for the status line.</summary>
        public long ScanMinHz { get; private set; }
        public long ScanMaxHz { get; private set; }
        public int ScanCount { get; private set; }
        public int ScanMemoryCount { get; private set; }
        public bool ScanIsRange { get; private set; }
        public bool IsToneScan => _toneScanMode;
        public ScannerState CurrentState => _state;
        public long CurrentHz => _current?.FrequencyHz ?? 0;
        public string CurrentName => _current?.Name ?? "";
        private string IdleText => _toneScanMode ? "TONE SCAN: WAITING FOR TRANSMISSION" : "SCANNING";

        private sealed class Window
        {
            public long Center;
            public readonly List<ScanTarget> Targets = new();
        }

        public ScannerEngine()
        {
            for (var i = 0; i < FftSize; i++) _hann[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FftSize - 1));
        }

        // ------------------------------------------------------------------ control
        public async Task StartAsync(int deviceIndex, IReadOnlyList<ScanTarget> targets, bool gainAuto, int gainDb, int ppmError,
            bool rtlAgc, bool offsetTuning, int directSamplingMode, bool toneScan = false)
        {
            if (_running) throw new InvalidOperationException(Loc.T("Lo scanner è già in esecuzione.", "The scanner is already running."));
            if (targets.Count == 0) throw new ArgumentException(Loc.T("Nessuna frequenza da scansionare.", "No frequency to scan."));

            DeviceIndex = deviceIndex;
            _toneScanMode = toneScan;
            _windows = Plan(targets);
            ScanMinHz = targets.Min(t => t.FrequencyHz); ScanMaxHz = targets.Max(t => t.FrequencyHz); ScanCount = targets.Count;
            ScanMemoryCount = targets.Count(t => t.MemoryNumber != null);
            {   // a range has one step between all its channels; a typed list does not
                var f = targets.Select(t => t.FrequencyHz).Distinct().OrderBy(x => x).ToList();
                ScanIsRange = f.Count > 2 && f.Zip(f.Skip(1), (a, b) => b - a).Distinct().Count() == 1;
            }
            _paused = false; _skipRequested = false; _held = false;
            _skipUntil.Clear();
            _current = null; _snr = 0; _class = SignalClass.None; _latched = ToneReport.Empty; _cycle = 0;
            _currentCenter = -1;

            var client = await RtlTcp.ConnectAsync(deviceIndex);
            var stream = client.GetStream();
            RtlTcp.Send(stream, RtlTcp.CmdSampleRate, SampleRate);
            if (!gainAuto)
            {
                var tenths = SpectrumEngine.TunerGainStepsTenthsDb.OrderBy(g => Math.Abs(g - gainDb * 10)).First();
                RtlTcp.Send(stream, RtlTcp.CmdGainMode, 1);
                RtlTcp.Send(stream, RtlTcp.CmdGain, tenths);
            }
            else RtlTcp.Send(stream, RtlTcp.CmdGainMode, 0);
            RtlTcp.Send(stream, RtlTcp.CmdAgcMode, rtlAgc ? 1 : 0);
            RtlTcp.Send(stream, RtlTcp.CmdOffsetTuning, offsetTuning ? 1 : 0);
            // direct sampling must be set before the center-frequency command, otherwise the dongle can
            // lock onto a stale/fake signal at the old tuning (same ordering bug fixed for HF-capable tabs).
            RtlTcp.Send(stream, RtlTcp.CmdDirectSampling, directSamplingMode);
            RtlTcp.Send(stream, RtlTcp.CmdFreqCorrection, ppmError);
            RtlTcp.Send(stream, RtlTcp.CmdCenterFreq, _windows[0].Center);
            _currentCenter = _windows[0].Center;

            _client = client;
            _stream = stream;
            _cts = new CancellationTokenSource();
            _running = true;
            SetState(ScannerState.Scanning, IdleText);
            _ = Task.Run(() => RunAsync(client, stream, _cts.Token));
        }

        public void Stop()
        {
            _cts?.Cancel();
            _running = false;
            var client = _client;
            _client = null;
            lock (_controlLock) { _stream = null; }
            try { client?.Dispose(); } catch { }
            SetState(ScannerState.Stopped, "STOPPED");
        }

        // Scanning: stop stepping. Listening to a transmission: hold on the channel.
        /// <summary>Neural noise suppression of the received voice, 0 (off) to 10 (see Demodulator.NeuralLevel).</summary>
        public void SetNeural(int level) { lock (_demod) { _demod.NeuralLevel = level; } }
        public bool NeuralAvailable => NeuralDenoiser.IsAvailable;

        public void Pause() { _paused = true; _held = _state is ScannerState.Receiving or ScannerState.WaitResume or ScannerState.Verifying; Publish(true); }

        // Continue scanning; on a held or ongoing transmission, leave it and go on with the next channel.
        public void Resume()
        {
            var wasHeld = _held;
            _paused = false;
            _held = false;
            if (wasHeld || _state is ScannerState.Receiving or ScannerState.WaitResume) _skipRequested = true;
            Publish(true);
        }

        public void SkipCurrent() => _skipRequested = true;

        public void Lockout(long frequencyHz) { _locked[frequencyHz] = 1; if (_current?.FrequencyHz == frequencyHz) _skipRequested = true; }
        public void Unlock(long frequencyHz) => _locked.TryRemove(frequencyHz, out _);
        public void SetLockedFrequencies(IEnumerable<long> frequencies)
        {
            _locked.Clear();
            foreach (var f in frequencies) _locked[f] = 1;
        }

        public void Dispose() => Stop();

        // ------------------------------------------------------------------ planning
        private static (double Lo, double Hi) Band(DemodMode mode) => mode switch
        {
            DemodMode.Wfm => (-75_000, 75_000),
            DemodMode.Am => (-4_500, 4_500),
            DemodMode.Usb => (0, 3_000),
            DemodMode.Lsb => (-3_000, 0),
            DemodMode.Cw => (-250, 250),
            _ => (-6_250, 6_250),
        };

        private static bool Fits(long center, ScanTarget t)
        {
            var (lo, hi) = Band(t.Mode);
            var off = t.FrequencyHz - center;
            if (off + lo < -UsableHalfWidthHz || off + hi > UsableHalfWidthHz) return false;
            return !(off + hi > -DcHoleHz && off + lo < DcHoleHz);
        }

        private static List<Window> Plan(IReadOnlyList<ScanTarget> targets)
        {
            var windows = new List<Window>();
            foreach (var t in targets.OrderBy(t => t.FrequencyHz))
            {
                var w = windows.FirstOrDefault(x => Fits(x.Center, t));
                if (w == null)
                {
                    w = new Window { Center = t.FrequencyHz + 700_000 };
                    if (!Fits(w.Center, t)) w.Center = t.FrequencyHz + 150_000;
                    windows.Add(w);
                }
                w.Targets.Add(t);
            }
            return windows;
        }

        private double SquelchOf(ScanTarget t) => t.SquelchDb > 0 ? t.SquelchDb : GeneralSquelchDb;

        // ------------------------------------------------------------------ main loop
        private async Task RunAsync(TcpClient client, NetworkStream stream, CancellationToken token)
        {
            try
            {
                var lastPriority = DateTime.UtcNow;
                var index = 0;
                while (!token.IsCancellationRequested)
                {
                    if (_paused)
                    {
                        if (_state != ScannerState.Paused) SetState(ScannerState.Paused, "PAUSED");
                        await ReadBlockAsync(stream, token, FftSize); // keep the pipe drained so nothing stale piles up
                        continue;
                    }
                    if (_state != ScannerState.Scanning) SetState(ScannerState.Scanning, IdleText);

                    // priority channels are looked at on their own every PriorityIntervalMs, even in a long normal cycle
                    var priorityWindows = _windows.Where(w => w.Targets.Any(t => t.Priority)).ToList();
                    if (priorityWindows.Count > 0 && (DateTime.UtcNow - lastPriority).TotalMilliseconds >= PriorityIntervalMs)
                    {
                        lastPriority = DateTime.UtcNow;
                        foreach (var pw in priorityWindows)
                        {
                            var ph = await MeasureWindowAsync(stream, pw, priorityOnly: true, token);
                            if (ph != null) { await HandleHitAsync(stream, ph.Value.Target, ph.Value.Snr, token); break; }
                        }
                        continue;
                    }

                    if (index >= _windows.Count) { index = 0; _cycle++; }
                    var window = _windows[index++];
                    var hit = await MeasureWindowAsync(stream, window, priorityOnly: false, token);
                    if (hit != null)
                    {
                        var outcome = await HandleHitAsync(stream, hit.Value.Target, hit.Value.Snr, token);
                        if (_toneScanMode && outcome == HitOutcome.ToneScanDone) break;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (EndOfStreamException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex) { LogLine?.Invoke(Loc.T("Errore scanner: ", "Scanner error: ") + ex.Message); }
            finally
            {
                if (ReferenceEquals(_client, client))
                {
                    _running = false;
                    _client = null;
                    lock (_controlLock) { _stream = null; }
                    try { client.Dispose(); } catch { }
                    SetState(ScannerState.Stopped, "STOPPED");
                }
            }
        }

        private enum HitOutcome { FalseAlarm, Ended, Skipped, SwitchedPriority, ToneScanDone }

        // ------------------------------------------------------------------ measuring
        private async Task ReadBlockAsync(NetworkStream stream, CancellationToken token, int samples)
        {
            await RtlTcp.ReadExactAsync(stream, _blockBuffer, samples * 2, token);
        }

        private void Retune(long hz)
        {
            lock (_controlLock)
            {
                if (_stream != null) RtlTcp.Send(_stream, RtlTcp.CmdCenterFreq, hz);
            }
        }

        // Tunes and throws away what was already in the pipe plus the settling time.
        private async Task RetuneAndSettleAsync(NetworkStream stream, long hz, CancellationToken token)
        {
            Retune(hz);
            _currentCenter = hz;
            while (stream.DataAvailable) { await ReadBlockAsync(stream, token, FftSize); }
            var blocks = (int)(SettleSeconds * SampleRate / FftSize);
            for (var i = 0; i < blocks; i++) await ReadBlockAsync(stream, token, FftSize);
        }

        // Power of one 2048-sample block (Hann window, DC removed), fftshifted so bin FftSize/2 is the tuning frequency.
        private void AddPower(double[] acc, int sampleOffset)
        {
            var b = _blockBuffer;
            var o = sampleOffset * 2;
            double mi = 0, mq = 0;
            for (var i = 0; i < FftSize; i++) { mi += b[o + 2 * i]; mq += b[o + 2 * i + 1]; }
            mi /= FftSize; mq /= FftSize;
            for (var i = 0; i < FftSize; i++) _fft[i] = new Complex((b[o + 2 * i] - mi) * _hann[i], (b[o + 2 * i + 1] - mq) * _hann[i]);
            Fft.Forward(_fft);
            for (var i = 0; i < FftSize; i++)
                acc[(i + FftSize / 2) % FftSize] += _fft[i].Real * _fft[i].Real + _fft[i].Imaginary * _fft[i].Imaginary;
        }

        private static double NoiseBinPower(double[] spectrum)
        {
            const double binHz = (double)SampleRate / FftSize;
            var half = FftSize / 2;
            var usable = new List<double>(FftSize);
            for (var i = 0; i < FftSize; i++)
            {
                var off = Math.Abs((i - half) * binHz);
                if (off > UsableHalfWidthHz || off < DcHoleHz) continue;
                usable.Add(spectrum[i]);
            }
            usable.Sort();
            return Math.Max(usable[usable.Count / 2], 1e-12);
        }

        // Peak-over-segments power of a channel, in dB over the noise floor.
        private static double ChannelSnrDb(IReadOnlyList<double[]> segments, double noiseBin, double offsetHz, DemodMode mode)
        {
            const double binHz = (double)SampleRate / FftSize;
            var half = FftSize / 2;
            var (blo, bhi) = Band(mode);
            var lo = (int)Math.Round((offsetHz + blo) / binHz) + half;
            var hi = (int)Math.Round((offsetHz + bhi) / binHz) + half;
            lo = Math.Clamp(lo, 0, FftSize - 1);
            hi = Math.Clamp(Math.Max(hi, lo + 1), lo + 1, FftSize);
            double peak = 0;
            foreach (var seg in segments)
            {
                double sum = 0;
                for (var i = lo; i < hi; i++) sum += seg[i];
                if (sum > peak) peak = sum;
            }
            return 10 * Math.Log10(Math.Max(peak, 1e-12) / (noiseBin * (hi - lo)));
        }

        // Measures every (unlocked) channel of a window; returns the strongest one above its squelch (priority channels first).
        private async Task<(ScanTarget Target, double Snr)?> MeasureWindowAsync(NetworkStream stream, Window window, bool priorityOnly, CancellationToken token)
        {
            var mine = window.Targets.Where(t => (!priorityOnly || t.Priority) && !_locked.ContainsKey(t.FrequencyHz)
                                                 && !(_skipUntil.TryGetValue(t.FrequencyHz, out var until) && DateTime.UtcNow < until)).ToList();
            if (mine.Count == 0) { await Task.Delay(20, token); return null; }

            var lowMhz = window.Targets.Min(t => t.FrequencyHz) / 1e6;
            var highMhz = window.Targets.Max(t => t.FrequencyHz) / 1e6;
            _scanInfo = Loc.T($"Scansione {lowMhz:0.0000} – {highMhz:0.0000} MHz · {mine.Count} canali · ciclo {_cycle + 1}", $"Scanning {lowMhz:0.0000} – {highMhz:0.0000} MHz · {mine.Count} channels · cycle {_cycle + 1}");
            _current = null;
            Publish(false);

            if (_currentCenter != window.Center) await RetuneAndSettleAsync(stream, window.Center, token);

            var segments = new List<double[]>();
            for (var s = 0; s < MeasureSegments; s++)
            {
                var acc = new double[FftSize];
                for (var b = 0; b < SegmentBlocks; b += 2)
                {
                    await ReadBlockAsync(stream, token, 2 * FftSize);
                    AddPower(acc, 0); AddPower(acc, FftSize);
                }
                for (var i = 0; i < FftSize; i++) acc[i] /= SegmentBlocks;
                segments.Add(acc);
                if (_paused || _skipRequested) break;
            }

            var mean = new double[FftSize];
            foreach (var seg in segments) for (var i = 0; i < FftSize; i++) mean[i] += seg[i] / segments.Count;
            var noise = NoiseBinPower(mean);

            (ScanTarget Target, double Snr)? best = null;
            var strongest = double.NegativeInfinity;
            foreach (var t in mine)
            {
                var snr = ChannelSnrDb(segments, noise, t.FrequencyHz - window.Center, t.Mode);
                if (snr > strongest) { strongest = snr; }
                if (Verbose)
                {
                    var cls = snr < NoiseFloorDb ? Loc.T("nessun segnale", "no signal") : snr < SquelchOf(t) ? Loc.T("rumore", "noise") : Loc.T("segnale valido", "valid signal");
                    LogLine?.Invoke($"{t.FrequencyHz / 1e6:0.0000} MHz → {cls} ({snr:0.0} dB)");
                }
                if (snr < SquelchOf(t)) continue;
                var better = best == null
                    || (t.Priority && !best.Value.Target.Priority)
                    || (t.Priority == best.Value.Target.Priority && snr > best.Value.Snr);
                if (better) best = (t, snr);
            }
            // what the display shows while scanning: the strongest channel of this window
            _snr = strongest;
            _class = strongest < NoiseFloorDb ? SignalClass.None : SignalClass.Noise;
            if (best != null) _class = SignalClass.Valid;
            return best;
        }

        // ------------------------------------------------------------------ a hit
        private async Task<HitOutcome> HandleHitAsync(NetworkStream stream, ScanTarget target, double firstSnr, CancellationToken token)
        {
            _current = target;
            _snr = firstSnr;
            _class = SignalClass.Valid;
            _latched = ToneReport.Empty;
            SetState(ScannerState.Verifying, "VERIFYING");
            LogLine?.Invoke(Loc.T($"{target.FrequencyHz / 1e6:0.0000} MHz → segnale valido ({firstSnr:0.0} dB)", $"{target.FrequencyHz / 1e6:0.0000} MHz → valid signal ({firstSnr:0.0} dB)"));

            // tune exactly on the channel and see whether the signal really stays there
            await RetuneAndSettleAsync(stream, target.FrequencyHz, token);
            lock (_demod) { _demod.SetMode(target.Mode); _demod.SquelchOpen = false; }
            _tone.Reset();

            var confirmed = false;
            double smooth = -99;
            var confirmBlocks = (int)(ConfirmSeconds * SampleRate / BlockSamples);
            for (var i = 0; i < confirmBlocks && !token.IsCancellationRequested; i++)
            {
                await ReadBlockAsync(stream, token, BlockSamples);
                var snr = TunedSnr(target);
                smooth = smooth < -90 ? snr : 0.5 * smooth + 0.5 * snr;
                _snr = smooth;
                if (i >= 2 && smooth >= SquelchOf(target)) { confirmed = true; break; }
                if (_skipRequested) break;
            }
            if (!confirmed)
            {
                _class = smooth >= NoiseFloorDb ? SignalClass.Noise : SignalClass.None;
                LogLine?.Invoke(Loc.T($"{target.FrequencyHz / 1e6:0.0000} MHz → rumore, nessuna trasmissione ({smooth:0.0} dB)", $"{target.FrequencyHz / 1e6:0.0000} MHz → noise, no transmission ({smooth:0.0} dB)"));
                _skipUntil[target.FrequencyHz] = DateTime.UtcNow.AddSeconds(2);
                _skipRequested = false;
                _currentCenter = target.FrequencyHz;
                return HitOutcome.FalseAlarm;
            }

            // a memory with a CTCSS / DCS tone is listened to only when the transmission carries that tone (the audio stays muted while it is checked)
            if (!_toneScanMode && target.NeedsTone && target.Mode == DemodMode.Nfm && !await WaitForRequiredToneAsync(stream, target, token))
            {
                _skipUntil[target.FrequencyHz] = DateTime.UtcNow.AddSeconds(5);
                _skipRequested = false;
                _currentCenter = target.FrequencyHz;
                return HitOutcome.FalseAlarm;
            }
            var outcome = _toneScanMode
                ? await ToneScanReceiveAsync(stream, target, token)
                : await ReceiveAsync(stream, target, token);
            _currentCenter = -1; // the next window measurement retunes
            return outcome;
        }

        private static bool ToneMatches(ToneReport r, ScanTarget t) =>
            (t.RequiredCtcssHz is double c && r.CtcssHz is double h && Math.Abs(h - c) < 0.5)
            || (t.RequiredDcsCode is int d && (r.DcsCode == d || r.DcsAltCode == d));

        // another tone was confirmed and it is not the wanted one
        private static bool ToneConflicts(ToneReport r, ScanTarget t) =>
            !ToneMatches(r, t) && ((t.RequiredCtcssHz != null && r.CtcssHz != null) || (t.RequiredDcsCode != null && r.DcsCode != null) || (r.CtcssHz != null && t.RequiredDcsCode != null) || (r.DcsCode != null && t.RequiredCtcssHz != null));

        // Listens (muted) to the transmission on the tuned channel until the wanted tone is confirmed (true), a different tone is confirmed, the signal goes away or the time is up (false).
        private async Task<bool> WaitForRequiredToneAsync(NetworkStream stream, ScanTarget target, CancellationToken token)
        {
            _tone.Reset(); _latched = ToneReport.Empty;
            lock (_demod) { _demod.SquelchOpen = false; }
            var started = DateTime.UtcNow; var lastPresent = started; double smooth = _snr;
            var want = target.RequiredCtcssHz != null ? $"CTCSS {target.RequiredCtcssHz:0.0} Hz" : $"DCS {ToneTables.DcsText(target.RequiredDcsCode ?? 0)}";
            while (!token.IsCancellationRequested && (DateTime.UtcNow - started).TotalSeconds < 6.5)
            {
                await ReadBlockAsync(stream, token, BlockSamples);
                smooth = 0.7 * smooth + 0.3 * TunedSnr(target); _snr = smooth;
                if (smooth >= SquelchOf(target) - HysteresisDb) lastPresent = DateTime.UtcNow;
                else if ((DateTime.UtcNow - lastPresent).TotalMilliseconds > SignalLostMs) { LogLine?.Invoke(Loc.T($"{target.FrequencyHz / 1e6:0.0000} MHz → segnale sparito prima di riconoscere il tono", $"{target.FrequencyHz / 1e6:0.0000} MHz → signal gone before the tone was recognised")); return false; }
                if (_tone.Feed(_blockBuffer, BlockSamples))
                {
                    var r = _tone.Report; _latched = Merge(_latched, r);
                    if (ToneMatches(r, target)) { LogLine?.Invoke(Loc.T($"{target.FrequencyHz / 1e6:0.0000} MHz → tono {want} riconosciuto", $"{target.FrequencyHz / 1e6:0.0000} MHz → tone {want} recognised")); return true; }
                    if (ToneConflicts(r, target))
                    {
                        var got = r.CtcssHz != null ? r.CtcssText : "DCS " + r.DcsText;
                        LogLine?.Invoke(Loc.T($"{target.FrequencyHz / 1e6:0.0000} MHz → tono {got} invece di {want}: ignoro", $"{target.FrequencyHz / 1e6:0.0000} MHz → tone {got} instead of {want}: ignored")); return false;
                    }
                }
                if (_skipRequested) return false;
            }
            if (!token.IsCancellationRequested) LogLine?.Invoke(Loc.T($"{target.FrequencyHz / 1e6:0.0000} MHz → nessun tono {want}: ignoro", $"{target.FrequencyHz / 1e6:0.0000} MHz → no {want} tone: ignored"));
            return false;
        }

        // SNR of the channel the dongle is tuned on (the block in _blockBuffer, 4096 samples = two spectra).
        private double TunedSnr(ScanTarget t)
        {
            var acc = new double[FftSize];
            AddPower(acc, 0); AddPower(acc, FftSize);
            var noise = NoiseBinPower(acc);
            return ChannelSnrDb(new[] { acc }, noise, 0, t.Mode);
        }

        private async Task<HitOutcome> ReceiveAsync(NetworkStream stream, ScanTarget target, CancellationToken token)
        {
            var hit = new ScanHit
            {
                Id = Interlocked.Increment(ref _hitId), StartLocal = DateTime.Now, FrequencyHz = target.FrequencyHz,
                Name = target.Name, Mode = target.Mode,
            };
            var started = DateTime.UtcNow;
            hit.PeakSnrDb = _snr;
            _class = SignalClass.Transmission;
            SetState(ScannerState.Receiving, "SIGNAL DETECTED");
            LogLine?.Invoke($"STOP SCAN — {target.FrequencyHz / 1e6:0.0000} MHz — SIGNAL DETECTED");
            HitChanged?.Invoke(hit);
            lock (_demod) { _demod.SquelchOpen = true; }

            var lastPresent = DateTime.UtcNow;
            var resumeDeadline = DateTime.MinValue;
            var lastPriorityCheck = DateTime.UtcNow;
            var outcome = HitOutcome.Ended;
            double smooth = _snr;
            var lastToneKey = "";
            var pcmRate = 8000;

            var meas = new SDRCrew.Web.Services.SigId.SignalMeasurer(0); var measured = false;
            while (!token.IsCancellationRequested)
            {
                await ReadBlockAsync(stream, token, BlockSamples);
                if (!measured && HitMeasured != null)
                {
                    meas.Add(_blockBuffer, BlockSamples);
                    if (meas.SecondsCollected >= 3)
                    {
                        measured = true; var mm = meas; var h = hit;
                        _ = Task.Run(() => { try { var r = mm.Result(); if (r != null) HitMeasured?.Invoke(h, r); } catch { /* an extra, never allowed to disturb the scan */ } });
                    }
                }

                // audio
                if (_state == ScannerState.Receiving)
                {
                    lock (_demod) { _demod.RawTap = RawAudio != null ? _rawPcm : null; _demod.Process(_blockBuffer, BlockSamples, _pcm); pcmRate = _demod.CurrentOutputSampleRateHz; }
                    FlushRaw(pcmRate);
                    if (_pcm.Count >= pcmRate / 50)
                    {
                        var bytes = new byte[_pcm.Count * 2];
                        Buffer.BlockCopy(_pcm.ToArray(), 0, bytes, 0, bytes.Length);
                        _pcm.Clear();
                        Audio?.Invoke(bytes, pcmRate);
                    }
                }
                else { lock (_demod) { _pcm.Clear(); } }

                // tones (only meaningful while there is a signal)
                var present = smooth >= SquelchOf(target) - (_state == ScannerState.Receiving ? HysteresisDb : 0);
                if (present && target.Mode == DemodMode.Nfm)
                {
                    if (_tone.Feed(_blockBuffer, BlockSamples))
                    {
                        var r = _tone.Report;
                        _latched = Merge(_latched, r);
                        hit.CtcssHz = _latched.CtcssHz; hit.CtcssConfidence = _latched.CtcssConfidence;
                        hit.DcsCode = _latched.DcsCode; hit.DcsInverted = _latched.DcsInverted; hit.DcsConfidence = _latched.DcsConfidence;
                        var key = $"{_latched.CtcssHz}/{_latched.DcsCode}/{_latched.DcsInverted}";
                        if (key != lastToneKey)
                        {
                            lastToneKey = key;
                            if (_latched.CtcssHz != null) LogLine?.Invoke($"CTCSS DETECTED {_latched.CtcssText} (confidenza {_latched.CtcssConfidence:0}%)");
                            if (_latched.DcsCode != null) LogLine?.Invoke($"DCS DETECTED {_latched.DcsText} {(_latched.DcsInverted ? "INVERTED" : "NORMAL")} (confidenza {_latched.DcsConfidence:0}%)"
                                + (_latched.DcsAltCode != null ? $" — stessa forma d'onda di {_latched.DcsAltText}" : ""));
                            HitChanged?.Invoke(hit);
                        }
                    }
                }

                var snr = TunedSnr(target);
                smooth = 0.7 * smooth + 0.3 * snr;
                _snr = smooth;
                if (smooth > hit.PeakSnrDb) hit.PeakSnrDb = smooth;
                hit.DurationSeconds = (DateTime.UtcNow - started).TotalSeconds;

                var now = DateTime.UtcNow;
                if (present) lastPresent = now;

                if (_state == ScannerState.Receiving)
                {
                    if (!present && (now - lastPresent).TotalMilliseconds > SignalLostMs)
                    {
                        _class = SignalClass.Noise;
                        resumeDeadline = now.AddMilliseconds(ResumeDelayMs);
                        lock (_demod) { _demod.SquelchOpen = false; }
                        SetState(ScannerState.WaitResume, "SIGNAL LOST");
                    }
                }
                else if (_state == ScannerState.WaitResume)
                {
                    if (present)
                    {
                        // the carrier is back: it may be another station, so the tone is checked again before the audio is let through
                        if (target.NeedsTone && target.Mode == DemodMode.Nfm && !await WaitForRequiredToneAsync(stream, target, token)) { outcome = HitOutcome.Ended; break; }
                        _class = SignalClass.Transmission;
                        lock (_demod) { _demod.SquelchOpen = true; }
                        SetState(ScannerState.Receiving, "SIGNAL DETECTED");
                    }
                    else
                    {
                        _resumeCountdown = Math.Max(0, (resumeDeadline - now).TotalSeconds);
                        if (!_held && now >= resumeDeadline) { outcome = HitOutcome.Ended; break; }
                    }
                }

                if (_skipRequested)
                {
                    _skipRequested = false;
                    _skipUntil[target.FrequencyHz] = DateTime.UtcNow.AddSeconds(8);
                    outcome = HitOutcome.Skipped;
                    break;
                }

                // priority channels: look at them from time to time while listening to a normal channel
                if (!target.Priority && !_held && (now - lastPriorityCheck).TotalMilliseconds >= PriorityIntervalMs
                    && _windows.Any(w => w.Targets.Any(t => t.Priority)))
                {
                    lastPriorityCheck = now;
                    var p = await CheckPriorityAsync(stream, token);
                    if (p != null)
                    {
                        outcome = HitOutcome.SwitchedPriority;
                        EndHit(hit, started);
                        await HandleHitAsync(stream, p.Value.Target, p.Value.Snr, token);
                        return outcome;
                    }
                    // nothing there: back to the channel we were listening to
                    await RetuneAndSettleAsync(stream, target.FrequencyHz, token);
                    lock (_demod) { _demod.SetMode(target.Mode); _demod.SquelchOpen = _state == ScannerState.Receiving; }
                    _tone.Reset();
                    smooth = SquelchOf(target); // re-measured within a few blocks
                    lastPresent = DateTime.UtcNow;
                }

                Publish(false);
            }

            EndHit(hit, started);
            if (outcome == HitOutcome.Ended) LogLine?.Invoke(Loc.T($"RESUME SCAN — trasmissione terminata su {target.FrequencyHz / 1e6:0.0000} MHz", $"RESUME SCAN — transmission ended on {target.FrequencyHz / 1e6:0.0000} MHz"));
            _class = SignalClass.None;
            _held = false;
            SetState(ScannerState.Scanning, IdleText);
            return outcome;
        }

        private void EndHit(ScanHit hit, DateTime started)
        {
            hit.DurationSeconds = (DateTime.UtcNow - started).TotalSeconds;
            hit.Ended = true;
            HitChanged?.Invoke(hit);
        }

        private async Task<(ScanTarget Target, double Snr)?> CheckPriorityAsync(NetworkStream stream, CancellationToken token)
        {
            foreach (var pw in _windows.Where(w => w.Targets.Any(t => t.Priority)))
            {
                var res = await MeasureWindowAsync(stream, pw, priorityOnly: true, token);
                if (res != null) return res;
            }
            return null;
        }

        // Keeps what was found earlier in the same transmission unless the analyser now confirms something else.
        private static ToneReport Merge(ToneReport latched, ToneReport now) => now with
        {
            CtcssHz = now.CtcssHz ?? latched.CtcssHz,
            CtcssConfidence = now.CtcssHz != null ? now.CtcssConfidence : latched.CtcssConfidence,
            CtcssLevelHz = now.CtcssHz != null ? now.CtcssLevelHz : latched.CtcssLevelHz,
            DcsCode = now.DcsCode ?? latched.DcsCode,
            DcsInverted = now.DcsCode != null ? now.DcsInverted : latched.DcsInverted,
            DcsConfidence = now.DcsCode != null ? now.DcsConfidence : latched.DcsConfidence,
            DcsLevelHz = now.DcsCode != null ? now.DcsLevelHz : latched.DcsLevelHz,
            DcsAltCode = now.DcsCode != null ? now.DcsAltCode : latched.DcsAltCode,
            DcsAltInverted = now.DcsCode != null ? now.DcsAltInverted : latched.DcsAltInverted,
        };

        // ------------------------------------------------------------------ tone scan
        // Waits on the channel for a transmission and analyses it until CTCSS or DCS is confirmed, or enough signal was
        // analysed to say there is none.
        private async Task<HitOutcome> ToneScanReceiveAsync(NetworkStream stream, ScanTarget target, CancellationToken token)
        {
            const double GiveUpSeconds = 9.0;
            _class = SignalClass.Transmission;
            SetState(ScannerState.Receiving, "TONE SCAN: ANALYSING");
            lock (_demod) { _demod.SquelchOpen = true; }
            double smooth = _snr, peak = _snr;
            var lastPresent = DateTime.UtcNow;
            var pcmRate = 8000;

            while (!token.IsCancellationRequested)
            {
                await ReadBlockAsync(stream, token, BlockSamples);
                lock (_demod) { _demod.RawTap = RawAudio != null ? _rawPcm : null; _demod.Process(_blockBuffer, BlockSamples, _pcm); pcmRate = _demod.CurrentOutputSampleRateHz; }
                    FlushRaw(pcmRate);
                if (_pcm.Count >= pcmRate / 50)
                {
                    var bytes = new byte[_pcm.Count * 2];
                    Buffer.BlockCopy(_pcm.ToArray(), 0, bytes, 0, bytes.Length);
                    _pcm.Clear();
                    Audio?.Invoke(bytes, pcmRate);
                }

                var present = smooth >= SquelchOf(target) - HysteresisDb;
                if (present) { _tone.Feed(_blockBuffer, BlockSamples); _latched = Merge(_latched, _tone.Report); }

                smooth = 0.7 * smooth + 0.3 * TunedSnr(target);
                _snr = smooth;
                peak = Math.Max(peak, smooth);
                if (present) lastPresent = DateTime.UtcNow;

                if (_tone.AnalyzedSeconds >= 3 && (_latched.CtcssHz != null || _latched.DcsCode != null))
                {
                    // give the other family a moment (a CTCSS+DCS mix is not a thing, but confirm the winner over one more look)
                    await Task.Delay(0);
                    return FinishToneScan(target, true, peak);
                }
                if (_tone.AnalyzedSeconds >= GiveUpSeconds)
                    return FinishToneScan(target, true, peak);

                if (!present && (DateTime.UtcNow - lastPresent).TotalMilliseconds > SignalLostMs)
                {
                    // the transmission ended before there was enough signal to conclude: wait for the next one
                    lock (_demod) { _demod.SquelchOpen = false; }
                    SetState(ScannerState.Verifying, "TONE SCAN: WAITING FOR TRANSMISSION");
                    _class = SignalClass.None;
                    _tone.Reset();
                    _latched = ToneReport.Empty;
                    await WaitForSignalAsync(stream, target, token);
                    if (token.IsCancellationRequested) return HitOutcome.ToneScanDone;
                    lock (_demod) { _demod.SquelchOpen = true; }
                    _class = SignalClass.Transmission;
                    SetState(ScannerState.Receiving, "TONE SCAN: ANALYSING");
                    smooth = SquelchOf(target) + 1;
                    lastPresent = DateTime.UtcNow;
                }
                Publish(false);
            }
            return HitOutcome.ToneScanDone;
        }

        private async Task WaitForSignalAsync(NetworkStream stream, ScanTarget target, CancellationToken token)
        {
            double smooth = -99;
            var run = 0;
            while (!token.IsCancellationRequested)
            {
                await ReadBlockAsync(stream, token, BlockSamples);
                var snr = TunedSnr(target);
                smooth = smooth < -90 ? snr : 0.6 * smooth + 0.4 * snr;
                _snr = smooth;
                _class = smooth >= SquelchOf(target) ? SignalClass.Valid : smooth >= NoiseFloorDb ? SignalClass.Noise : SignalClass.None;
                run = smooth >= SquelchOf(target) ? run + 1 : 0;
                if (run >= 60) return; // ~120 ms above the squelch
                Publish(false);
            }
        }

        private HitOutcome FinishToneScan(ScanTarget target, bool signal, double peakSnr)
        {
            var result = new ToneScanResult(target.FrequencyHz, signal, _latched with { AnalyzedSeconds = _tone.AnalyzedSeconds }, peakSnr, _tone.AnalyzedSeconds);
            ToneScanFinished?.Invoke(result);
            SetState(ScannerState.Stopped, "TONE SCAN: DONE");
            return HitOutcome.ToneScanDone;
        }

        // ------------------------------------------------------------------ status
        private void SetState(ScannerState state, string text)
        {
            _state = state;
            _stateText = _held && state is ScannerState.Receiving or ScannerState.WaitResume or ScannerState.Verifying ? text + " · HOLD" : text;
            Publish(true);
        }

        private void Publish(bool force)
        {
            var now = DateTime.UtcNow;
            if (!force && (now - _lastStatus).TotalMilliseconds < 100) return;
            _lastStatus = now;
            var t = _current;
            var tones = _state is ScannerState.Receiving or ScannerState.WaitResume ? _latched : ToneReport.Empty;
            StatusChanged?.Invoke(new ScannerStatus(
                _state, _stateText, t?.FrequencyHz ?? 0, t?.Name ?? "", t?.Mode ?? DemodMode.Nfm, t?.MemoryNumber,
                _snr, _class, _held, tones with { AnalyzedSeconds = _tone.AnalyzedSeconds }, _scanInfo, _resumeCountdown, _toneScanMode, t?.Priority ?? false));
        }
    }
}
