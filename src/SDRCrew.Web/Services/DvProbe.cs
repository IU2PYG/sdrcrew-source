using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services
{
    // Shared "try to catch a real transmission on this one frequency, for a bounded time" logic,
    // factored out of DvChannelScanner so DvFrequencySweepScanner (a raw frequency-range sweep,
    // independent of the imported repeater directory) can reuse the exact same, already
    // live-verified behavior instead of re-deriving it: the seed ppm correction, and the filter
    // for dsd-neo's own fixed startup banner lines (see the constants below for how both were
    // found - live, the hard way, during DvChannelScanner's first test runs).
    internal static class DvProbe
    {
        // Was hardcoded to 77 (the developer's own dongle's crystal correction) - shipped that
        // way to every install, so a user whose dongle needed a different correction (or none)
        // got tens of kHz of offset on every scan, easily enough to keep dsd-neo from ever
        // framing a real signal inside a short dwell. A fresh dongle has no known correction, so
        // 0 is the only honest default; the DV tab's own "Correzione ppm" field is still there
        // for whoever needs to tune it for their own hardware.
        public const int SeedPpmCorrection = 0;

        // dsd-neo unconditionally appends TWO fixed banner lines to the -J event log the instant
        // it starts up on a frequency (confirmed live by capturing the raw log of a manual probe
        // session: both lines appear at the same startup timestamp, before any real decode is
        // possible) - completely independent of whether any real signal is ever received. Found
        // live during DvChannelScanner's own first test run: without this filter, EVERY frequency
        // came back "sentito" within a couple seconds because these two lines always fire. Only a
        // "dv.event" whose text is something else counts as a real transmission.

        // gain (dsd-neo scale 0-49, 0 = automatic) and ppmError are the ones the Voce digitale tab uses for live listening,
        // so a scan hears what listening would (defaults: automatic gain, the 77 ppm verified for this dongle).
        // Starts a private, throwaway DigitalVoiceEngine on frequencyHz and listens for up to
        // dwellSeconds for a real (non-banner) "dv.event". The engine is always stopped before
        // returning. A private broadcaster is used (rather than polling an engine property, which
        // DigitalVoiceEngine doesn't expose) so this probe's own events never reach the real Voce
        // digitale tab's UI, which listens on the shared broadcaster.
        public static async Task<(bool Heard, string? Text)> ListenOnceAsync(
            DmrUserDirectory dmrUsers, int deviceIndex, long frequencyHz, int dwellSeconds, CancellationToken token,
            int gain = 0, int ppmError = SeedPpmCorrection)
        {
            var privateBroadcaster = new EventBroadcaster();
            var (subId, reader) = privateBroadcaster.Subscribe();
            using var engine = new DigitalVoiceEngine(privateBroadcaster, dmrUsers);
            var heard = false;
            string? heardText = null;
            try
            {
                await engine.StartAsync(deviceIndex, frequencyHz, gain: gain, ppmError: ppmError);
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(dwellSeconds);
                while (true)
                {
                    var remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero) break;
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    waitCts.CancelAfter(remaining);
                    bool gotFrame;
                    try { gotFrame = await reader.WaitToReadAsync(waitCts.Token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { break; } // dwell timeout
                    if (!gotFrame) break;
                    while (reader.TryRead(out var frame))
                    {
                        var text = ExtractEventText(frame);
                        if (text == null || DigitalVoiceEngine.StartupBannerTexts.Contains(text)) continue;
                        // a bare "<protocol> signal" line only says that something digital is there: keep the best line seen, and go on listening for a few seconds to learn who talks and to which talkgroup
                        if (!heard || IsBareSignal(heardText) && !IsBareSignal(text)) heardText = text;
                        if (!heard) { heard = true; if (IsBareSignal(text)) deadline = Min(deadline, DateTime.UtcNow + TimeSpan.FromSeconds(RefineSeconds)); else break; }
                        if (!IsBareSignal(heardText)) break;
                    }
                    if (heard && !IsBareSignal(heardText)) break;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                // Device hiccup on this one frequency (e.g. a transient rtl_tcp connect failure) -
                // report it as not heard and let the caller move on rather than aborting the sweep.
            }
            finally
            {
                AppLog.Write("DV", $"sonda {frequencyHz / 1e6:0.0000} MHz: {engine.Summary}; {(heard ? heardText : "niente di digitale")}");
                engine.Stop();
                privateBroadcaster.Unsubscribe(subId);
            }
            return (heard, heardText);
        }

        // frame is one SSE frame as EventBroadcaster.Publish formats it ("event: dv.event\ndata:
        // {...}\n\n"); the private broadcaster this probe subscribes to only ever carries that one
        // event type from the one engine it's wired to, so no event-name check is needed.
        private const int RefineSeconds = 25;
        private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
        internal static bool IsBareSignal(string? text) => text != null && (text.StartsWith("DMR signal", StringComparison.Ordinal) || text.EndsWith(" signal", StringComparison.Ordinal));

        private static string? ExtractEventText(string frame)
        {
            const string marker = "data: ";
            var dataIdx = frame.IndexOf(marker, StringComparison.Ordinal);
            if (dataIdx < 0) return null;
            var jsonStart = dataIdx + marker.Length;
            var jsonEnd = frame.IndexOf('\n', jsonStart);
            var json = jsonEnd >= 0 ? frame[jsonStart..jsonEnd] : frame[jsonStart..];
            try
            {
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty("text", out var t) ? t.GetString() : null;
            }
            catch { return null; }
        }
    }
}
