using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services
{
    // Sweeps the Italian digital-voice repeater directory (DigitalRepeaterTable, ~686 DMR/D-STAR/
    // C4FM entries once the single APRS row is excluded) looking for any that are actually
    // reachable from here, right now. Unlike DabChannelScanner (a DAB ensemble broadcasts
    // continuously, so a bounded per-channel decode attempt either resolves or it doesn't), a ham
    // repeater only carries traffic when someone keys up - there's no steady signal to wait out.
    // So this can't give a final per-repeater yes/no the way the DAB scan does: it can only report
    // "a real transmission was heard on this frequency at this time", results are cumulative (a
    // repeater once heard stays marked "sentito" even on a later pass that catches it silent), and
    // the scan loops continuously - like a real scanner radio sweeping its memory banks - instead
    // of stopping after one pass, until the user stops it.
    public class DvChannelScanner
    {
        // How long to dwell on each frequency waiting for a transmission. Digital protocols carry
        // sync framing continuously once real RF is present, so dsd-neo locks within a second or
        // two of a transmission starting - this isn't waiting out a slow decode like DAB's FIC,
        // it's waiting to get lucky and be listening while someone is mid-conversation. Short
        // enough to keep a full sweep of the whole directory under an hour, long enough to catch
        // a typical PTT hold rather than just clip its edge.
        private const int PerChannelDwellSeconds = 5;
        // Empirically needed after Stop() for the USB device to actually become claimable again
        // for the next frequency - same margin DabChannelScanner uses for the same reason.
        private static readonly TimeSpan DeviceReleaseSettle = TimeSpan.FromMilliseconds(300);

        private readonly EventBroadcaster _broadcaster;
        private readonly DmrUserDirectory _dmrUsers;
        // Raised on background threads (in addition to the SSE events the web tab uses).
        public event Action<long, string, string>? Tuning;             // frequencyHz, mode, callsign
        public event Action<ScanResultEntry, bool>? ProgressChanged;   // cumulative entry, heard on this pass
        public event Action? RoundCompleted;
        public event Action? Finished;
        public event Action<string>? Failed;

        public bool IsRunning { get; private set; }
        public int DeviceIndex { get; private set; }
        /// <summary>The repeater being listened to right now, for the status line.</summary>
        public long CurrentHz { get; private set; }
        public string CurrentMode { get; private set; } = "";
        public string CurrentCallsign { get; private set; } = "";
        private CancellationTokenSource? _cts;

        private static readonly string ResultsPath = Path.Combine(AppContext.BaseDirectory, "data", "dv_scan_results.json");
        private readonly object _resultsLock = new();
        private readonly Dictionary<string, ScanResultEntry> _results;

        public record ScanResultEntry(long FrequencyHz, string Mode, string Callsign, bool Heard, string? LastEventText, DateTime? LastHeardAtUtc);

        public DvChannelScanner(EventBroadcaster broadcaster, DmrUserDirectory dmrUsers)
        {
            _broadcaster = broadcaster;
            _dmrUsers = dmrUsers;
            _results = LoadResults();
        }

        private static string KeyOf(string mode, string callsign, long frequencyHz) => $"{mode}|{callsign}|{frequencyHz}";

        private static Dictionary<string, ScanResultEntry> LoadResults()
        {
            try
            {
                if (!File.Exists(ResultsPath)) return new();
                var json = File.ReadAllText(ResultsPath);
                var list = JsonSerializer.Deserialize<List<ScanResultEntry>>(json) ?? new();
                return list.ToDictionary(r => KeyOf(r.Mode, r.Callsign, r.FrequencyHz));
            }
            catch { return new(); } // corrupt/missing cache - start fresh rather than fail the whole app
        }

        private void PersistResults()
        {
            List<ScanResultEntry> list;
            lock (_resultsLock) { list = _results.Values.ToList(); }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ResultsPath)!);
                File.WriteAllText(ResultsPath, JsonSerializer.Serialize(list));
            }
            catch { /* best-effort cache - a write hiccup shouldn't abort the scan */ }
        }

        // Repeaters actually heard at least once sort first (that's the answer the user is after),
        // then by frequency within each group so the table reads as a coherent band sweep.
        public object[] GetSavedResults()
        {
            lock (_resultsLock)
            {
                return _results.Values
                    .OrderByDescending(r => r.Heard)
                    .ThenBy(r => r.FrequencyHz)
                    .Select(r => (object)r)
                    .ToArray();
            }
        }

        public IReadOnlyList<ScanResultEntry> GetSavedResultList()
        {
            lock (_resultsLock)
            {
                return _results.Values.OrderByDescending(r => r.Heard).ThenBy(r => r.FrequencyHz).ToList();
            }
        }

        public void ClearResults()
        {
            lock (_resultsLock) { _results.Clear(); }
            try { if (File.Exists(ResultsPath)) File.Delete(ResultsPath); } catch { /* best effort */ }
        }

        public void Start(int deviceIndex, int gain = 0, int ppmError = DvProbe.SeedPpmCorrection)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("La scansione dei ponti è già in corso.", "The repeater scan is already running."));
            DeviceIndex = deviceIndex;
            IsRunning = true;
            _cts = new CancellationTokenSource();
            _ = RunAsync(deviceIndex, gain, ppmError, _cts.Token);
        }

        public void Stop() => _cts?.Cancel();

        private async Task RunAsync(int deviceIndex, int gain, int ppmError, CancellationToken token)
        {
            // Frequency order (not DigitalRepeaterTable's own alphabetical-by-callsign order,
            // which is there for the DV tab's manual dropdown) - a real sweep moves steadily
            // across the band. The one APRS packet entry has nothing digital-voice-shaped for
            // dsd-neo to decode, so it's skipped rather than burning a dwell on a known miss.
            var sweepList = DigitalRepeaterTable.All
                .Where(r => !string.Equals(r.Mode, "PK", StringComparison.OrdinalIgnoreCase))
                .OrderBy(r => r.FrequencyHz)
                .ToList();

            try
            {
                while (!token.IsCancellationRequested)
                {
                    foreach (var repeater in sweepList)
                    {
                        if (token.IsCancellationRequested) break;

                        _broadcaster.Publish("dv.scanTuning", new
                        {
                            frequencyHz = repeater.FrequencyHz,
                            mode = repeater.Mode,
                            callsign = repeater.Callsign,
                        });
                        CurrentHz = repeater.FrequencyHz; CurrentMode = repeater.Mode; CurrentCallsign = repeater.Callsign;
                        Tuning?.Invoke(repeater.FrequencyHz, repeater.Mode, repeater.Callsign);

                        var (heard, heardText) = await DvProbe.ListenOnceAsync(
                            _dmrUsers, deviceIndex, repeater.FrequencyHz, PerChannelDwellSeconds, token, gain, ppmError);

                        if (token.IsCancellationRequested) break;
                        await Task.Delay(DeviceReleaseSettle, token);

                        var key = KeyOf(repeater.Mode, repeater.Callsign, repeater.FrequencyHz);
                        ScanResultEntry entry;
                        lock (_resultsLock)
                        {
                            _results.TryGetValue(key, out var existing);
                            var everHeard = heard || (existing?.Heard ?? false);
                            entry = new ScanResultEntry(
                                repeater.FrequencyHz, repeater.Mode, repeater.Callsign, everHeard,
                                heard ? heardText : existing?.LastEventText,
                                heard ? DateTime.UtcNow : existing?.LastHeardAtUtc);
                            _results[key] = entry;
                        }
                        PersistResults();

                        _broadcaster.Publish("dv.scanProgress", new
                        {
                            frequencyHz = entry.FrequencyHz,
                            mode = entry.Mode,
                            callsign = entry.Callsign,
                            heardNow = heard,
                            heard = entry.Heard,
                            lastEventText = entry.LastEventText,
                            lastHeardAtUtc = entry.LastHeardAtUtc,
                        });
                        ProgressChanged?.Invoke(entry, heard);
                    }

                    if (token.IsCancellationRequested) break;
                    // A full pass finished with no cancellation - report it and loop back to the
                    // start of the band rather than stopping, since a "no traffic this time"
                    // result is only ever a snapshot for a module that's silent between calls.
                    _broadcaster.Publish("dv.scanRoundComplete", new { });
                    RoundCompleted?.Invoke();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _broadcaster.Publish("dv.scanError", new { message = ex.Message });
                Failed?.Invoke(ex.Message);
            }
            finally
            {
                IsRunning = false;
                _broadcaster.Publish("dv.scanComplete", new { });
                Finished?.Invoke();
            }
        }
    }
}
