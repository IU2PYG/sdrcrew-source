using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using SDRCrew.Web.Models;

namespace SDRCrew.Web.Services
{
    // Receive-only SSTV (Slow-Scan TV) image decoder. Like DigitalModeEngine, it runs on the same
    // 8kHz mono USB-demodulated audio SpectrumViewModel otherwise sends to the speaker - HF SSTV is
    // conventionally transmitted the same way as FT8/FT4 (audio tones inside a USB passband).
    //
    // Algorithm: continuously estimate the instantaneous audio frequency (quadrature-mix the real
    // signal down to baseband around 1700 Hz, low-pass, then the same atan2(cross,dot) FM-discriminator
    // trick Demodulator.cs already uses for NFM - just applied to a real audio signal instead of IQ).
    // Every SSTV transmission starts with a VIS header (two 300ms 1900Hz leader tones around a 10ms
    // 1200Hz break, then a 1200Hz start bit and 7 data + 1 parity + 1 stop bit at 30ms/bit, 1300Hz=0
    // /1100Hz=1, LSB first) that announces which of the ~30 standard SSTV modes follows. This engine
    // recognises three of the most common ones in real ham traffic - Martin M1, Scottie S1, Robot 36 -
    // and reconstructs a color image by resyncing to each mode's own sync pulse (1200 Hz) every scan
    // line/period, the same way real decoders absorb TX/RX soundcard clock drift instead of trusting
    // free-running nominal timing. All timing constants below were checked against pySSTV's own
    // encoder source (github.com/dnet/pySSTV, pysstv/sstv.py + color.py) rather than secondary
    // documentation, since a transcription error there would just produce a skewed/garbled image.
    //
    // At 8kHz (the only rate SpectrumEngine's audio path provides) pixel dwell time is only ~1-4
    // samples - adequate for the ~3-3.7 samples/pixel Martin/Scottie scans, marginal for Robot 36's
    // 44ms chroma scan (~1.1 samples/pixel): expect visibly softer color detail on Robot 36 receptions.
    public sealed class SstvEngine : IDisposable
    {
        private const int Fs = 8_000;

        // SDRCREW_SSTV_DIR redirects the gallery (test harnesses must not write into the user's pictures)
        /// <summary>Clean up complete pictures after reception (speckle removal, levels, sharpening); the untouched one goes to Originali\.</summary>
        public static bool EnhanceImages { get; set; } = true;

        public static string GalleryFolder => Environment.GetEnvironmentVariable("SDRCREW_SSTV_DIR") is { Length: > 0 } d ? d
            : PlatformPaths.Under(PlatformPaths.Pictures, "SSTV");

        public event Action<SstvMode, int, int>? ImageStarted; // mode, width, height
        public event Action<int, byte[]>? LineDecoded;         // row index, RGB24 bytes (width*3) - for live preview
        public event Action<SstvImageInfo>? ImageSaved;
        public event Action<string>? StatusChanged;

        private readonly object _lock = new();
        // How far the receiver's tuning is from the transmitter's, in Hz: an SSB radio a little off frequency shifts every tone by
        // the same amount. Measured on the VIS header's leader tones (nominally 1900 Hz) and then taken out of every frequency of
        // the image, so the picture decodes with the usual 1500..2300 Hz scale and 1200 Hz sync. Without it a 100 Hz error lost
        // the whole reception (the VIS never matched its fixed windows).
        private double _offsetHz;
        private double _curWeight = 1;
        private volatile bool _running;
        private readonly FreqTracker _tracker = new();

        public bool IsRunning => _running;

        private void Report(string s) { AppLog.Write("SSTV", s); StatusChanged?.Invoke(s); }

        public void Start()
        {
            lock (_lock)
            {
                _running = true;
                AppLog.Write("SSTV", "decoder avviato, in attesa del segnale (cerca l'intestazione VIS)");
                _state = State.Searching;
                _visPhase = VisPhase.Leader1;
                _run = 0;
                _badness = 0; _leaderSum = 0; _leaderN = 0; _cand = 0; _offsetHz = 0;
                ClearSyncTrain();
                BufClear();
                _syncIdx = -1;
            }
        }

        public void Stop()
        {
            lock (_lock) { _running = false; }
        }

        public void Feed(ReadOnlySpan<byte> pcmBytes)
        {
            if (!_running || pcmBytes.Length < 2) return;
            lock (_lock)
            {
                if (!_running) return;
                var n = pcmBytes.Length / 2;
                for (var i = 0; i < n; i++)
                {
                    var sample = (short)(pcmBytes[i * 2] | (pcmBytes[i * 2 + 1] << 8));
                    var freq = _tracker.Step(sample / 32768.0);
                    _absIdx++;
                    if (_state == State.Searching)
                    {
                        RememberSample(freq, _tracker.Weight);
                        StepVisSearch(_tracker.Smoothed);
                        if (_state == State.Searching) StepSyncTrain(_tracker.Smoothed);
                    }
                    else { _curWeight = _tracker.Weight; StepImage(freq - _offsetHz); }
                }
            }
        }

        public void Dispose() => Stop();

        private static int Samples(double ms) => (int)Math.Round(ms * Fs / 1000.0);

        // ================================================================== start without a VIS header
        // A VIS header is easy to lose (a fade, a burst of QRM, tuning in half way through): the picture that follows is intact but never
        // starts. Every line of every mode begins with a sync pulse (1200 Hz, 4.9-20 ms) and the lines come at a period that is specific to
        // the mode, so a regular train of such pulses identifies the mode all the same (the way MMSSTV's "auto start" does). The samples
        // of the last seconds are kept (frequency + weight, as the image decoder wants them) so that the picture is decoded from the first
        // pulse of the train, not from the moment the train was recognised.
        private readonly List<float> _hF = new(), _hW = new();
        private long _absIdx;               // number of samples fed so far
        private long _hBase;                // absolute index of _hF[0]
        private const int HistorySeconds = 40;

        private void ClearSyncTrain() { _pulses.Clear(); _inLow = false; _hF.Clear(); _hW.Clear(); _hBase = _absIdx; }

        private void RememberSample(double f, double w)
        {
            _hF.Add((float)f); _hW.Add((float)w);
            if (_hF.Count > (HistorySeconds + 2) * Fs)
            {
                _hF.RemoveRange(0, Fs); _hW.RemoveRange(0, Fs); _hBase += Fs;
            }
        }

        private readonly record struct SyncPulse(long Start, int Len, double MeanHz);
        private readonly List<SyncPulse> _pulses = new();
        private bool _inLow; private long _lowStart; private readonly List<double> _lowVals = new();

        // modes a pulse train can name: (mode, sync pulse ms, period ms), in order of preference when two share a period
        private static readonly (SstvMode Mode, double SyncMs, double PeriodMs)[] TrainModes = BuildTrainModes();

        private static (SstvMode, double, double)[] BuildTrainModes()
        {
            var list = new List<(SstvMode, double, double)>();
            foreach (var m in Enum.GetValues<SstvMode>())
            {
                if (m is SstvMode.MartinM3 or SstvMode.MartinM4) continue;                // same line time as M1/M2 (half the lines): not told apart by the train
                if (SstvModeInfo.Seq(m) is { } q) list.Add((m, q.SyncMs, q.LineMs));
                else if (SstvModeInfo.Bw(m) is { } b) list.Add((m, b.SyncMs, b.LineMs));
                else if (SstvModeInfo.Yuv(m) is { } y) list.Add((m, 9.0, y.LineMs));
                else if (SstvModeInfo.IsScottie(m)) list.Add((m, 9.0, 13.5 + 3 * SstvModeInfo.ScanMs(m)));
                else if (SstvModeInfo.IsPd(m)) list.Add((m, 20.0, 22.08 + 4 * SstvModeInfo.ScanMs(m)));
                else if (m == SstvMode.Robot36) list.Add((m, 9.0, 150.0));
            }
            return list.ToArray();
        }

        private void StepSyncTrain(double smoothed)
        {
            // 1400 Hz: between the 1200 Hz pulse and the darkest picture tone (1500 Hz), leaving room for a few tens of Hz of tuning error
            var low = smoothed is < 1400 and > 800;
            if (low)
            {
                if (!_inLow) { _inLow = true; _lowStart = _absIdx; _lowVals.Clear(); }
                _lowVals.Add(smoothed);
                return;
            }
            if (!_inLow) return;
            _inLow = false;
            var len = (int)(_absIdx - _lowStart);
            if (len < Samples(2.5) || len > Samples(28)) return;
            // centre half of the pulse only: the edges are smeared by the 1 ms smoothing and would pull the mean up
            var a = _lowVals.Count / 4; var b = _lowVals.Count - a;
            double sum = 0; for (var i = a; i < b; i++) sum += _lowVals[i];
            _pulses.Add(new SyncPulse(_lowStart, len, sum / Math.Max(1, b - a)));
            while (_pulses.Count > 24 || (_pulses.Count > 0 && _absIdx - _pulses[0].Start > HistorySeconds * Fs)) _pulses.RemoveAt(0);
            TryStartFromSyncTrain();
        }

        private void TryStartFromSyncTrain()
        {
            const int MinHits = 5;
            if (_pulses.Count < MinHits) return;
            var last = _pulses[^1];
            var lastCentre = last.Start + last.Len / 2.0;
            (SstvMode Mode, int Hits, double Err, long First, double Offset)? best = null;

            foreach (var (mode, syncMs, periodMs) in TrainModes)
            {
                var period = periodMs * Fs / 1000.0;
                var syncLen = syncMs * Fs / 1000.0;
                var tol = Math.Max(Samples(2.0), 0.005 * period);
                var hits = 0; var err = 0.0; var first = last.Start; var maxK = 0;
                var offs = new List<double>();
                for (var i = _pulses.Count - 1; i >= 0 && i >= _pulses.Count - 14; i--)
                {
                    var q = _pulses[i];
                    var d = lastCentre - (q.Start + q.Len / 2.0);
                    var k = (int)Math.Round(d / period);
                    if (k > 14) break;
                    var e = Math.Abs(d - k * period);
                    // the pulse must also have the length of this mode's sync (its edges are smoothed, so allow plenty)
                    if (e > tol || q.Len < 0.55 * syncLen || q.Len > 1.9 * syncLen + Samples(1.5)) continue;
                    hits++; err += e; maxK = Math.Max(maxK, k); first = Math.Min(first, q.Start);
                    offs.Add(q.MeanHz - 1200);
                }
                if (hits < MinHits || maxK > hits + 3) continue;   // a pulse or two may be lost in the noise, not more
                offs.Sort();
                var off = offs[offs.Count / 2];
                if (Math.Abs(off) > 250) continue;
                var score = hits - err / (hits * (double)tol) * 0.5;
                if (best is not { } b || score > b.Hits - b.Err / (b.Hits * (double)tol) * 0.5) best = (mode, hits, err, first, off);
            }
            if (best is not { } chosen) return;
            StartFromSyncTrain(chosen.Mode, chosen.First, chosen.Offset);
        }

        private void StartFromSyncTrain(SstvMode mode, long firstPulseStartAbs, double offset)
        {
            // Where the decoder's buffer has to begin so that the first pulse is where the mode's driver expects it (see StepSyncAnchored /
            // StepScottie): a few ms before the pulse, and for Scottie two colour scans before it (Green and Blue of the line it ends).
            var lead = SstvModeInfo.IsScottie(mode) ? Samples(2 * SstvModeInfo.ScanMs(mode) + 3.0) : ExpectedSyncSamples;
            var startIdx = (int)Math.Max(0, firstPulseStartAbs - lead - _hBase);
            var f = _hF.GetRange(startIdx, _hF.Count - startIdx);
            var w = _hW.GetRange(startIdx, _hW.Count - startIdx);

            _offsetHz = offset;
            _tracker.SetBand(FreqTracker.ImageBandLo + _offsetHz, FreqTracker.ImageBandHi + _offsetHz);
            _pulses.Clear(); _inLow = false; _hF.Clear(); _hW.Clear(); _hBase = _absIdx;
            BeginImage(mode, noVis: true);
            // the samples since the first pulse go through the image decoder now, exactly as if they had just arrived
            for (var i = 0; i < f.Count && _state != State.Searching; i++)
            {
                _curWeight = w[i];
                StepImage(f[i] - _offsetHz);
            }
        }

        // ================================================================== VIS header detection
        private enum VisPhase { Leader1, Break, Leader2, StartBit, Bits }
        private VisPhase _visPhase = VisPhase.Leader1;
        private int _run;
        private int _bitsElapsed;
        private readonly double[] _bitSum = new double[8];
        private readonly int[] _bitCount = new int[8];

        private static readonly int LeaderMinSamples = Samples(200);     // nominal 300ms leader - tolerant of AGC ramp-up
        private static readonly int BreakMinSamples = Samples(3);
        private static readonly int BreakMaxSamples = Samples(30);       // nominal 10ms break
        private static readonly int StartBitConfirmSamples = Samples(15); // nominal 30ms start bit
        private static readonly int BitSamples = Samples(30);
        // "Badness" leaky bucket: how confident we are that the expected tone has genuinely ended,
        // rather than the estimator just glitching on one noisy sample. A real bug found live: the
        // original code reset _run to 0 on a SINGLE off-band sample, zero tolerance - fine against the
        // noise-free synthetic signal this decoder was validated with, but on any real (especially
        // weak) HF signal the frequency estimate glitches often enough that the leader's ~1600-sample
        // run could never accumulate, so nothing ever decoded. A flat "N consecutive misses" tolerance
        // was tried first and caught by a synthetic clean-signal regression test built to verify this
        // fix: with N big enough to bridge realistic noise it was also bigger than the ~10ms Break
        // itself, so Break got swallowed as "just a glitch in the leader" and the state machine never
        // left Leader1 at all - worse than the bug it was meant to fix. This leaky bucket fixes both
        // problems at once: a hit (in-zone sample) recovers badness faster than a miss accumulates it,
        // so scattered noise throughout a real tone barely registers (recovers within a sample or two),
        // while a sustained absence - Break's own ~80 samples, or a genuinely dead/wrong band - still
        // reaches the threshold quickly since nothing is recovering it.
        private const int MissPenalty = 1;
        private const int HitRecovery = 3;
        // 40 is a hard-tested balance, not a round-number guess: raising it further (tried 50, 60)
        // gave zero extra noise tolerance in testing but did break the clean-signal regression test at
        // 60, because it left less than BreakMinSamples of real Break duration remaining once it fires
        // partway through the ~80-sample Break - the same class of bug as the original flat-tolerance
        // attempt, just needing more noise to trigger it. Verified with a synthetic-audio harness (real
        // waveform + additive Gaussian noise through the actual Hilbert-transform discriminator, not a
        // shortcut on the frequency estimate) across a 24dB->4dB SNR sweep: reliably detects VIS down to
        // ~16dB SNR, still fails below ~12dB - a real, measured improvement over zero noise tolerance,
        // not a full fix for arbitrarily weak signals.
        private const int BadnessThreshold = 40;
        private int _badness;

        // Leader / break / start-bit zones follow the tuning offset measured on the leader tones: in Leader1 the offset is not known
        // yet, so that phase accepts anything within +-250 Hz of 1900 and averages what it sees.
        private double _cand;                          // offset candidate (Hz): measured leader frequency - 1900
        private double _leaderSum; private int _leaderN;      // _leaderSum is a running mean (see LeaderMean) of the tone, not a plain sum
        private const double ZoneHz = 170;

        // Running mean of the leader tone over (at most) its last ~300 in-zone samples. A plain mean of the whole run is wrong: in noise the
        // wide zone is hit often enough that the "run" starts long before the tone does, and the offset would be averaged over that noise too.
        private void LeaderMean(double f)
        {
            _leaderN++;
            _leaderSum += (f - _leaderSum) / Math.Min(_leaderN, 300);
        }

        private void StepVisSearch(double f)
        {
            var wide = _visPhase == VisPhase.Leader1;
            // zones are wider than the tolerance on purpose: a zone edge close to the tone clips the noise's upper tail and the mean of what is left is biased low
            // (the measured offset came out at 60-70% of the real one at +100..+200 Hz)
            var high = wide ? f is >= 1550 and <= 2300 : Math.Abs(f - (1900 + _cand)) <= 260;
            var low = Math.Abs(f - (1200 + (wide ? 0 : _cand))) <= (wide ? 150 : ZoneHz);

            switch (_visPhase)
            {
                case VisPhase.Leader1:
                    // Wait for the tone to actually LEAVE the leader zone (a real leader keeps running
                    // for its full ~300ms) rather than jumping phase the instant the minimum is reached
                    // while the tone is still high - that previously misfired mid-leader.
                    if (high) { _run++; LeaderMean(f); _badness = Math.Max(0, _badness - HitRecovery); }
                    else if ((_badness += MissPenalty) > BadnessThreshold)
                    {
                        if (_run >= LeaderMinSamples && _leaderN > 0)
                        {
                            _cand = _leaderSum - 1900;
                            _visPhase = VisPhase.Break;
                        }
                        _run = 0; _badness = 0; _leaderSum = 0; _leaderN = 0;
                    }
                    break;

                case VisPhase.Break:
                    if (low)
                    {
                        _run++; _badness = Math.Max(0, _badness - HitRecovery);
                        if (_run > BreakMaxSamples) { _visPhase = VisPhase.Leader1; _run = 0; _badness = 0; }
                    }
                    else if (high)
                    {
                        _visPhase = _run >= BreakMinSamples ? VisPhase.Leader2 : VisPhase.Leader1;
                        _run = 1; _badness = 0; _leaderSum = f; _leaderN = 1;
                    }
                    else if ((_badness += MissPenalty) > BadnessThreshold) { _visPhase = VisPhase.Leader1; _run = 0; _badness = 0; }
                    break;

                case VisPhase.Leader2:
                    if (high) { _run++; LeaderMean(f); _badness = Math.Max(0, _badness - HitRecovery); }
                    else if ((_badness += MissPenalty) > BadnessThreshold)
                    {
                        if (_run >= LeaderMinSamples)
                        {
                            if (_leaderN > 0) _cand = (_cand + 2 * (_leaderSum - 1900)) / 3; // two leaders; the second one is measured around the first estimate, so it counts double
                            _visPhase = VisPhase.StartBit;
                        }
                        _run = 0; _badness = 0; _leaderSum = 0; _leaderN = 0;
                    }
                    break;

                case VisPhase.StartBit:
                    if (low)
                    {
                        _run++; _badness = Math.Max(0, _badness - HitRecovery);
                        if (_run >= StartBitConfirmSamples)
                        {
                            _visPhase = VisPhase.Bits;
                            _bitsElapsed = _run;
                            Array.Clear(_bitSum);
                            Array.Clear(_bitCount);
                        }
                    }
                    else if (high) { _visPhase = VisPhase.Leader1; _run = 1; _badness = 0; _leaderSum = f; _leaderN = 1; }
                    else if ((_badness += MissPenalty) > BadnessThreshold) { _run = 0; _badness = 0; }
                    break;

                case VisPhase.Bits:
                    var slot = _bitsElapsed / BitSamples; // 0 = rest of start bit, 1..7 = data, 8 = parity, 9 = stop
                    if (slot is >= 1 and <= 8)
                    {
                        var within = _bitsElapsed - slot * BitSamples;
                        if (within >= BitSamples / 4 && within <= BitSamples * 3 / 4)
                        {
                            _bitSum[slot - 1] += f;
                            _bitCount[slot - 1]++;
                        }
                    }
                    else if (slot >= 10)
                    {
                        FinishVis();
                        return;
                    }
                    _bitsElapsed++;
                    break;
            }
        }

        private void FinishVis()
        {
            var ones = 0;
            var code = 0;
            for (var i = 0; i < 7; i++)
            {
                var avg = _bitCount[i] > 0 ? _bitSum[i] / _bitCount[i] : 1200 + _cand;
                var bit = avg < 1200 + _cand ? 1 : 0;
                code |= bit << i;
                ones += bit;
            }
            var parityAvg = _bitCount[7] > 0 ? _bitSum[7] / _bitCount[7] : 1200 + _cand;
            var parityBit = parityAvg < 1200 + _cand ? 1 : 0;
            var okParity = (ones + parityBit) % 2 == 0;

            _visPhase = VisPhase.Leader1;
            _run = 0;
            _badness = 0; _leaderSum = 0; _leaderN = 0;

            var mode = okParity ? SstvModeInfo.FromVisCode(code) : null;
            if (mode == null)
            {
                Report(okParity ? Loc.T($"VIS sconosciuto (0x{code:x2})", $"Unknown VIS (0x{code:x2})") : Loc.T("VIS: parità errata, scartato", "VIS: wrong parity, discarded"));
                return;
            }
            _offsetHz = Math.Abs(_cand) <= 250 ? _cand : 0;
            _tracker.SetBand(FreqTracker.ImageBandLo + _offsetHz, FreqTracker.ImageBandHi + _offsetHz);
            BeginImage(mode.Value);
        }

        // ==================================================================== image decoding
        private enum State { Searching, ImageMartin, ImageScottie, ImageRobot36, ImagePd, ImageBw, ImageYuv }
        private State _state = State.Searching;

        // How many periods' worth of "still haven't found the next sync" to tolerate before giving up on the
        // whole image (StepSyncAnchored/StepScottie). Real HF SSTV fades/QSB routinely blank the signal for a
        // few hundred ms to a couple of seconds - at the original 1.6x, a single fade past that point (or a
        // moment of interference) aborted the entire reception, even though the same station's signal
        // reliably came back a line or two later. Raised after a live report of receptions on a real HF Kiwi
        // signal getting discarded as "too short" repeatedly; still gives up reasonably quickly (2.5 periods)
        // so a genuine switch to a different station/mode is picked up again without an excessive stall.
        private const double SyncGiveUpFactor = 2.5;

        private SstvMode _mode;
        private int _width, _height;
        private byte[] _imageRgb = Array.Empty<byte>();
        private int _rowsDone;
        private DateTime _imageStartUtc;

        private readonly List<double> _buf = new();
        private readonly List<double> _w = new();      // pulse-pair weight of every sample in _buf (see FreqTracker.Weight)
        private void BufAdd(double f) { _buf.Add(f); _w.Add(_curWeight); }
        private void BufRemove(int n) { _buf.RemoveRange(0, n); _w.RemoveRange(0, n); }
        private void BufClear() { _buf.Clear(); _w.Clear(); }
        private int _syncIdx = -1;

        private bool _scottieFirstPeriod;
        private byte[]? _scottieRow;

        private byte[]? _lastCb, _lastCr;

        private void BeginImage(SstvMode mode, bool noVis = false)
        {
            var (w, h) = SstvModeInfo.Size(mode);
            _mode = mode; _width = w; _height = h;
            _imageRgb = new byte[w * h * 3];
            _rowsDone = 0; _rowsAtLastSync = 0;
            _imageStartUtc = DateTime.UtcNow;
            BufClear();
            _syncIdx = -1; _syncMisses = 0; _awaitFirstSync = true;

            _state = SstvModeInfo.IsMartin(mode) ? State.ImageMartin
                : SstvModeInfo.Bw(mode) != null ? State.ImageBw
                : SstvModeInfo.Yuv(mode) != null ? State.ImageYuv
                : SstvModeInfo.IsScottie(mode) ? State.ImageScottie
                : SstvModeInfo.IsPd(mode) ? State.ImagePd
                : State.ImageRobot36;
            _scanMs = SstvModeInfo.ScanMs(mode);
            if (SstvModeInfo.IsPd(mode)) { _lastCb = new byte[w]; _lastCr = new byte[w]; }

            if (SstvModeInfo.IsScottie(mode)) { _scottieFirstPeriod = true; _scottieRow = null; }
            if (mode == SstvMode.Robot36)
            {
                _lastCb = new byte[w]; _lastCr = new byte[w];
                Array.Fill(_lastCb, (byte)128); Array.Fill(_lastCr, (byte)128);
            }

            ImageStarted?.Invoke(mode, w, h);
            Report(noVis ? Loc.T($"Ricezione {SstvModeInfo.Label(mode)} (intestazione VIS persa: modo riconosciuto dagli impulsi di sincronismo)…", $"Receiving {SstvModeInfo.Label(mode)} (VIS header missed: mode recognised from the sync pulses)…")
                : $"Ricezione {SstvModeInfo.Label(mode)}…");
        }

        // Position of the sync pulse as found by FindSync (the deepest sync-length window) against the true start of the line, in samples;
        // calibrated on synthetic pySSTV signals (picture error against the encoded image is lowest at -1..0, worse by a few pixels beyond +-4).
        private static readonly int SyncBiasSamples = -2;

        private double _scanMs;                    // duration of one colour scan of the current mode

        // period (sync to sync) of the current mode, in ms
        private double PeriodMs => SstvModeInfo.Seq(_mode) is { } seq ? seq.LineMs                 // colour-sequential modes: the table gives the line time
            : SstvModeInfo.Bw(_mode) is { } bw ? bw.LineMs
            : SstvModeInfo.Yuv(_mode) is { } yuv ? yuv.LineMs
            : SstvModeInfo.IsScottie(_mode) ? 13.5 + 3 * _scanMs
            : 22.08 + 4 * _scanMs;                  // PD: sync 20 + porch 2.08 + Y, R-Y, B-Y, Y

        private void StepImage(double f)
        {
            switch (_state)
            {
                case State.ImageMartin: StepSyncAnchored(f, PeriodMs, 2.5, DecodeMartinPeriod); break;
                case State.ImageBw: StepSyncAnchored(f, PeriodMs, 3.0, DecodeBwPeriod); break;
                case State.ImageYuv: StepSyncAnchored(f, PeriodMs, 5.0, DecodeYuvPeriod); break;
                case State.ImagePd: StepSyncAnchored(f, PeriodMs, 10.0, DecodePdPeriod); break;
                case State.ImageRobot36: StepSyncAnchored(f, 150.0, 5.0, DecodeRobot36Period); break;
                case State.ImageScottie: StepScottie(f); break;
            }
        }

        // Shared driver for modes whose sync pulse sits at the very start of each period (Martin, Robot 36):
        // buffer samples until the sync is found near the buffer's start, then until a full period's worth
        // of samples past it have arrived, decode, and slide the window to the sync's expected next position.
        //
        // The sync is looked for in a window around where it is due, with a matched filter (FindSync), and when a pulse is lost in the noise
        // the line is decoded at the predicted position instead of dropping the picture: a few missing sync pulses cost a slightly shifted
        // line, not the whole reception. Only a long run of misses (the signal is really gone) ends the image.
        private int _syncMisses;
        private bool _awaitFirstSync;
        private int _rowsAtLastSync;        // rows done when a sync was last really found: lines after it were free-run guesses
        private const int MinSyncMisses = 12;
        private const double GiveUpAfterMs = 30000;   // a burst of interference or a deep fade of this length is ridden out, the picture goes on afterwards
        private static readonly int ExpectedSyncSamples = Samples(4.0);   // BufRemove keeps the next sync this far from the buffer start

        private void StepSyncAnchored(double f, double periodMs, double minSyncMs, Action<int> decode)
        {
            BufAdd(f);
            if (_syncIdx < 0 && !AcquireSync(Samples(periodMs), 2 * Samples(minSyncMs))) return;

            if (_buf.Count < _syncIdx + Samples(periodMs) + Samples(8)) return;

            decode(_syncIdx + SyncBiasSamples);
            // cut a little BEFORE the next sync is due: the true period is not a whole number of samples, so cutting exactly one rounded
            // period later each time would let the next sync slip out of the front of the buffer, and the picture would drift sideways
            BufRemove(_syncIdx + Samples(periodMs) - ExpectedSyncSamples);
            _syncIdx = -1;

            if (_rowsDone >= _height) FinishImage(partial: false);
        }

        // Finds (or, after a miss, predicts) the sync of the current period; false = not decided yet (wait for more samples) or the image ended.
        private bool AcquireSync(int periodSamples, int syncSamples)
        {
            // first line: the sync can be any time soon after the VIS; later lines: around where the previous period predicts it
            var searchEnd = _awaitFirstSync ? (int)(periodSamples * SyncGiveUpFactor) : ExpectedSyncSamples + Samples(10);
            if (_buf.Count < searchEnd + syncSamples + 2) return false;
            var found = FindSync(syncSamples, 0, searchEnd);
            if (found < 0)
            {
                var maxMisses = Math.Max(MinSyncMisses, Samples(GiveUpAfterMs) / Math.Max(1, periodSamples));
                if (_awaitFirstSync || ++_syncMisses > maxMisses)
                {
                    // the signal is really gone: the lines since the last real sync were only guesses (noise), do not keep them
                    if (!_awaitFirstSync) _rowsDone = Math.Min(_rowsDone, _rowsAtLastSync);
                    FinishImage(partial: true); return false;
                }
                found = ExpectedSyncSamples;           // free-run: the line is decoded where it should be
            }
            else { _syncMisses = 0; _rowsAtLastSync = _rowsDone; }
            _awaitFirstSync = false;
            _syncIdx = found;
            return true;
        }

        // Matched filter for the sync pulse: the mean frequency (weighted by signal strength) over a window as long as the pulse is lowest when
        // the window sits exactly on it, whatever the pixels around it are - a single "frequency below 1350" sample is a lottery in noise.
        // Returns the buffer index where the pulse starts, or -1 when nothing in [from, to) looks like a sync (mean below 1350 Hz).
        private int FindSync(int len, int from, int to)
        {
            var n = Math.Min(_buf.Count, to + len);
            if (n - from < len) return -1;
            var cw = new double[n - from + 1]; var cf = new double[n - from + 1];
            for (var i = from; i < n; i++)
            {
                var w = _w[i];
                cw[i - from + 1] = cw[i - from] + w;
                cf[i - from + 1] = cf[i - from] + w * Math.Clamp(_buf[i], 1000.0, 2700.0);
            }
            double Mean(int i) { var sw = cw[i - from + len] - cw[i - from]; return sw > 1e-9 ? (cf[i - from + len] - cf[i - from]) / sw : 9999; }

            var first = -1;
            for (var i = from; i + len <= n && i < to; i++)
                if (Mean(i) < 1350) { first = i; break; }
            if (first < 0) return -1;
            // within one pulse length of the first hit, the deepest window is the aligned one
            var best = first; var bestMean = Mean(first);
            for (var i = first + 1; i + len <= n && i <= first + len; i++)
            {
                var m = Mean(i);
                if (m < bestMean) { bestMean = m; best = i; }
            }
            return best;
        }

        // Scottie's sync pulse sits between the Blue and Red scans of the SAME transmitted line, not at
        // the line boundary: one sync-to-sync period therefore carries Red(row) followed by Green(row+1)
        // and Blue(row+1) - the row that started the period is only completed once its Red arrives.
        private void StepScottie(double f)
        {
            BufAdd(f);
            var period = PeriodMs; var seg = _scanMs - 1.5;             // 13.5 + 3 scans; each scan is shown for scan - 1.5 ms (settling)
            const double syncMs = 9.0;

            if (_scottieFirstPeriod)
            {
                // No sync at the very start: content is Green(0) then Blue(0), ending at the first sync.
                if (!AcquireSync(Samples(period), Samples(syncMs))) return;
                var found = _syncIdx; _syncIdx = -1;
                _awaitFirstSync = false;
                _scottieRow = new byte[_width * 3];
                DecodeChannelInto(_scottieRow, 1, SyncBiasSamples + Samples(1.5), Samples(seg));   // Green(0)
                DecodeChannelInto(_scottieRow, 2, SyncBiasSamples + Samples(_scanMs + 3.0), Samples(seg)); // Blue(0)
                BufRemove(Math.Max(0, found - ExpectedSyncSamples));
                _scottieFirstPeriod = false;
                return;
            }

            if (_syncIdx < 0 && !AcquireSync(Samples(period), Samples(syncMs))) return;

            if (_buf.Count < _syncIdx + Samples(period) + Samples(8)) return;

            DecodeChannelInto(_scottieRow!, 0, _syncIdx + SyncBiasSamples + Samples(10.5), Samples(seg)); // Red(row)
            EmitRow(_scottieRow!);

            if (_rowsDone < _height)
            {
                _scottieRow = new byte[_width * 3];
                DecodeChannelInto(_scottieRow, 1, _syncIdx + SyncBiasSamples + Samples(_scanMs + 12.0), Samples(seg)); // Green(row+1)
                DecodeChannelInto(_scottieRow, 2, _syncIdx + SyncBiasSamples + Samples(2 * _scanMs + 13.5), Samples(seg)); // Blue(row+1)
            }

            BufRemove(_syncIdx + Samples(period) - ExpectedSyncSamples);      // see StepSyncAnchored: keep the next sync inside the buffer
            _syncIdx = -1;

            if (_rowsDone >= _height) FinishImage(partial: false);
        }

        // Colour-sequential modes (Martin, Wraase SC2, Pasokon): sync, porch, then three scans in the mode's own colour order.
        private void DecodeMartinPeriod(int syncIdx)
        {
            var s = SstvModeInfo.Seq(_mode)!;
            var row = new byte[_width * 3];
            var first = s.SyncMs + s.PorchMs;
            for (var i = 0; i < 3; i++)
                DecodeChannelInto(row, s.Order[i], syncIdx + Samples(first + i * (s.ScanMs + s.SeptrMs)), Samples(s.ScanMs));
            EmitRow(row);
            if (s.DoubleLines) EmitRow(row);   // M3/M4: every transmitted line is shown twice
        }

        // Robot 24 / Robot 72: sync 9 + porch 3, Y, [separator 4.5 + porch 1.5], R-Y, [separator + porch], B-Y (the separators are not read: positions are fixed).
        private void DecodeYuvPeriod(int syncIdx)
        {
            var s = SstvModeInfo.Yuv(_mode)!;
            double yStart = 12.0, vStart = yStart + s.YMs + 6.0, uStart = vStart + s.ChromaMs + 6.0;
            var yRow = new byte[_width * 3]; var vRow = new byte[_width * 3]; var uRow = new byte[_width * 3];
            DecodeChannelInto(yRow, 0, syncIdx + Samples(yStart), Samples(s.YMs));
            DecodeChannelInto(vRow, 0, syncIdx + Samples(vStart), Samples(s.ChromaMs));
            DecodeChannelInto(uRow, 0, syncIdx + Samples(uStart), Samples(s.ChromaMs));
            var row = new byte[_width * 3];
            for (var x = 0; x < _width; x++)
            {
                var (r, g, b) = YCbCrToRgb(yRow[x * 3], uRow[x * 3], vRow[x * 3]);   // cb = U (B-Y), cr = V (R-Y)
                row[x * 3] = r; row[x * 3 + 1] = g; row[x * 3 + 2] = b;
            }
            EmitRow(row);
            if (s.DoubleLines) EmitRow(row);
        }

        // Grey-scale modes (Robot BW, FAX480): sync, then one luminance scan.
        private void DecodeBwPeriod(int syncIdx)
        {
            var b = SstvModeInfo.Bw(_mode)!;
            var grey = new byte[_width * 3];
            DecodeChannelInto(grey, 0, syncIdx + Samples(b.SyncMs), Samples(b.ScanMs));
            for (var x = 0; x < _width; x++) { grey[x * 3 + 1] = grey[x * 3]; grey[x * 3 + 2] = grey[x * 3]; }
            EmitRow(grey);
            if (b.DoubleLines) EmitRow(grey);
        }

        // PD modes: one sync starts a pair of lines: Y of the first line, R-Y and B-Y shared by both lines, Y of the second line.
        private void DecodePdPeriod(int syncIdx)
        {
            var start = syncIdx + Samples(20.0 + 2.08);
            var t = Samples(_scanMs);
            var guard = Math.Min(EdgeGuardSamples, t / 4);
            double Pix(int seg, int x) => PixelAt(start + seg * t + guard + (int)((x + 0.5) * (t - 2 * guard) / _width), (double)(t - 2 * guard) / _width);
            var row0 = new byte[_width * 3]; var row1 = new byte[_width * 3];
            for (var x = 0; x < _width; x++)
            {
                var y0 = FreqToByte(Pix(0, x)); var cr = FreqToByte(Pix(1, x)); var cb = FreqToByte(Pix(2, x)); var y1 = FreqToByte(Pix(3, x));
                var (r0, g0, b0) = YCbCrToRgb(y0, cb, cr);
                var (r1, g1, b1) = YCbCrToRgb(y1, cb, cr);
                row0[x * 3] = r0; row0[x * 3 + 1] = g0; row0[x * 3 + 2] = b0;
                row1[x * 3] = r1; row1[x * 3 + 1] = g1; row1[x * 3 + 2] = b1;
            }
            EmitRow(row0);
            EmitRow(row1);
        }

        private void DecodeRobot36Period(int syncIdx)
        {
            var yStart = syncIdx + Samples(9.0 + 3.0); // SYNC (9ms) + SYNC_PORCH (3ms)
            var ySamples = Samples(88.0);
            var yGuard = Math.Min(EdgeGuardSamples, ySamples / 4);
            var y = new double[_width];
            for (var x = 0; x < _width; x++)
                y[x] = PixelAt(yStart + yGuard + (int)((x + 0.5) * (ySamples - 2 * yGuard) / _width), (double)(ySamples - 2 * yGuard) / _width);

            var indicatorStart = yStart + ySamples;
            var indicatorFreq = AverageRange(indicatorStart, Samples(4.5));
            var isCb = indicatorFreq > 1900;   // (the buffer already has the tuning offset taken out) // FREQ_WHITE(2300)=Cb follows, FREQ_BLACK(1500)=Cr follows

            var chromaStart = indicatorStart + Samples(4.5) + Samples(1.5); // + PORCH (1900Hz, 1.5ms)
            var cSamples = Samples(44.0);
            var cGuard = Math.Min(EdgeGuardSamples, cSamples / 4);
            var chromaOut = isCb ? _lastCb! : _lastCr!;
            for (var x = 0; x < _width; x++)
                chromaOut[x] = FreqToByte(PixelAt(chromaStart + cGuard + (int)((x + 0.5) * (cSamples - 2 * cGuard) / _width), (double)(cSamples - 2 * cGuard) / _width));

            var row = new byte[_width * 3];
            for (var x = 0; x < _width; x++)
            {
                var (r, g, b) = YCbCrToRgb(FreqToByte(y[x]), _lastCb![x], _lastCr![x]);
                row[x * 3] = r; row[x * 3 + 1] = g; row[x * 3 + 2] = b;
            }
            EmitRow(row);
        }

        // Kept away from the first/last couple of ms of every scan segment: right at a channel's own
        // boundary the tone is still transitioning out of the previous segment's frequency (any real
        // filter - the Hilbert transformer here included - takes a few samples to settle after a sharp
        // tone change), so sampling exactly at the geometric edge reads a blend of two pixels' worth of
        // tone instead of the intended one. Inset the 0..width-1 mapping into the segment's stable middle.
        private static readonly int EdgeGuardSamples = Samples(2.8);

        private void DecodeChannelInto(byte[] row, int channel, int startSample, int durSamples)
        {
            var guard = Math.Min(EdgeGuardSamples, durSamples / 4);
            var effStart = startSample + guard;
            var effDur = durSamples - 2 * guard;
            for (var x = 0; x < _width; x++)
            {
                var center = effStart + (int)((x + 0.5) * effDur / _width);
                row[x * 3 + channel] = FreqToByte(PixelAt(center, (double)effDur / _width));
            }
        }

        // Value of one pixel: the weighted mean of the frequency over (most of) the pixel's own span instead of a single sample at its
        // centre. A single sample of a noisy FM-discriminator output is a lottery; the mean over the 2-4 samples a pixel lasts, weighted by the
        // pulse-pair amplitude so a sample drowned in noise barely counts, is what makes weak pictures readable.
        private double PixelAt(int center, double pixelSamples)
        {
            var half = Math.Max(0, (int)Math.Round(pixelSamples * 0.4));
            var lo = Math.Clamp(center - half, 0, _buf.Count - 1);
            var hi = Math.Clamp(center + half, 0, _buf.Count - 1);
            double sw = 0, sf = 0;
            for (var i = lo; i <= hi; i++)
            {
                var w = _w[i];
                sw += w; sf += w * Math.Clamp(_buf[i], 1100.0, 2700.0);
            }
            return sw > 1e-9 ? sf / sw : SampleAt(center);
        }

        private double SampleAt(int idx)
        {
            idx = Math.Clamp(idx, 0, _buf.Count - 1);
            return _buf[idx];
        }

        private double AverageRange(int startSample, int durSamples)
        {
            var lo = Math.Clamp(startSample, 0, _buf.Count - 1);
            var hi = Math.Clamp(startSample + durSamples, 0, _buf.Count - 1);
            if (hi <= lo) return SampleAt(lo);
            double sum = 0; var n = 0;
            for (var i = lo; i < hi; i++) { sum += _buf[i]; n++; }
            return n > 0 ? sum / n : SampleAt(lo);
        }

        // Frequency (1500 Hz black .. 2300 Hz white) to an 8-bit sample level.
        private static byte FreqToByte(double freq) => (byte)Math.Clamp((freq - 1500.0) / 800.0 * 255.0, 0, 255);

        // ITU-R BT.601 full-range YCbCr -> RGB (matches PIL's Image.convert('YCbCr'), which is what
        // pySSTV - and therefore every SSTV encoder compatible with it - uses to build Robot 36 frames).
        private static (byte r, byte g, byte b) YCbCrToRgb(byte y, byte cb, byte cr)
        {
            var r = y + 1.402 * (cr - 128);
            var g = y - 0.344136 * (cb - 128) - 0.714136 * (cr - 128);
            var b = y + 1.772 * (cb - 128);
            return ((byte)Math.Clamp(r, 0, 255), (byte)Math.Clamp(g, 0, 255), (byte)Math.Clamp(b, 0, 255));
        }

        // The only sub-1350Hz content during image decode is a genuine sync pulse - pixel/separator
        // tones never go below 1500Hz (black) - so the first qualifying run in the buffer is always it.
        private int FindFirstSyncRun(int minDurSamples)
        {
            var i = 0;
            while (i < _buf.Count)
            {
                if (_buf[i] < 1350)
                {
                    var start = i;
                    while (i < _buf.Count && _buf[i] < 1350) i++;
                    if (i - start >= minDurSamples) return start;
                }
                else i++;
            }
            return -1;
        }

        private void EmitRow(byte[] rowRgb)
        {
            if (_rowsDone >= _height) return;
            Buffer.BlockCopy(rowRgb, 0, _imageRgb, _rowsDone * _width * 3, _width * 3);
            LineDecoded?.Invoke(_rowsDone, rowRgb);
            _rowsDone++;
        }

        private void FinishImage(bool partial)
        {
            var rows = _rowsDone;
            _state = State.Searching;
            _visPhase = VisPhase.Leader1;
            _run = 0;
            _badness = 0; _leaderSum = 0; _leaderN = 0; _cand = 0; _offsetHz = 0;
            _tracker.SetBand(FreqTracker.SearchBandLo, FreqTracker.SearchBandHi);
            ClearSyncTrain();
            BufClear();
            _syncIdx = -1;
            _scottieRow = null;

            if (rows < 8)
            {
                Report("Ricezione interrotta (troppo corta, scartata)");
                return;
            }

            var rgb = _imageRgb;
            var w = _width; var h = _height; var mode = _mode; var startUtc = _imageStartUtc;
            if (partial && rows < h)
            {
                for (var i = rows * w * 3; i < rgb.Length; i++) rgb[i] = 96; // mid-gray fill for the undecoded tail
            }

            _ = Task.Run(() => SaveImage(rgb, w, h, mode, startUtc, partial, rows, h));
        }

        private void SaveImage(byte[] rgb, int w, int h, SstvMode mode, DateTime startUtc, bool partial, int rows, int height)
        {
            try
            {
                Directory.CreateDirectory(GalleryFolder);
                var path = Path.Combine(GalleryFolder,
                    $"SDRCrew_SSTV_{startUtc:yyyyMMdd_HHmmss}_{mode}{(partial ? "_incompleta" : "")}.png");
                if (EnhanceImages && !partial)
                {
                    // the picture as demodulated is kept in Originali\, the cleaned-up one is what the gallery shows
                    var origDir = Path.Combine(GalleryFolder, "Originali");
                    Directory.CreateDirectory(origDir);
                    PngEncoder.Write(Path.Combine(origDir, Path.GetFileName(path)), w, h, rgb);
                    rgb = SstvImageEnhancer.Enhance(rgb, w, h);
                }
                PngEncoder.Write(path, w, h, rgb);
                ImageSaved?.Invoke(new SstvImageInfo(path, startUtc, mode, w, h, partial));
                Report(partial ? Loc.T($"Immagine incompleta salvata ({rows}/{height} righe)", $"Incomplete image saved ({rows}/{height} rows)") : Loc.T("Immagine salvata", "Image saved"));
            }
            catch (Exception ex)
            {
                Report(Loc.T("Errore salvataggio SSTV: ", "SSTV save error: ") + ex.Message);
            }
        }

        // Instantaneous audio frequency via a discrete Hilbert transformer: z[n] = x[n-M] + j*H{x}[n]
        // is the analytic signal of the real audio, so it rotates at the tone's OWN frequency with no
        // mixing/image term to reject - unlike quadrature-mixing to a fixed center frequency, which
        // breaks down here (at Fs=8000 the image of a ~2300 Hz tone lands at/over Nyquist and can't be
        // filtered out without a low-pass slow enough to smear every pixel together). The same
        // atan2(cross,dot) discriminator Demodulator.cs uses for NFM then reads the frequency straight
        // off consecutive analytic samples. Short (15-tap) windowed-sinc FIR: enough phase accuracy
        // across the working 1100-2300 Hz band while keeping group delay (7 samples, ~0.9ms) from
        // smearing more than a couple of pixels even on the fastest scans.
        private sealed class FreqTracker
        {
            private const double SampleRateHz = Fs;
            private const int M = 7; // half-length: taps at odd offsets -M..M
            private static readonly double[] Taps = BuildHilbertTaps(M);

            public double Weight { get; private set; }
            public double Smoothed { get; private set; }
            private readonly double[] _ringRe = new double[8], _ringIm = new double[8];
            private int _ringPos;
            private double _sumRe, _sumIm;
            private readonly double[] _hist = new double[2 * M + 1];
            private int _head;
            private double _prevI = 1, _prevQ;

            private static double[] BuildHilbertTaps(int m)
            {
                var n = 2 * m + 1;
                var taps = new double[n];
                for (var k = -m; k <= m; k++)
                {
                    if (k == 0 || k % 2 == 0) continue;
                    var ideal = 2.0 / (Math.PI * k);
                    var window = 0.54 - 0.46 * Math.Cos(2 * Math.PI * (k + m) / (n - 1)); // Hamming
                    taps[k + m] = ideal * window;
                }
                return taps;
            }

            // Band-pass 850-2650 Hz in front of the Hilbert stage: SSTV only lives between 1100 and 2400 Hz, so everything else the SSB
            // passband lets through is pure noise (about 45% of it at 300-2800 Hz). Linear-phase FIR, delay = BandpassM samples.
            public const int BandpassM = 16;
            private double[] _bpTaps = BuildBandpass(BandpassM, SearchBandLo, SearchBandHi);
            // While looking for a VIS header the receiver's tuning error is unknown (+-250 Hz), so the band is wide; once the leader tones
            // have measured it, the band closes to what the picture needs, shifted by that error: narrower means less noise (about 3 dB).
            public const double SearchBandLo = 700, SearchBandHi = 2800, ImageBandLo = 850, ImageBandHi = 2650;
            public void SetBand(double lo, double hi) => _bpTaps = BuildBandpass(BandpassM, lo, hi);
            private readonly double[] _bpHist = new double[2 * BandpassM + 1];
            private int _bpHead;

            private static double[] BuildBandpass(int m, double f1, double f2)
            {
                var t = new double[2 * m + 1];
                for (var k = -m; k <= m; k++)
                {
                    var ideal = k == 0 ? 2 * (f2 - f1) / Fs : (Math.Sin(2 * Math.PI * f2 * k / Fs) - Math.Sin(2 * Math.PI * f1 * k / Fs)) / (Math.PI * k);
                    t[k + m] = ideal * (0.54 - 0.46 * Math.Cos(2 * Math.PI * (k + m) / (2 * m)));
                }
                return t;
            }

            public double Step(double raw)
            {
                _bpHist[_bpHead] = raw;
                double x = 0;
                for (var k = 0; k < _bpTaps.Length; k++)
                {
                    var idx = _bpHead - k; if (idx < 0) idx += _bpHist.Length;
                    x += _bpTaps[k] * _bpHist[idx];
                }
                _bpHead = (_bpHead + 1) % _bpHist.Length;
                _hist[_head] = x;

                // The FIR output for time (n-M) is centred on that instant: sum_k h[k]*x[(n-M)-k]. All
                // samples referenced are (M+k) steps behind the newest one (0..2M), so this stays causal
                // - no future sample is ever needed, unlike indexing directly off x[n-k] would require
                // for negative k.
                double hilbert = 0;
                for (var k = -M; k <= M; k++)
                {
                    var idx = _head - (M + k);
                    idx %= _hist.Length; if (idx < 0) idx += _hist.Length;
                    hilbert += Taps[k + M] * _hist[idx];
                }
                var delayedIdx = _head - M;
                delayedIdx %= _hist.Length; if (delayedIdx < 0) delayedIdx += _hist.Length;
                var xDelayed = _hist[delayedIdx]; // x[n-M], time-aligned with the Hilbert output above

                _head = (_head + 1) % _hist.Length;

                var cross = _prevI * hilbert - _prevQ * xDelayed;
                var dot = _prevI * xDelayed + _prevQ * hilbert;
                var disc = Math.Atan2(cross, dot);
                _prevI = xDelayed; _prevQ = hilbert;

                // "pulse-pair" weight: |z[n]| * |z[n-1]|. A sample where noise dominates has a tiny weight, so averaging the
                // frequency over a pixel with these weights (see SstvEngine.PixelAt) ignores the garbage a plain mean would take in.
                Weight = Math.Sqrt(dot * dot + cross * cross);
                // frequency smoothed over ~1 ms (8 samples) by summing the complex pulse-pair products: used where the tones last
                // 10 ms or more (the VIS header), robust to noise at a fraction of the price of the raw per-sample estimate
                _sumRe += dot - _ringRe[_ringPos]; _sumIm += cross - _ringIm[_ringPos];
                _ringRe[_ringPos] = dot; _ringIm[_ringPos] = cross; _ringPos = (_ringPos + 1) % _ringRe.Length;
                Smoothed = Math.Atan2(_sumIm, _sumRe) * SampleRateHz / (2 * Math.PI);

                return disc * SampleRateHz / (2 * Math.PI);
            }
        }
    }
}
