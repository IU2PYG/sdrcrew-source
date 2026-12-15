using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Models.Dab;

namespace SDRCrew.Web.Services.Dab
{
    // "Prima sintonizzazione": the one operation behind the DAB tab's setup button. Two phases:
    //   A. CALIBRATION - measure the dongle's crystal error (ppm) on a good ensemble found while walking Band III from
    //      0 ppm, and VERIFY it by actually decoding with that correction. The error belongs to the dongle, not to the
    //      channel, so any decent ensemble gives the same figure.
    //   B. STATIONS - walk the whole of Band III again, now with the calibrated ppm, and for every channel that resolves
    //      an ensemble read its station list into the persistent catalog.
    //
    // History that still shapes the code (earlier rounds, all verified live):
    // - Round 40: channels are triaged by a REAL decode (same DabEngine as the live module), never by spectrum shape.
    // - Round 51: channels are compared on fibsOk sampled over a fixed window AFTER the ensemble label resolved, and every
    //   channel of a sweep is probed with the SAME fixed ppm (updating it mid-sweep suppressed the coarse-shift search).
    // - 2026-10-01 (1): a probe's frequency offset is what is LEFT after the ppm in force was applied, so a saved ppm of 77
    //   gave a "measured" 0 and the correct value was overwritten. Phase A therefore starts from 0 and measures
    //   (applied + residual) from scratch.
    // - 2026-10-01 (2): the first version read the offset ONCE (last frame) and treated "no candidate decodes" as success.
    //   In the real app it measured 98 ppm on a dongle that needs 77, nothing decoded afterwards, and the station list was
    //   wiped. Now the measurement is the MEDIAN of many readings (unstable ones are discarded), a value is only accepted
    //   after decoding with it works, and a run that finds nothing never touches the saved ppm or the station list.
    public class DabChannelScanner
    {
        // How long to wait for an ensemble to resolve before giving up on a channel. Every working channel resolved its
        // ensemble within 10 s of tuning; 15 s leaves margin for a slower lock on a weaker signal.
        private const int PerChannelTimeoutSeconds = 15;
        // Most of a 38-channel sweep is empty spectrum. DabEngine.SyncLocked (OFDM frame sync alone) goes true long before
        // the FIC resolves an ensemble label, so a channel that has not even synced by now almost certainly has nothing.
        private const int FastFailSeconds = 5;
        // A channel where the quick check DID see a frame structure (a null symbol) is likely a real, if weak, multiplex: a
        // weak one has been seen needing up to ~6 s to lock, so it gets longer than a channel with no such evidence. Raised
        // from 7 to 10 (2026-10-09, after a real user report of fewer stations than other DAB apps find: with only 1 s of
        // margin over that observed 6 s worst case, a slightly weaker-but-still-decodable multiplex could get cut off).
        private const int PrefilteredFastFailSeconds = 10;
        // FIBs that must have decoded for "seen but not resolved" to mean a real marginal signal: a stray one or two pass by chance on noise.
        private const int WeakMinFibs = 6;
        private const int AmbiguousFastFailSeconds = 6;
        private const int NoFibGiveUpSeconds = 7;
        // Once the ensemble label resolves, keep sampling this long (capped by PerChannelTimeoutSeconds) before reading
        // the final fibsOk used to compare channels (round 51).
        private const int PostResolveSampleSeconds = 5;
        // A multiplex whose FIC only decodes now and then lists its stations but cannot play them: the FIC is the best protected part of the
        // signal, the audio needs a clearly better link (7C, FIB 17-37 %, never played; good ones are 77-100 %). It is measured over
        // this window after the ensemble resolves and a multiplex below the ratio is dropped from the sweep instead of listed.
        private const int QualityWindowSeconds = 3;
        public const int DefaultMinListenablePercent = 65;
        /// <summary>Percent of FIC blocks a multiplex must decode to be kept (set by the DAB tab before a scan).</summary>
        public int MinListenablePercent { get; set; } = DefaultMinListenablePercent;
        private double MinListenableFibRatio => Math.Clamp(MinListenablePercent, 0, 100) / 100.0;
        private const int MinQualityFibs = 60;
        // Phase A only trusts the offset of an ensemble whose fibsOk over that window reaches this.
        private const int StrongEnsembleFibs = 500;
        // Offset readings needed for a median, and the largest spread (interquartile range) still considered stable:
        // 150 Hz is under 1 ppm at Band III.
        private const int MinOffsetSamples = 6;
        private const double MaxOffsetIqrHz = 150;
        // Extra attempts for a multiplex that is already in the saved list but was not heard in this sweep.
        // Hollow depth (dB, see DabChannelPrefilter) from which a channel that decoded nothing is worth the off-centre tries below.
        // hollow depth (dB) below which a channel gets the shorter wait: leakage from a neighbour, not a clear multiplex
        private const double HiddenNullDepthDb = 2.5;
        private const double ClearNullDepthDb = 5.0;
        // A multiplex whose gain loop settled at or below this (dB) is a very strong signal; channels within NeighbourDistanceHz of it
        // can be hidden by it. (Band III blocks are 1.712 MHz apart.)
        private const double StrongNeighbourGainDb = 38;
        private const long NeighbourDistanceHz = 2_000_000;
        // Tuning offsets tried for such a channel: away from a strong neighbour above / below. The engine's frequency search is
        // centred on the offset, so the correction is digital and automatic.
        private static readonly int[] TuneOffsetsHz = { -100_000, 100_000 };
        // Gains for the retries of a channel that was seen but not resolved: the software AGC again, then fixed values either side.
        private static readonly int?[] RetryGains = { null, 386 };
        // This many probes in a row failing at the device level (connection refused, stream error) mean the dongle has stopped
        // answering: the sweep stops, because whatever it would conclude from the rest is noise.
        private const int MaxConsecutiveDeviceErrors = 3;
        // How many resolved channels phase A will try before giving up on measuring the ppm.
        private const int MaxCalibrationCandidates = 4;
        // A ppm is "verified" when decoding with it, in steady state, succeeds at least this often. The scores are
        // bimodal: a wrong correction (an alias of the right one, or another dongle's value) decodes NOTHING (0.00), while
        // the right one and its +-3 ppm neighbours score 0.77-1.00 from run to run on the same antenna, so 0.5 separates
        // them with a wide margin on both sides (0.9 rejected the correct 77 ppm at 0.88 in a live test).
        private const double VerifyMinScore = 0.5;
        private const int VerifyWarmupSeconds = 3;
        private const int VerifySampleSeconds = 5;
        // After an ensemble label resolves, the station labels (FIG 1) follow within about half a second in nearly every
        // read (21, 19, 19, 24 stations), but one read in ~15 delivered only 15 of 19. Keep reading until the list has not
        // grown for this long, but never longer than the cap.
        private const double ServiceQuietSeconds = 4.0;
        private const double WeakServiceQuietSeconds = 9.0;
        private const int StrongFibs = 100;   // FIBs decoded so far, from which the multiplex counts as strong for the quiet time
        private const int ServiceCollectMaxSeconds = 20;
        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
        // Brief pause between probes so the previous engine's socket is fully closed before the next one connects
        // (the dongle itself stays open in RtlTcpHub the whole time).
        private static readonly TimeSpan DeviceReleaseSettle = TimeSpan.FromMilliseconds(300);

        private readonly DabSettingsStore _settingsStore;

        public event Action<int>? PpmCalibrated;                              // verified ppm, already persisted
        public event Action<int>? CalibrateStarted;                           // total channel count (always 38, Band III)
        public event Action<string, long, int, int>? CalibrateSearching;      // phase A: label, freqHz, index, total
        public event Action<int, int, int>? CalibrateRefining;                // phase A: ppm being verified, attempt, attempts allowed
        public event Action<string, long, int, int>? CalibrateTuning;         // phase B: label, freqHz, index, total
        public event Action<string, string?>? CalibrateCollecting;            // phase B: channelLabel, ensembleLabel (reading its stations)
        public event Action<bool, string?, string?, int?>? CalibrateFinished; // success, calibration channel, its ensemble, verified ppm
        public event Action<string>? CalibrateFailed;
        public event Action? DongleUnstable;                                  // the dongle misbehaved: nothing was changed

        /// <summary>Every ensemble heard on every channel with its stations, kept across restarts.</summary>
        public DabStationCatalog Catalog { get; } = new();

        public bool IsRunning { get; private set; }
        public bool IsCalibrating => IsRunning;
        public int DeviceIndex { get; private set; }
        private CancellationTokenSource? _cts;
        private int _consecutiveDeviceErrors;
        private int _deviceErrorsInRun;

        private sealed record ProbeResult(bool Resolved, string? EnsembleLabel, int FibsOk, int MeasuredPpm, bool StableMeasurement, bool Synced = false, double? NullDepthDb = null, double GainDb = 0, bool NoSignal = false, bool TooWeak = false)
        {
            // A real but marginal signal: some FIBs decoded, yet the ensemble never resolved within the time limit.
            // Noise decodes none, so this is what distinguishes "worth a second try" from an empty channel.
            public bool Weak => !Resolved && !TooWeak && FibsOk >= WeakMinFibs;
            // The frame structure was seen (OFDM sync) but the ensemble never resolved: typical of a front end that is overloaded or
            // starved at the gain in use - worth another try at a different gain.
            public bool SyncedOnly => !Resolved && !TooWeak && Synced;
        }

        public DabChannelScanner(DabSettingsStore settingsStore)
        {
            _settingsStore = settingsStore;
        }

        public void StartCalibrate(int deviceIndex)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Un'operazione DAB è già in corso.", "A DAB operation is already in progress."));
            DeviceIndex = deviceIndex;
            IsRunning = true;
            _consecutiveDeviceErrors = 0;
            _deviceErrorsInRun = 0;
            _cts = new CancellationTokenSource();
            DabSetupLog.Begin($"Prima sintonizzazione DAB: dongle #{deviceIndex}, ppm salvato {_settingsStore.Load().SeedPpmCorrection}, " +
                $"{Catalog.GetAll().Count} multiplex già in elenco, dongle servito dal hub interno");
            CalibrateStarted?.Invoke(DabChannelTable.BandIII.Count);
            _ = RunAsync(deviceIndex, DabChannelTable.BandIII, _cts.Token);
        }

        public void Stop() => _cts?.Cancel();

        private async Task RunAsync(int deviceIndex, IReadOnlyList<(string Label, long FrequencyHz)> channels, CancellationToken token)
        {
            try
            {
                // Open (or reopen) the dongle first: a tuner that does not initialise is refused here, before anything is
                // measured, with nothing saved or changed.
                await RtlTcpHub.Instance.EnsureAsync(deviceIndex);

                var settings = _settingsStore.Load();
                var savedPpm = settings.SeedPpmCorrection;

                // Multiplexes already in the saved list: always probed in full (the quick check never gets to rule them out)
                // and, on a re-run, tried first for the calibration, strongest first - so the setup does not have to walk
                // the empty low channels again just to find something to calibrate on.
                var knownEnsembles = Catalog.GetAll();
                var knownChannels = new HashSet<string>(knownEnsembles.Select(e => e.ChannelLabel));
                var phaseAOrder = knownEnsembles.OrderByDescending(e => e.FibsOk)
                    .Select(e => channels.First(c => c.Label == e.ChannelLabel))
                    .Concat(channels.Where(c => !knownChannels.Contains(c.Label)))
                    .ToList();

                // ---------------- phase A: calibration (measure from 0 ppm, then verify by decoding) ----------------
                var settledInA = new HashSet<string>();               // channels phase A already dealt with (resolved with stations, or empty)
                var heardGainDb = new Dictionary<string, double>();   // where the gain control settled: low = very strong signal
                int? verifiedPpm = null;
                string? calChannel = null;
                string? calEnsemble = null;
                var attempts = 0;
                var index = 0;
                foreach (var (label, frequencyHz) in phaseAOrder)
                {
                    index++;
                    if (token.IsCancellationRequested) break;
                    CalibrateSearching?.Invoke(label, frequencyHz, index, channels.Count);

                    // What this walk learns is kept for phase B: the stations of every multiplex it resolves (read here, at ppm 0 - decoding
                    // is fine without the correction, only the offset measurement needs it) and the channels the quick check found empty
                    // (no null symbol is true at any ppm). Phase B then skips them instead of walking the same channels again.
                    var probe = await ProbeAsync(deviceIndex, label, frequencyHz, seedPpm: 0, collectServices: true,
                        prefilter: !knownChannels.Contains(label), compareWindow: true, patient: knownChannels.Contains(label), token);
                    if (probe.Resolved) { settledInA.Add(label); heardGainDb[label] = probe.GainDb; }
                    else if (probe.NoSignal || probe.TooWeak) settledInA.Add(label);
                    // Only a strong ensemble with a stable offset is worth measuring on.
                    if (!probe.Resolved || probe.FibsOk < StrongEnsembleFibs || !probe.StableMeasurement) continue;

                    attempts++;
                    CalibrateRefining?.Invoke(probe.MeasuredPpm, attempts, MaxCalibrationCandidates);
                    if (await VerifyPpmAsync(deviceIndex, frequencyHz, label, probe.MeasuredPpm, token))
                    {
                        verifiedPpm = probe.MeasuredPpm;
                        calChannel = label;
                        calEnsemble = probe.EnsembleLabel;
                        break;
                    }
                    Console.WriteLine($"[DAB calibrate] {label}: measured {probe.MeasuredPpm} ppm did not decode - trying another channel");
                    if (attempts >= MaxCalibrationCandidates) break;
                }
                token.ThrowIfCancellationRequested();

                // Nothing measurable: fall back to the ppm already saved, but only if it really decodes here. (A saved value
                // is never replaced by a guess, and never kept blindly either.)
                if (verifiedPpm == null && savedPpm != 0)
                {
                    var strongest = await FindAnyEnsembleAsync(deviceIndex, channels, savedPpm, token);
                    if (strongest is { } s && await VerifyPpmAsync(deviceIndex, s.FrequencyHz, s.Label, savedPpm, token))
                    {
                        verifiedPpm = savedPpm;
                        calChannel = s.Label;
                        calEnsemble = s.Ensemble;
                    }
                }
                token.ThrowIfCancellationRequested();

                if (verifiedPpm == null)
                {
                    Console.WriteLine("[DAB calibrate] no verified ppm: saved ppm and station list left untouched");
                    CalibrateFinished?.Invoke(false, null, null, null);
                    return;
                }

                var ppm = verifiedPpm.Value;
                if (settings.SeedPpmCorrection != ppm)
                {
                    settings.SeedPpmCorrection = ppm;
                    _settingsStore.Save(settings);
                }
                PpmCalibrated?.Invoke(ppm);

                // ---------------- phase B: stations (all channels, verified ppm) ----------------
                var heardChannels = new List<string>(settledInA.Where(l => heardGainDb.ContainsKey(l)));
                index = 0;
                foreach (var (label, frequencyHz) in channels)
                {
                    index++;
                    if (token.IsCancellationRequested) break;
                    CalibrateTuning?.Invoke(label, frequencyHz, index, channels.Count);
                    if (settledInA.Contains(label)) continue;

                    var rememberedOffset = Catalog.TuneOffsetFor(label);
                    var probe = await ProbeAsync(deviceIndex, label, frequencyHz, seedPpm: ppm, collectServices: true,
                        prefilter: !knownChannels.Contains(label), compareWindow: false, patient: knownChannels.Contains(label), token,
                        tuneOffsetHz: rememberedOffset);
                    // Some FIBs decoded but the ensemble never resolved: a real, marginal signal, hit-or-miss from one attempt to the next.
                    // One more try (a bare "frame sync" is NOT enough: noise on an empty channel regularly fakes one, and each try costs
                    // up to 15 s - a marginal multiplex used to get five of them, 75 s for a single channel).
                    if (probe.Weak)
                        probe = await ProbeAsync(deviceIndex, label, frequencyHz, seedPpm: ppm, collectServices: true, prefilter: false, compareWindow: false, patient: true, token, tuneOffsetHz: rememberedOffset);
                    if (probe.Resolved) { heardChannels.Add(label); heardGainDb[label] = probe.GainDb; }
                }
                token.ThrowIfCancellationRequested();

                // A strong multiplex overloads the receiver for the channels next to it: the weak one beside it (the Rai on 7C beside the very
                // strong 7D) shows no null symbol at all at the gain the loop picked, so it looked empty. Such channels are tried again
                // tuned 100 kHz away from the strong neighbour (the engine corrects that digitally).
                foreach (var (label, frequencyHz) in channels)
                {
                    token.ThrowIfCancellationRequested();
                    if (heardChannels.Contains(label)) continue;
                    var offsets = new List<int>();
                    foreach (var (nLabel, nGain) in heardGainDb)
                    {
                        if (nGain > StrongNeighbourGainDb) continue;
                        var nFreq = channels.First(c => c.Label == nLabel).FrequencyHz;
                        var distance = nFreq - frequencyHz;
                        if (Math.Abs(distance) > NeighbourDistanceHz || distance == 0) continue;
                        var away = distance > 0 ? -100_000 : 100_000;      // neighbour above -> tune lower, and the other way round
                        if (!offsets.Contains(away)) offsets.Add(away);
                    }
                    foreach (var offset in offsets)
                    {
                        CalibrateTuning?.Invoke(label, frequencyHz, channels.Count, channels.Count);
                        Console.WriteLine($"[DAB calibrate] {label}: next to a strong multiplex, trying tuned {offset / 1000} kHz away");
                        var probe = await ProbeAsync(deviceIndex, label, frequencyHz, seedPpm: ppm, collectServices: true, prefilter: true, compareWindow: false, patient: false, token, tuneOffsetHz: offset);
                        // a clear hollow (7C at -100 kHz reads 6-14 dB) or real FIBs deserve the full time; leakage from the neighbour does not
                        if (!probe.Resolved && (probe.Weak || probe.NullDepthDb is >= ClearNullDepthDb))
                            probe = await ProbeAsync(deviceIndex, label, frequencyHz, seedPpm: ppm, collectServices: true, prefilter: false, compareWindow: false, patient: true, token, tuneOffsetHz: offset);
                        if (probe.Resolved) { heardChannels.Add(label); heardGainDb[label] = probe.GainDb; break; }
                    }
                }
                token.ThrowIfCancellationRequested();

                // Multiplexes already in the list but not heard in this pass: a marginal signal can miss a single attempt (a
                // known multiplex was missed in one sweep and found in the next, same antenna), so each gets extra tries
                // before it is written off.
                foreach (var known in Catalog.GetAll().Select(e => e.ChannelLabel).Where(l => !heardChannels.Contains(l)).ToList())
                {
                    token.ThrowIfCancellationRequested();
                    var (label, frequencyHz) = channels.First(c => c.Label == known);
                    CalibrateTuning?.Invoke(label, frequencyHz, channels.Count, channels.Count);
                    // the offset that worked last time first, then the usual one, then off-centre either way
                    var remembered = Catalog.TuneOffsetFor(known);
                    var knownAttempts = new List<(int? Gain, int Offset)> { (null, remembered), (386, remembered) };
                    foreach (var o in new[] { 0 }.Concat(TuneOffsetsHz).Where(o => o != remembered)) knownAttempts.Add((null, o));
                    foreach (var (gain, offset) in knownAttempts)
                    {
                        var probe = await ProbeAsync(deviceIndex, label, frequencyHz, seedPpm: ppm, collectServices: true, prefilter: false, compareWindow: false, patient: true, token, gain, offset);
                        if (probe.Resolved) { heardChannels.Add(label); break; }
                        if (probe.TooWeak) break;      // heard, and measured too weak to play: more tries would only repeat that
                        if (!probe.Weak && probe.FibsOk < WeakMinFibs) break;   // not even a marginal signal: the other gains/offsets would not change that
                    }
                }
                token.ThrowIfCancellationRequested();

                // A complete sweep that heard something: channels where nothing resolved even after those retries no longer
                // belong in the list. One that heard nothing at all says more about the antenna than about the multiplexes,
                // so the saved list is kept as it was.
                // Likewise nothing is removed after a run that had device errors: a missing multiplex then says nothing.
                if (heardChannels.Count > 0 && _deviceErrorsInRun == 0) Catalog.RemoveExcept(heardChannels);

                CalibrateFinished?.Invoke(true, calChannel, calEnsemble, ppm);
            }
            catch (OperationCanceledException) { Console.WriteLine("[DAB calibrate] interrotta dall'utente"); }
            catch (DongleUnstableException ex)
            {
                Console.WriteLine("[DAB calibrate] dongle unstable: " + ex.Message);
                DongleUnstable?.Invoke();
            }
            catch (Exception ex)
            {
                Console.WriteLine("[DAB calibrate] ERRORE: " + ex);
                CalibrateFailed?.Invoke(ex.Message);
            }
            finally
            {
                IsRunning = false;
                DabSetupLog.End();
            }
        }

        // Walks Band III with the given ppm until a strong ensemble resolves (used only to verify a saved ppm).
        private async Task<(string Label, long FrequencyHz, string? Ensemble)?> FindAnyEnsembleAsync(
            int deviceIndex, IReadOnlyList<(string Label, long FrequencyHz)> channels, int ppm, CancellationToken token)
        {
            var index = 0;
            foreach (var (label, frequencyHz) in channels)
            {
                index++;
                if (token.IsCancellationRequested) break;
                CalibrateSearching?.Invoke(label, frequencyHz, index, channels.Count);
                var probe = await ProbeAsync(deviceIndex, label, frequencyHz, seedPpm: ppm, collectServices: false, prefilter: true, compareWindow: true, patient: false, token);
                if (probe.Resolved && probe.FibsOk >= StrongEnsembleFibs) return (label, frequencyHz, probe.EnsembleLabel);
            }
            return null;
        }

        // One bounded real decode attempt of one channel with the given ppm; optionally reads and stores its station list.
        //
        // prefilter: let the engine look for the null symbol in its first samples (see DabChannelPrefilter) and drop the
        // channel after ~1 s when there is none, instead of waiting out the full lock acquisition. compareWindow: keep sampling PostResolveSampleSeconds after the ensemble resolves, so fibsOk is comparable
        // across channels (phase A only; the station sweep has no use for it).
        // patient: a channel that is EXPECTED to carry a multiplex (it is in the saved list, or was just heard) gets the whole
        // time limit instead of the quick "no frame sync after a few seconds" exit, because a weak multiplex can need longer
        // than that to lock and would otherwise be written off after a single unlucky attempt.
        private async Task<ProbeResult> ProbeAsync(int deviceIndex, string label, long frequencyHz, int seedPpm, bool collectServices,
            bool prefilter, bool compareWindow, bool patient, CancellationToken token, int? fixedGainTenthsDb = null, int tuneOffsetHz = 0)
        {
            // A private, silent broadcaster: this probe engine's per-frame status must NOT reach the real DAB tab, which
            // would otherwise flicker through every scanned channel as if it were the user's session.
            using var engine = new DabEngine(new EventBroadcaster()) { CheckForNullSymbolFirst = prefilter, TuneOffsetHz = tuneOffsetHz };
            string? ensembleLabel = null;
            var fibsOk = 0;
            var measuredPpm = 0;
            var stable = false;
            var resolved = false;
            var tooWeak = false;
            int okAtResolve = 0, failedAtResolve = 0;
            var deviceError = false;
            var offsets = new List<double>();
            double? syncAfter = null, resolveAfter = null;
            try
            {
                // gain: the software AGC by default (a fixed 49.6 dB overloaded strong multiplexes and the tuner's own AGC is unreliable);
                // a fixed value only for the retries of a channel that synced without ever resolving its ensemble
                if (fixedGainTenthsDb is { } fixedGain) await engine.StartAsync(deviceIndex, frequencyHz, label, seedPpmCorrection: seedPpm, gainAuto: false, gainTenthsDb: fixedGain);
                else await engine.StartAsync(deviceIndex, frequencyHz, label, seedPpmCorrection: seedPpm, gainAuto: true);
                var start = DateTime.UtcNow;
                var deadline = start + TimeSpan.FromSeconds(PerChannelTimeoutSeconds);
                var fastFailDeadline = start + TimeSpan.FromSeconds(prefilter ? PrefilteredFastFailSeconds : FastFailSeconds);
                DateTime? resolvedAt = null;
                while (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(PollInterval, token);
                    // Nothing but noise here: no frame structure at all. Give up now rather than at the fast-fail deadline.
                    if (prefilter && engine.NoNullSymbol)
                    {
                        Console.WriteLine($"[DAB calibrate] {label} no null symbol ({engine.NullSymbolDepthDb:F1} dB) - skipped after {(DateTime.UtcNow - start).TotalSeconds:F1} s");
                        break;
                    }
                    // A hollow of 1.5-2.5 dB is as likely a neighbour's leakage as a weak multiplex: give it less time than a clear one
                    if (prefilter && !resolved && engine.NullSymbolDepthDb is < HiddenNullDepthDb && fastFailDeadline > start + TimeSpan.FromSeconds(AmbiguousFastFailSeconds))
                        fastFailDeadline = start + TimeSpan.FromSeconds(AmbiguousFastFailSeconds);
                    // a hollow that is not clear (under 5 dB) and not a single FIB after 7 s: a neighbour's leakage, not a multiplex
                    if (prefilter && !resolved && !patient && engine.FibsOk == 0 && engine.NullSymbolDepthDb is < ClearNullDepthDb && DateTime.UtcNow >= start + TimeSpan.FromSeconds(NoFibGiveUpSeconds)) break;
                    if (syncAfter == null && engine.SyncLocked) syncAfter = (DateTime.UtcNow - start).TotalSeconds;
                    if (!string.IsNullOrEmpty(engine.Ensemble.Label))
                    {
                        ensembleLabel = engine.Ensemble.Label;
                        if (!resolved) { resolved = true; resolvedAt = DateTime.UtcNow; resolveAfter = (DateTime.UtcNow - start).TotalSeconds; okAtResolve = engine.FibsOk; failedAtResolve = engine.FibsFailed; }
                    }
                    // Once the ensemble is resolved the engine is locked: every poll adds a reading of the offset left
                    // after the correction in force. The median of these, not one reading, is the measurement.
                    if (resolved && engine.SyncLocked) offsets.Add(engine.LastFrequencyOffsetHz);
                    // Fixed sampling window after resolution (round 51), so every channel is compared fairly.
                    if (resolved && DateTime.UtcNow >= resolvedAt!.Value.AddSeconds(compareWindow ? PostResolveSampleSeconds : QualityWindowSeconds)) break;
                    // No frame sync at all yet, well past the time a real signal takes to acquire it: empty spectrum.
                    if (!resolved && !patient && !engine.SyncLocked && DateTime.UtcNow >= fastFailDeadline) break;
                }
                fibsOk = engine.FibsOk;
                if (resolved)
                {
                    var okDelta = engine.FibsOk - okAtResolve;
                    var total = okDelta + (engine.FibsFailed - failedAtResolve);
                    if (total >= MinQualityFibs && okDelta < MinListenableFibRatio * total)
                    {
                        tooWeak = true;
                        Console.WriteLine($"[DAB calibrate] {label}: segnale troppo debole per l'ascolto (FIB {okDelta}/{total} = {100.0 * okDelta / total:F0}%), scartato");
                    }
                }
                if (syncAfter != null || resolved)
                    Console.WriteLine($"[DAB calibrate] {label} timing: sync after {syncAfter?.ToString("F1") ?? "-"} s, ensemble after {resolveAfter?.ToString("F1") ?? "-"} s, fibsOk={fibsOk} (ppm {seedPpm})");

                if (resolved && !tooWeak)
                {
                    if (offsets.Count >= MinOffsetSamples)
                    {
                        offsets.Sort();
                        var median = offsets[offsets.Count / 2];
                        var iqr = offsets[offsets.Count * 3 / 4] - offsets[offsets.Count / 4];
                        stable = iqr <= MaxOffsetIqrHz;
                        // Crystal error of this dongle, measured on a known-frequency signal (the Band III raster is the same
                        // fixed table worldwide). The offset is what is LEFT after the correction applied during this probe,
                        // so the full correction is that applied value plus the residual one. Sign convention shared with
                        // DabEngine.UpdatePpmCorrection.
                        measuredPpm = engine.AppliedPpmCorrection + (int)Math.Round(-median / frequencyHz * 1_000_000.0);
                        Console.WriteLine($"[DAB calibrate] {label}: offset median {median:F0} Hz (IQR {iqr:F0} Hz, {offsets.Count} readings) at {engine.AppliedPpmCorrection} ppm -> {measuredPpm} ppm{(stable ? "" : " (unstable, ignored)")}");
                    }

                    // Read AFTER fibsOk above (the figure compared across channels), so the extra seconds cannot skew it.
                    if (collectServices)
                    {
                        CalibrateCollecting?.Invoke(label, ensembleLabel);
                        await CollectServicesAsync(engine, label, frequencyHz, fibsOk, tuneOffsetHz, token);
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // Device hiccup on this one channel (e.g. a transient rtl_tcp connect failure): count it as not found
                // and move on rather than aborting the whole sweep over one bad channel - unless it keeps happening.
                deviceError = true;
                Console.WriteLine($"[DAB calibrate] {label}: errore del dispositivo: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                engine.Stop();
            }

            Console.WriteLine($"[DAB calibrate] {label} esito: {(resolved ? "multiplex '" + ensembleLabel + "'" : "nessun multiplex")}, sync {(syncAfter != null ? "dopo " + syncAfter.Value.ToString("F1") + " s" : "mai")}, fibsOk={fibsOk}, ppm {seedPpm}{(deviceError ? ", ERRORE DISPOSITIVO" : "")}");
            await Task.Delay(DeviceReleaseSettle, token);
            if (deviceError)
            {
                _deviceErrorsInRun++;
                if (++_consecutiveDeviceErrors >= MaxConsecutiveDeviceErrors)
                    throw new DongleUnstableException(Loc.T("La chiavetta ha smesso di rispondere durante la scansione.", "The dongle stopped responding during the scan."));
            }
            else _consecutiveDeviceErrors = 0;
            return new ProbeResult(resolved && !tooWeak, ensembleLabel, fibsOk, measuredPpm, stable, syncAfter != null, engine.NullSymbolDepthDb, engine.CurrentGainDb, prefilter && engine.NoNullSymbol, tooWeak);
        }

        // Decodes the channel with the given correction and reports whether it works in steady state. A value measured
        // from a single odd offset reading (or a neighbouring carrier alias) looks plausible but does NOT decode, which is
        // exactly what this catches.
        private async Task<bool> VerifyPpmAsync(int deviceIndex, long frequencyHz, string label, int ppm, CancellationToken token)
        {
            using var engine = new DabEngine(new EventBroadcaster());
            int ok = 0, failed = 0;
            try
            {
                await engine.StartAsync(deviceIndex, frequencyHz, label, seedPpmCorrection: ppm, gainAuto: true);
                await Task.Delay(TimeSpan.FromSeconds(VerifyWarmupSeconds), token);
                var okAtWarmupEnd = engine.FibsOk;
                var failedAtWarmupEnd = engine.FibsFailed;
                await Task.Delay(TimeSpan.FromSeconds(VerifySampleSeconds), token);
                ok = engine.FibsOk - okAtWarmupEnd;
                failed = engine.FibsFailed - failedAtWarmupEnd;
            }
            catch (OperationCanceledException) { throw; }
            catch { /* transient device hiccup: counts as not verified */ }
            finally { engine.Stop(); }

            await Task.Delay(DeviceReleaseSettle, token);
            var total = ok + failed;
            var score = total > 0 ? ok / (double)total : 0;
            Console.WriteLine($"[DAB calibrate] {label} verify {ppm} ppm: steady-state fibsOk={ok}, fibsFailed={failed}, score={score:F3} -> {(score >= VerifyMinScore ? "OK" : "rejected")}");
            return score >= VerifyMinScore;
        }

        // Keeps polling the probe engine until its station list stops growing, storing the result in the catalog (and
        // updating it as it grows, so a cancelled run still keeps what it had read).
        private async Task CollectServicesAsync(DabEngine engine, string label, long frequencyHz, int fibsOk, int tuneOffsetHz, CancellationToken token)
        {
            var start = DateTime.UtcNow;
            var lastGrowth = start;
            var lastCount = -1;
            var timeline = new List<string>();
            var okStart = engine.FibsOk;
            var failedStart = engine.FibsFailed;
            while (true)
            {
                var services = engine.GetServiceRows();
                if (services.Count != lastCount)
                {
                    timeline.Add($"{(DateTime.UtcNow - start).TotalSeconds:F1}s:{services.Count}");
                    lastCount = services.Count;
                    lastGrowth = DateTime.UtcNow;
                    if (services.Count > 0)
                        Catalog.Upsert(new CatalogEnsemble
                        {
                            ChannelLabel = label,
                            FrequencyHz = frequencyHz,
                            EnsembleLabel = engine.Ensemble.Label,
                            EnsembleId = engine.Ensemble.EId,
                            FibsOk = Math.Max(fibsOk, engine.FibsOk),
                            TuneOffsetHz = tuneOffsetHz,
                            Services = services.ToList(),
                        });
                }
                var now = DateTime.UtcNow;
                // a weak multiplex delivers its station labels with long gaps (12A: 9 of 20 read after 4 quiet seconds): wait longer for it
                var quiet = engine.FibsOk >= StrongFibs ? ServiceQuietSeconds : WeakServiceQuietSeconds;
                if (lastCount > 0 && now - lastGrowth >= TimeSpan.FromSeconds(quiet)) break;
                if (now - start >= TimeSpan.FromSeconds(ServiceCollectMaxSeconds)) break;
                await Task.Delay(PollInterval, token);
            }
            var ok = engine.FibsOk - okStart;
            var total = ok + (engine.FibsFailed - failedStart);
            if (total >= MinQualityFibs) Catalog.SetQuality(label, (int)Math.Round(100.0 * ok / total));
            Console.WriteLine($"[DAB calibrate] {label} station list growth: {string.Join(" ", timeline)}");
        }
    }
}
