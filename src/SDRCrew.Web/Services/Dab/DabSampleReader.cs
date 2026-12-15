using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.Dab
{
    // Buffered IQ sample source over any Stream (live rtl_tcp NetworkStream, or a FileStream
    // reading a raw capture for offline/deterministic debugging), with Peek (look ahead without
    // consuming) and Consume kept separate - needed because OFDM symbol-boundary search
    // (cyclic-prefix correlation) has to examine a window of samples before committing to how
    // many of them actually belonged to the symbol just found.
    public class DabSampleReader
    {
        private readonly Stream _stream;
        private readonly List<Complex> _buf = new();
        private int _cursor;
        // DEBUG (round 36): running total of samples ever Consume()'d, unaffected by the internal
        // _buf trimming - gives an absolute, file-relative sample position for cross-checking
        // AcquireSyncAsync's window[0] against a direct raw-file read at the same position.
        public long TotalConsumed { get; private set; }
        /// <summary>Samples received from the stream so far, and the stopwatch since the first block: diagnostics to spot a stream that loses samples.</summary>
        public long TotalReceived { get; private set; }
        public System.Diagnostics.Stopwatch ReceiveClock { get; } = new();

        // ROUND 39 (found while investigating why live audio listening never starts: DAB FIC
        // decode, working fine on plain scanning, breaks as soon as live MSC/audio decode is
        // also activated - confirmed directly, start/stop of listening flips it on/off). Root
        // cause: this reader used to pull bytes off the live socket SYNCHRONOUSLY, on the same
        // task doing all the DSP work (EnsureAsync -> ReadExact directly on `_stream`) - so any
        // slow frame (listening adds 72 extra MSC OFDM symbols + CIF/deconvolve/RS work per
        // frame) delayed the NEXT socket read by exactly that much. rtl_tcp keeps streaming real
        // USB data in real time regardless of whether the TCP client is reading - if our reads
        // fall behind for long enough, rtl_tcp's own internal buffer has to drop old samples to
        // keep up with the live dongle, silently corrupting this reader's byte alignment from
        // that point on (exactly the "good fold/sync, then FIC dies" pattern observed). This is
        // the SAME lesson as dab-cmdline's own rtl_tcp_client (devices/rtl_tcp/rtl_tcp-client.cpp
        // in the cross-validation tree): it spawns a dedicated background thread that does
        // nothing but drain the socket into a large ring buffer continuously, completely
        // decoupled from however long its own consumer takes to process a frame. `backgroundPump`
        // ports that same idea here - opt-in (only the live NetworkStream path needs it; file
        // decode has no real-time deadline to fall behind, and defaults to the old synchronous
        // behavior to avoid changing anything about the already-proven-correct file-decode path).
        private readonly bool _backgroundPump;
        private readonly object _bufLock = new();
        private Exception _pumpError;

        /// <summary>Gets every raw block read from the socket (interleaved unsigned 8-bit I/Q), on the pump's thread: used by the software AGC.</summary>
        public Action<byte[], int>? RawTap { get; set; }

        /// <summary>The background read of the stream has stopped with an error: no more samples will ever arrive.</summary>
        public bool StreamFailed { get { lock (_bufLock) { return _pumpError != null; } } }

        // per-frame / per-attempt diagnostics are thousands of lines an hour and push everything else out of the app log
        private static readonly bool Verbose = Environment.GetEnvironmentVariable("SDRCREW_DAB_VERBOSE") == "1";

        public DabSampleReader(Stream stream, bool backgroundPump = false)
        {
            _stream = stream;
            _backgroundPump = backgroundPump;
            if (_backgroundPump) _ = Task.Run(() => PumpLoopAsync(CancellationToken.None));
        }

        private async Task PumpLoopAsync(CancellationToken token)
        {
            try
            {
                var raw = new byte[16384];
                // One reusable block: a fresh 128 KB Complex[] per read went straight to the large-object heap (~250
                // times a second), which forced blocking gen2 GCs - and every GC pause delays the USB reader thread.
                var samples = new Complex[raw.Length / 2];
                // Diagnostics: SDRCREW_DAB_DUMP=<path> keeps the first ~300 MB of the live IQ stream so the exact
                // same bytes can be replayed through the file decoder (--dab-decode-file) or a reference decoder.
                FileStream? dump = null;
                var dumpPath = Environment.GetEnvironmentVariable("SDRCREW_DAB_DUMP");
                if (!string.IsNullOrEmpty(dumpPath)) dump = new FileStream(dumpPath, FileMode.Create, FileAccess.Write, FileShare.Read);
                long dumped = 0;
                while (true)
                {
                    await ReadExact(_stream, raw, token);
                    RawTap?.Invoke(raw, raw.Length);
                    if (dump != null)
                    {
                        if (dumped < 300_000_000) { dump.Write(raw, 0, raw.Length); dumped += raw.Length; }
                        else { dump.Dispose(); dump = null; }
                    }
                    for (var i = 0; i < samples.Length; i++)
                        samples[i] = new Complex((raw[i * 2] - 128.0) / 128.0, (raw[i * 2 + 1] - 128.0) / 128.0);
                    lock (_bufLock) { _buf.AddRange(samples); TotalReceived += samples.Length; }
                    if (!ReceiveClock.IsRunning) ReceiveClock.Start();
                }
            }
            catch (Exception ex)
            {
                lock (_bufLock) { _pumpError = ex; }
            }
        }

        private async Task EnsureAsync(int count, CancellationToken token)
        {
            if (_backgroundPump)
            {
                // Poll instead of blocking the pump's own writer lock - the pump thread keeps
                // draining the socket in real time regardless of how long this wait takes, which
                // is the entire point (see the big comment above).
                while (true)
                {
                    lock (_bufLock)
                    {
                        if (_buf.Count - _cursor >= count) return;
                        if (_pumpError != null)
                        {
                            if (_pumpError is IOException or EndOfStreamException) throw _pumpError;
                            throw new IOException("live sample pump failed", _pumpError);
                        }
                    }
                    await Task.Delay(5, token);
                }
            }

            var have = _buf.Count - _cursor;
            if (have >= count) return;
            var need = count - have;
            var toRead = Math.Max(need, 4096);
            var raw = new byte[toRead * 2];
            await ReadExact(_stream, raw, token);
            // 127.38/128.0 rather than the idealized 127.5/127.5: matches the empirically
            // calibrated constant real receivers use for the RTL2832U's actual ADC zero point
            // and scale (confirmed against Qt-DAB's rtlsdr-handler.cpp, which uses the same
            // values - a real dongle's ADC doesn't center exactly on the nominal mid-scale).
            for (var i = 0; i < toRead; i++)
                _buf.Add(new Complex((raw[i * 2] - 128.0) / 128.0, (raw[i * 2 + 1] - 128.0) / 128.0));
        }

        // Samples received but not yet consumed: how far behind real time the decoder is (2.048 M per second).
        public int BacklogSamples { get { lock (_bufLock) { return _buf.Count - _cursor; } } }

        public async Task<Complex[]> PeekAsync(int count, CancellationToken token)
        {
            await EnsureAsync(count, token);
            var result = new Complex[count];
            if (_backgroundPump) { lock (_bufLock) { _buf.CopyTo(_cursor, result, 0, count); } }
            else _buf.CopyTo(_cursor, result, 0, count);
            return result;
        }

        public void Consume(int count)
        {
            TotalConsumed += count;
            if (_backgroundPump)
            {
                lock (_bufLock)
                {
                    _cursor += count;
                    if (_cursor > 500_000)
                    {
                        _buf.RemoveRange(0, _cursor);
                        _cursor = 0;
                    }
                }
                return;
            }
            _cursor += count;
            if (_cursor > 500_000)
            {
                _buf.RemoveRange(0, _cursor);
                _cursor = 0;
            }
        }

        public async Task<Complex[]> ReadAsync(int count, CancellationToken token)
        {
            var result = await PeekAsync(count, token);
            Consume(count);
            return result;
        }

        /// <summary>
        /// Reads one OFDM symbol of <paramref name="symbolSamples"/> samples and copies its useful part (after <paramref name="guard"/> samples) into
        /// <paramref name="dest"/>, without allocating a new array for every symbol (72 of them per DAB frame).
        /// </summary>
        public async Task ReadSymbolIntoAsync(Complex[] dest, int guard, int symbolSamples, CancellationToken token)
        {
            await EnsureAsync(symbolSamples, token);
            if (_backgroundPump) { lock (_bufLock) { _buf.CopyTo(_cursor + guard, dest, 0, dest.Length); } }
            else _buf.CopyTo(_cursor + guard, dest, 0, dest.Length);
            Consume(symbolSamples);
        }

        public async Task SkipAsync(int count, CancellationToken token)
        {
            await EnsureAsync(count, token);
            Consume(count);
        }

        // A live-fire threshold/state-machine scan turned out too fragile against real receiver
        // noise (a genuine null symbol - measured power down to 1e-5 vs an active-signal average
        // around 0.3 - still failed to trigger it repeatedly, because a brief noise blip mid-null
        // was enough to "exit" the low-power state before the required streak length was
        // reached). This instead scans a whole transmission-frame-plus-margin window (guaranteed
        // to contain one complete null symbol regardless of where we started listening), takes
        // the block with the lowest average power as the null's centre, then walks forward from
        // there to where power actually climbs back to normal (not assumed symmetric around the
        // centre - the ramp-up and ramp-down aren't necessarily the same shape) - cyclic-prefix
        // fine sync takes it from there.
        public async Task<bool> WaitForNullSymbolAsync(CancellationToken token)
        {
            const int frameSamples = 196_608; // TF, Mode I
            const int blockSize = 128;
            const int windowSamples = frameSamples + 12_000; // margin so a full null always fits

            Complex[] window;
            try { window = await PeekAsync(windowSamples, token); }
            catch (Exception ex) when (ex is IOException or EndOfStreamException)
            {
                Console.WriteLine($"[DAB null-search] read failed: {ex.GetType().Name}: {ex.Message}");
                return false;
            }

            var blockCount = windowSamples / blockSize;
            var bestBlock = 0;
            var bestPower = double.MaxValue;
            for (var b = 0; b < blockCount; b++)
            {
                var power = 0.0;
                var baseIdx = b * blockSize;
                for (var i = 0; i < blockSize; i++)
                {
                    var s = window[baseIdx + i];
                    power += s.Real * s.Real + s.Imaginary * s.Imaginary;
                }
                power /= blockSize;
                if (power < bestPower) { bestPower = power; bestBlock = b; }
            }

            // TEMP diagnostic: is bestPower actually a deep null (should be orders of magnitude
            // below typical signal power), or just a shallow local dip in otherwise-active data?
            {
                var avgPower = 0.0;
                for (var b = 0; b < blockCount; b++)
                {
                    var baseIdx = b * blockSize;
                    var p = 0.0;
                    for (var i = 0; i < blockSize; i++)
                    {
                        var s = window[baseIdx + i];
                        p += s.Real * s.Real + s.Imaginary * s.Imaginary;
                    }
                    avgPower += p / blockSize;
                }
                avgPower /= blockCount;
                Console.WriteLine($"[DAB null-search] bestBlock={bestBlock}/{blockCount}, bestPower={bestPower:E3}, avgPower={avgPower:E3}, ratio={bestPower / avgPower:E3}");
            }

            // A power-crossing walk-forward (looking for where power climbs back to some
            // fraction of the window's average) turned out to have a systematic bias - a
            // too-high threshold made it land ~1000-2000 samples late, found by comparing
            // against a from-scratch wide PRS-matched-filter scan. Simply adding the null's own
            // known fixed duration back from its centre is more predictable and leaves the
            // subsequent PRS matched-filter search (DabEngine.FineSyncSymbolAsync, which knows
            // the real signal content, not just a power threshold) to find the precise boundary.
            const int nullSamples = 2_656; // TNull, Mode I
            var nullCenter = bestBlock * blockSize + blockSize / 2;
            var nullEnd = nullCenter + nullSamples / 2;
            if (nullEnd < 0) nullEnd = 0;
            if (nullEnd > windowSamples) nullEnd = windowSamples;

            Consume(nullEnd);
            return true;
        }

        // Precise null detector (README "Aggiornamento 22"), replacing the 128-sample-block power
        // scan above: reading dab-cmdline's own timesyncer.cpp revealed it uses a SAMPLE-BY-SAMPLE
        // sliding 50-sample average power, crossing 40% of a long-term average to find the null's
        // start and 75% to find its end - not a coarse block scan. That gives their subsequent
        // fine matched-filter search a search range of just +-40ish samples (phasereference.cpp's
        // findIndex), vs this project's own +-252 - meaning their null-end estimate is precise to
        // within a handful of samples, while this project's (128-sample block granularity, plus
        // assuming perfect null-duration symmetry) could plausibly be off by up to ~100+ samples,
        // small enough to still land on SOME real, well-locked OFDM symbol (explaining the
        // excellent post-slope-fix fold measured throughout this investigation) but not
        // necessarily precisely on the true L1/PRS boundary itself.
        // extraFrames: how many additional transmission frames of samples the search may look through. The first
        // search of a session needs many (capture-start transients); a re-anchor after a glitch in an otherwise
        // healthy stream needs only a few - and because the window is waited for in full, every extra frame is
        // 96 ms of extra outage AND of extra latency behind real time.
        public async Task<bool> WaitForNullSymbolPreciseAsync(CancellationToken token, int extraFrames = 25)
        {
            const int frameSamples = 196_608; // TF, Mode I
            // A real capture's first ~1-2 seconds (receiver AGC/DC-offset settling, or just weak
            // initial lock) can hold MANY consecutive anomalous-length nulls in a row, not just
            // one - round 22's 7d_capture.raw needed to search past roughly its first 15 frames
            // (~2.95M samples) before nulls became consistently clean. Since this method only ever
            // runs ONCE per file/connection (Aggiornamento 17 - frame-period tracking, not re-
            // acquisition every frame), it has to be able to search that whole distance in one
            // pre-fetched window rather than bailing early - size generously (a few frames' worth
            // of warmup/search budget on top of enough total distance to clear a multi-second
            // settling period) and give the retry loop enough attempts to use it.
            var windowMargin = 196_608 / 2 + 40_000 + 196_608 * extraFrames;
            const int cLevelSize = 50; // C_LEVEL_SIZE in timesyncer.cpp
            const double sLevelAlpha = 0.00001; // matches sampleReader::getSample's own smoothing
            const int nullSamplesTimeout = 2_656 + 50; // T_null + 50, timesyncer.cpp's own timeout

            // dab-cmdline's sampleReader::getSample updates sLevel via the SAME IIR filter on
            // EVERY sample it ever reads - during the T_F/2 warmup AND throughout the timeSyncer's
            // own phase-1/phase-2 dip search (it is a side effect of reading a sample, not a
            // one-off startup computation). Freezing sLevel after warmup (an earlier version of
            // this method did that) let cLevel and sLevel drift apart during a real null - since
            // the null itself pulls sLevel down too - producing a dip-end crossing thousands of
            // samples later than dab-cmdline would find. Also port the NO_DIP_FOUND /
            // NO_END_OF_DIP_FOUND retry loop (dab-processor.cpp's "goto notSynced"): on timeout,
            // re-arm the 50-sample cLevel window from the current position and try again, sLevel
            // carrying over unbroken, rather than giving up on the whole window.
            const int maxDipAttempts = 60; // generous enough to clear a multi-second settling period
            var windowSamples = frameSamples + windowMargin;
            Complex[] window;
            try { window = await PeekAsync(windowSamples, token); }
            catch (Exception ex) when (ex is IOException or EndOfStreamException)
            {
                Console.WriteLine($"[DAB null-search-precise] read failed: {ex.GetType().Name}: {ex.Message}");
                return false;
            }

            double sLevel = 0; // sampleReader's own field starts at 0 (reset()/constructor)
            var warmupCount = Math.Min(windowSamples, frameSamples / 2);
            var pos = 0;
            for (; pos < warmupCount; pos++)
                sLevel = sLevelAlpha * window[pos].Magnitude + (1 - sLevelAlpha) * sLevel;

            for (var attempt = 0; attempt < maxDipAttempts; attempt++)
            {
                if (pos + cLevelSize > windowSamples)
                {
                    Console.WriteLine("[DAB null-search-precise] ran out of window during retry");
                    // Every attempt above only searches the SAME peeked `window` snapshot (Peek
                    // never advances the reader's cursor - only the Consume(pos) on success,
                    // below, does that). Without consuming here, the next call from ReadLoop would
                    // PeekAsync the identical stale window again - bit-for-bit, since neither the
                    // cursor nor the underlying buffer changed - and repeat the exact same 60
                    // failed attempts forever, never actually looking at fresher incoming samples.
                    // Observed live: identical dipStart offsets/dipLengths across many consecutive
                    // "gave up" cycles on a real dongle. Consuming the whole exhausted window
                    // guarantees the next attempt peeks genuinely new data.
                    Consume(windowSamples);
                    return false;
                }

                double cLevel = 0;
                for (var i = 0; i < cLevelSize; i++, pos++)
                {
                    cLevel += window[pos].Magnitude;
                    sLevel = sLevelAlpha * window[pos].Magnitude + (1 - sLevelAlpha) * sLevel;
                }

                var counter = 0;
                var dipFound = true;
                while (cLevel / cLevelSize > 0.40 * sLevel)
                {
                    if (pos >= windowSamples || ++counter > frameSamples)
                    {
                        dipFound = false;
                        break;
                    }
                    sLevel = sLevelAlpha * window[pos].Magnitude + (1 - sLevelAlpha) * sLevel;
                    cLevel += window[pos].Magnitude - window[pos - cLevelSize].Magnitude;
                    pos++;
                }
                if (!dipFound)
                {
                    if (Verbose) Console.WriteLine($"[DAB null-search-precise] attempt {attempt}: NO_DIP_FOUND, retrying");
                    continue;
                }
                var dipStart = pos;

                counter = 0;
                var dipEndFound = true;
                while (cLevel / cLevelSize < 0.75 * sLevel)
                {
                    if (pos >= windowSamples || ++counter > nullSamplesTimeout)
                    {
                        dipEndFound = false;
                        break;
                    }
                    sLevel = sLevelAlpha * window[pos].Magnitude + (1 - sLevelAlpha) * sLevel;
                    cLevel += window[pos].Magnitude - window[pos - cLevelSize].Magnitude;
                    pos++;
                }
                if (!dipEndFound)
                {
                    // dab-cmdline's own retry (goto notSynced -> sync() again) does NOT rewind the
                    // reader - the stream position it left off at (here, `pos`) is exactly where
                    // the next attempt's fresh 50-sample cLevel window gets re-armed from.
                    if (Verbose) Console.WriteLine($"[DAB null-search-precise] attempt {attempt}: NO_END_OF_DIP_FOUND (dipStart={dipStart}), retrying from {pos}");
                    continue;
                }

                // README round 22 (the actual root cause behind "excellent fold, zero decode"):
                // this project only null-searches ONCE per file/connection, then tracks the fixed
                // T_F sample spacing forever after (Aggiornamento 17) - unlike dab-cmdline, which
                // re-validates sync every frame and can recover from one bad anchor. That makes
                // THIS anchor's precision far more load-bearing: a capture-start transient (AGC/DC
                // settling, common in the first ~1-2s of a real recording) can produce a dip whose
                // length is nowhere near the true T_null (observed: as short as 1981 or as long as
                // 12380 samples, vs the ~2650 a clean dip measures here every other time) - close
                // enough to still "succeed" this loop, but imprecise enough to push the downstream
                // +-252-sample AcquireSyncAsync search onto the WRONG (but locally stable) comb-
                // ambiguity alias (README round 15) for the rest of the file, since nothing ever
                // re-centers it afterward. Rejecting an implausible dip length and continuing to
                // search is what actually fixed real FIC decode (fold 0.89-0.94, fibsOk=147/228),
                // not the sLevel-tracking/retry-position fixes above alone.
                const int expectedNullSamples = 2_656; // T_null, Mode I
                const int nullLengthTolerance = 200;
                var dipLength = pos - dipStart;
                if (Math.Abs(dipLength - expectedNullSamples) > nullLengthTolerance)
                {
                    if (Verbose) Console.WriteLine($"[DAB null-search-precise] attempt {attempt}: implausible dipLength={dipLength} (expected ~{expectedNullSamples}), rejecting and retrying from {pos}");
                    continue;
                }

                if (Verbose) Console.WriteLine($"[DAB null-search-precise] dipStart={dipStart}, dipEnd={pos}, dipLength={dipLength}, sLevel={sLevel:E3}");
                Consume(pos);
                return true;
            }

            Console.WriteLine("[DAB null-search-precise] gave up after max attempts");
            // Same reasoning as the "ran out of window" return above: without this, a full
            // maxDipAttempts exhaustion on a genuinely bad window (e.g. antenna/AGC settling right
            // after retuning) would make every subsequent retry re-peek and re-fail on that exact
            // same stale data forever, instead of ever reaching the fresher samples arriving behind
            // it in the live stream.
            Consume(windowSamples);
            return false;
        }

        /// <summary>
        /// Fallback for a weak multiplex whose null symbol is too shallow for <see cref="WaitForNullSymbolPreciseAsync"/>: places the read
        /// position at the end of the null found by folding the power of the next four frames (see <see cref="DabChannelPrefilter.Locate"/>).
        /// False (and the samples used are dropped) when no hollow stands out.
        /// </summary>
        public async Task<bool> AnchorOnFoldedNullAsync(CancellationToken token, double minDepthDb = 2.0)
        {
            Complex[] samples;
            try { samples = await PeekAsync(DabChannelPrefilter.RequiredSamples, token); }
            catch (Exception ex) when (ex is IOException or EndOfStreamException) { return false; }
            var (depth, endIndex) = DabChannelPrefilter.Locate(samples);
            if (depth < minDepthDb)
            {
                if (Verbose) Console.WriteLine($"[DAB null-search-folded] no hollow stands out ({depth:F1} dB)");
                Consume(DabChannelPrefilter.RequiredSamples);
                return false;
            }
            Console.WriteLine($"[DAB null-search-folded] hollow {depth:F1} dB, null ends at sample {endIndex}");
            Consume(endIndex);
            return true;
        }

        private static async Task ReadExact(Stream stream, byte[] buffer, CancellationToken token)
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), token);
                if (read == 0) throw new EndOfStreamException();
                offset += read;
            }
        }
    }
}
