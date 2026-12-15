using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services
{
    // A raw frequency-range sweep for digital voice, independent of the imported repeater
    // directory (DigitalRepeaterTable/DvChannelScanner) - for when the user wants to probe a
    // stretch of band directly (e.g. "is there anything active between 430 and 432 MHz") rather
    // than only checking known, named repeaters. Shares DvProbe's per-frequency listen logic (the
    // 77ppm seed and the dsd-neo startup-banner filter) with DvChannelScanner so this gets the
    // same, already live-verified behavior for free.
    //
    // Deliberately ephemeral: results live in memory only and reset on every Start() - this is
    // meant for an ad hoc "let's take a look" probe, not a permanent catalog like the directory
    // scan's persisted results, so there's no disk cache to manage or clear.
    public class DvFrequencySweepScanner
    {
        // dsd-neo needed ~27 s to lock a live DMR conversation and then hears it in bursts, so a channel that has a carrier
        // gets a long look; it ends early at the first real event.
        private const int CarrierDwellSeconds = 45;
        // a carrier that twice had nothing digital on it (analogue, or a spur of the dongle) gets a shorter look from then on: it would otherwise take 45 s of every round
        private const int SilentCarrierDwellSeconds = 15;
        private const int SilentVisitsBeforeShortening = 2;
        private readonly Dictionary<long, int> _silentVisits = new();
        private static readonly TimeSpan DeviceReleaseSettle = TimeSpan.FromMilliseconds(300);

        private readonly EventBroadcaster _broadcaster;
        private readonly DmrUserDirectory _dmrUsers;
        public event Action<long>? Tuning;
        public event Action<string>? StatusChanged;   // phase text (power measurement)
        public event Action<long, bool, string?>? ProgressChanged;   // frequencyHz, heard on this step, text
        public event Action? RoundCompleted;
        public event Action? Finished;
        public event Action<string>? Failed;

        public bool IsRunning { get; private set; }
        public int DeviceIndex { get; private set; }
        /// <summary>The range being swept and the carrier being listened to (0 while the power measurement is running), for the status line.</summary>
        public long StartHz { get; private set; }
        public long EndHz { get; private set; }
        public long StepHz { get; private set; }
        public long CurrentHz { get; private set; }
        private CancellationTokenSource? _cts;

        private readonly object _hitsLock = new();
        private readonly Dictionary<long, HeardHit> _hits = new();

        public record HeardHit(long FrequencyHz, string Text, DateTime HeardAtUtc);

        public DvFrequencySweepScanner(EventBroadcaster broadcaster, DmrUserDirectory dmrUsers)
        {
            _broadcaster = broadcaster;
            _dmrUsers = dmrUsers;
        }

        public object[] GetHeardHits()
        {
            lock (_hitsLock)
            {
                return _hits.Values.OrderBy(h => h.FrequencyHz).Select(h => (object)h).ToArray();
            }
        }

        public IReadOnlyList<HeardHit> GetHeardHitList()
        {
            lock (_hitsLock) { return _hits.Values.OrderBy(h => h.FrequencyHz).ToList(); }
        }

        public void Start(int deviceIndex, long startFreqHz, long endFreqHz, long stepHz, int gain = 0, int ppmError = DvProbe.SeedPpmCorrection)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Lo sweep di frequenza è già in corso.", "The frequency sweep is already running."));
            if (endFreqHz < startFreqHz) throw new ArgumentException(Loc.T("La frequenza finale deve essere maggiore di quella iniziale.", "The end frequency must be greater than the start frequency."));
            if (stepHz <= 0) throw new ArgumentException("Il passo deve essere positivo.");

            lock (_hitsLock) { _hits.Clear(); } // fresh probe every time - see class doc comment
            _silentVisits.Clear();
            DeviceIndex = deviceIndex;
            StartHz = startFreqHz; EndHz = endFreqHz; StepHz = stepHz; CurrentHz = 0;
            IsRunning = true;
            _cts = new CancellationTokenSource();
            _ = RunAsync(deviceIndex, startFreqHz, endFreqHz, stepHz, gain, ppmError, _cts.Token);
        }

        public void Stop() => _cts?.Cancel();

        private void Status(string text) => StatusChanged?.Invoke(text);

        private async Task RunAsync(int deviceIndex, long startFreqHz, long endFreqHz, long stepHz, int gain, int ppmError, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    // 1) which channels carry a signal at all (a few seconds for the whole range)
                    Status(Loc.T("Misura della potenza sui canali…", "Measuring power on the channels…"));
                    var carriers = await DvEnergyScan.ScanAsync(deviceIndex, startFreqHz, endFreqHz, stepHz, gain, ppmError,
                        center => Status(Loc.T($"Misura della potenza attorno a {center / 1e6:F3} MHz…", $"Measuring power around {center / 1e6:F3} MHz…")), token);
                    await Task.Delay(DeviceReleaseSettle, token);

                    // 2) dsd-neo only where there is a carrier, and long enough to lock: a DMR/P25 signal needs tens of seconds
                    //    (and its traffic is bursty), a 5 s look at every step missed real conversations
                    // a repeater heard once is listened to in every later round too: it transmits in bursts and the few seconds of the power measurement often fall in a pause
                    var toVisit = carriers.OrderByDescending(c => c.SnrDb).Select(c => c.FrequencyHz).ToList();
                    lock (_hitsLock) { toVisit.AddRange(_hits.Keys.Where(f => !toVisit.Contains(f)).OrderBy(f => f)); }
                    foreach (var frequencyHz in toVisit)
                    {
                        if (token.IsCancellationRequested) break;
                        _broadcaster.Publish("dv.freqScanTuning", new { frequencyHz });
                        CurrentHz = frequencyHz;
                        Tuning?.Invoke(frequencyHz);

                        var dwell = _silentVisits.GetValueOrDefault(frequencyHz) >= SilentVisitsBeforeShortening ? SilentCarrierDwellSeconds : CarrierDwellSeconds;
                        var (heard, heardText) = await DvProbe.ListenOnceAsync(
                            _dmrUsers, deviceIndex, frequencyHz, dwell, token, gain, ppmError);

                        if (token.IsCancellationRequested) break;
                        await Task.Delay(DeviceReleaseSettle, token);

                        // a carrier with nothing digital on it (analogue, or too weak to decode) is not a result: it stays out of the list
                        if (!heard)
                        {
                            _silentVisits[frequencyHz] = _silentVisits.GetValueOrDefault(frequencyHz) + 1;
                            Status(Loc.T($"Portante su {frequencyHz / 1e6:F3} MHz senza segnale digitale: scartata", $"Carrier on {frequencyHz / 1e6:F3} MHz with no digital signal: discarded"));
                            continue;
                        }
                        var text = heardText;
                        lock (_hitsLock)
                        {
                            // a line that only says "something digital is there" does not replace one that says who was talking
                            if (DvProbe.IsBareSignal(text) && _hits.TryGetValue(frequencyHz, out var known) && !DvProbe.IsBareSignal(known.Text)) text = known.Text;
                            _hits[frequencyHz] = new HeardHit(frequencyHz, text!, DateTime.UtcNow);
                        }

                        _broadcaster.Publish("dv.freqScanProgress", new { frequencyHz, heardNow = true, text });
                        ProgressChanged?.Invoke(frequencyHz, true, text);
                    }

                    if (token.IsCancellationRequested) break;
                    _broadcaster.Publish("dv.freqScanRoundComplete", new { hits = GetHeardHits() });
                    RoundCompleted?.Invoke();
                    await Task.Delay(1000, token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _broadcaster.Publish("dv.freqScanError", new { message = ex.Message });
                Failed?.Invoke(ex.Message);
            }
            finally
            {
                IsRunning = false;
                _broadcaster.Publish("dv.freqScanComplete", new { });
                Finished?.Invoke();
            }
        }
    }
}
