using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using SDRCrew.Web.Models.Dab;
using SDRCrew.Web.Services.Dab;

namespace SDRCrew.Web.Services
{
    // DAB/DAB+ ensemble scanner: OFDM Transmission Mode I demodulation down through FIC decode,
    // giving the ensemble label and station list for a tuned Band III channel. Built from scratch
    // against ETSI EN 300 401 (v2.1.1) rather than orchestrated as an external tool, because
    // neither welle.io nor Qt-DAB (the two options checked) ship a CLI/headless build on Windows.
    //
    // Deliberately does NOT decode audio (MSC time-deinterleaving + per-subchannel Viterbi +
    // Reed-Solomon for DAB+, then an AAC decoder) - that is an order of magnitude more work than
    // this FIC-only milestone and was scoped out; see README for the honest state of things.
    //
    // Root cause of a long live-lock stalemate (see README "Stato del modulo DAB" for the full
    // history): auto gain mode (rtl_tcp command 0x03=0) performed poorly on this dongle/driver -
    // every other stage (frequency sync, symbol timing, the PRS reference table, the frequency
    // interleaver, the differential-decode formula) checked out correct via direct, decisive
    // tests, yet the PRS's own phase-coherence against the known reference pattern stayed weak
    // (~0.1, expected ~0.9+ at the signal's actual SNR). Forcing manual gain resolved it.
    public class DabEngine : IDisposable
    {
        private const int SampleRateHz = 2_048_000;
        private const int FftSize = 2048;       // Tu
        private const int GuardSamples = 504;   // Delta
        private const int SymbolSamples = 2552; // Ts = Tu + Delta
        private const int SymbolsPerFrame = 76; // L (excludes the null symbol)

        private readonly EventBroadcaster _broadcaster;
        private TcpClient? _client;
        private volatile bool _running;
        private CancellationTokenSource? _cts;
        private NetworkStream? _controlStream;
        private readonly object _controlLock = new();
        private readonly DabFicDecoder _fic = new();
        private int _appliedPpmCorrection;
        private DateTime _lastPpmUpdate = DateTime.MinValue;
        public int AppliedPpmCorrection => _appliedPpmCorrection;
        private bool _gainAuto;
        private int _gainTenthsDb = 496;
        private bool _rtlAgc;

        /// <summary>
        /// Frames of samples the very first null-symbol search of a live session waits for IN FULL (96 ms each). The default,
        /// 25, is sized for the worst capture-start transients (AGC / DC settling) and costs ~2.7 s before the first frame;
        /// the channel scanner's short-lived probes use a smaller window, since a failed first search just retries with a
        /// short one. Ordinary listening keeps the default.
        /// </summary>
        public int FirstNullSearchFrames { get; set; } = 25;

        /// <summary>
        /// Channel-scanner shortcut: right after the stream starts, look for the null symbol in the first samples (a
        /// non-consuming peek of what the engine reads anyway) and set <see cref="NoNullSymbol"/> when there is none, so the
        /// scanner can drop an empty channel after ~1 s instead of ~4.5 s. See DabChannelPrefilter. Off for listening.
        /// </summary>
        public bool CheckForNullSymbolFirst { get; set; }

        /// <summary>Depth (dB) of the null-symbol hollow measured by the shortcut; null until measured (or if it is off).</summary>
        public double? NullSymbolDepthDb { get; private set; }

        /// <summary>True when the shortcut found no null symbol: the channel carries no DAB signal.</summary>
        public bool NoNullSymbol { get; private set; }

        public bool IsRunning => _running;
        public int DeviceIndex { get; private set; }
        public long CenterFrequencyHz { get; private set; }
        public string ChannelLabel { get; private set; } = "";
        public bool SyncLocked { get; private set; }
        public int FramesDecoded { get; private set; }
        public double LastFrequencyOffsetHz { get; private set; }
        public double SyncConfidence { get; private set; }

        public DabEnsembleInfo Ensemble => _fic.Ensemble;
        /// <summary>Ids of the DAB+ (HE-AAC) audio services known so far (for tools that record or test the audio chain).</summary>
        public List<uint> DabPlusServiceIds() { lock (_fic) return _fic.Services.Values.Where(v => v.AudioServiceComponentType == 63 && v.PrimarySubChannelId is int).Select(v => v.SId).ToList(); }
        /// <summary>Ids of the classic DAB (MPEG Layer II) audio services known so far.</summary>
        public List<uint> ClassicServiceIds() { lock (_fic) return _fic.Services.Values.Where(v => v.AudioServiceComponentType == 0 && v.PrimarySubChannelId is int).Select(v => v.SId).ToList(); }
        public int KnownServiceCount => _fic.Services.Count;
        public int FibsOk => _fic.FibsOk;
        public int FibsFailed => _fic.FibsFailed;

        // Live DAB+ listening (README "Aggiornamento 25"): reuses the same MSC pipeline
        // DecodeAudioAsync validated against a file (deinterleave -> EEP/UEP -> RS -> AU extract
        // -> LATM), just fed one CIF at a time from the live ReadLoop instead of from a file.
        // _liveMscDecoder is created lazily inside ReadLoop once this sub-channel's FIG 0/1 info
        // has actually been seen (may take a few frames after SelectListenService is called) -
        // same "resolve when available" pattern DecodeAudioAsync itself uses.
        private readonly DabAudioListener _audioListener = new();
        private uint? _listenTargetSId;
        private DabMscLiveDecoder? _liveMscDecoder;
        /// <summary>Diagnostics: live MSC decoder counters (CIFs, good superframes, failed superframes) and the first outcomes as a string.</summary>
        public (int cifs, int ok, int failed, string trace)? MscStats => _liveMscDecoder is { } d ? (d.CifsPushed, d.SuperframesOk, d.SuperframesFailed, d.Trace) : null;
        private int _catchUps;
        // what interrupted the audio since the current station was chosen, for the continuity line in the tab and in the log
        private int _resyncs, _catchUpBase;
        private Complex _slopePhasor; // sample clock error seen on the carriers, see the live loop
        // signal pictures for the tab, refreshed a couple of times a second
        private float[]? _constellation, _impulse;
        private double? _snrDb;
        private int _pictureFrames;
        private (int, int, int, int)? _decoderLayout; // where the sub-channel being decoded sat when the decoder was made
        // transmitter identification: the null symbol that precedes the next frame is kept aside and read once that frame's frequency is known
        private readonly DabTii _tii = new();
        private Complex[]? _tiiNull;
        private const int TiiNullOffset = 400; // a 2048-sample window well inside the 2656-sample null, with room for a timing error
        public IReadOnlyList<DabTransmitter> Transmitters { get; private set; } = Array.Empty<DabTransmitter>();
        private double _loggedAudioSeconds;
        // the used carriers of a DAB symbol with their position in the soft-bit block and the FFT bin they sit in, as plain arrays (the dictionary
        // enumeration this replaces was a measurable part of the per-symbol cost: 1536 carriers, 72 symbols, ten frames a second)
        private static readonly (int bin, int n)[] LiveCarrierTable = BuildLiveCarrierTable();
        private static (int bin, int n)[] BuildLiveCarrierTable()
        {
            var t = new List<(int bin, int n)>();
            foreach (var (carrier, n) in DabFrequencyInterleaver.CarrierToIndex) t.Add((carrier > 0 ? carrier : FftSize + carrier, n));
            return t.ToArray();
        }
        private Complex[]? _mscPrev, _mscCur;

        // The second half of the live audio work (time deinterleave, Viterbi, Reed-Solomon, AAC) runs on its own thread: the loop below reads and
        // demodulates the symbols of the next frame while the previous frame's four CIFs are being decoded. On a PC that is short of CPU the two halves
        // used to add up (105-130 ms against the 96 ms a frame lasts); now the slower of them sets the pace. Work items are recycled (4 x 442 KB each).
        private sealed class MscWork
        {
            public readonly double[][] Raw = { new double[55296], new double[55296], new double[55296], new double[55296] };
            public DabMscLiveDecoder Decoder = null!;
            public DabMscLiveDecoder? DataDecoder;
            public DabDataCarousel? Carousel;
            public DabPadHandler? Pad;
            public int Generation;
            public long SamplePosition; // IQ samples consumed by the receiver when this frame was handed over: the clock the audio is kept against
            public bool AfterGap;
        }
        private volatile int _listenGeneration;
        private System.Threading.Channels.Channel<MscWork>? _mscWork;
        private long _profWorkerMs;

        private async Task MscWorkerAsync(System.Threading.Channels.Channel<MscWork> work, System.Threading.Channels.Channel<MscWork> free, CancellationToken token)
        {
            try
            {
                await foreach (var w in work.Reader.ReadAllAsync(token))
                {
                    try
                    {
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        if (w.Generation == _listenGeneration) // a service switch in between: the old service's frames are of no use any more
                        {
                            if (w.AfterGap) w.Decoder.LoseAlignment();
                            for (var c = 0; c < 4; c++)
                            {
                                var latmFrames = w.Decoder.PushCif(w.Raw[c]);
                                foreach (var frame in latmFrames)
                                {
                                    if (frame.Length == 0) _audioListener.FeedLost(w.Decoder.LostFrameSamples);
                                    else if (w.Decoder.IsMp2) _audioListener.FeedMp2Frame(frame);
                                    else _audioListener.FeedLatmFrame(frame);
                                }
                                if (w.Pad != null)
                                {
                                    foreach (var pad in w.Decoder.LastPadFragments)
                                    {
                                        if (pad.Length < 3) continue;
                                        w.Pad.ProcessPad(pad, pad.Length - 3, pad[pad.Length - 2], pad[pad.Length - 1]);
                                    }
                                }
                            }
                            if (w.DataDecoder is { } data && w.Carousel is { } carousel)
                            {
                                if (w.AfterGap) data.LoseAlignment();
                                for (var c = 0; c < 4; c++)
                                    foreach (var frame in data.PushCif(w.Raw[c])) carousel.Push(frame);
                            }
                            _audioListener.KeepTimeline(w.SamplePosition);
                            if (_audioListener.AudioSeconds - _loggedAudioSeconds >= 60)
                            {
                                _loggedAudioSeconds = _audioListener.AudioSeconds;
                                AppLog.Write("DAB", $"continuità: audio {_loggedAudioSeconds:F0} s, coperti {_audioListener.ConcealedSeconds:F1} s, riagganci {_resyncs}, salti per PC lento {_catchUps - _catchUpBase}");
                            }
                        }
                        System.Threading.Interlocked.Add(ref _profWorkerMs, watch.ElapsedMilliseconds);
                        if (watch.ElapsedMilliseconds > 150) Console.WriteLine($"[DAB timing] slow audio decode of one frame: {watch.ElapsedMilliseconds} ms");
                    }
                    catch (Exception ex) { Console.WriteLine($"[DAB live audio] frame decode failed: {ex.GetType().Name}: {ex.Message}"); }
                    finally { free.Writer.TryWrite(w); }
                }
            }
            catch (OperationCanceledException) { }
        }
        private long _profN, _profAcq, _profFic, _profMsc, _profCif, _profTot;
        public DabAudioListener AudioListener => _audioListener;

        // DLS (Dynamic Label - "now playing" text) and MOT Slideshow (cover art), both carried
        // via X-PAD inside the audio sub-channel itself rather than FIC - see DabPadHandler.
        // SlideVersion increments on every new complete image so the frontend/HTTP endpoint can
        // tell a genuinely new slide apart from the same one being asked for again.
        private DabPadHandler? _padHandler;
        public string DynamicLabelText { get; private set; } = "";
        public byte[]? SlideBytes { get; private set; }
        public string? ItemTitle { get; private set; }
        // station logos from the multiplex's programme information service, kept on disk so that they are there at once the next time
        private DabMscLiveDecoder? _dataDecoder;
        private DabDataCarousel? _carousel;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, byte[]> _logos = new();
        private static string LogoFolder => System.IO.Path.Combine(PlatformPaths.UserDataDir, "dab_logos");

        public byte[]? LogoOf(uint sid)
        {
            if (_logos.TryGetValue(sid, out var logo)) return logo.Length > 0 ? logo : null;
            byte[] stored = Array.Empty<byte>();
            try { var path = System.IO.Path.Combine(LogoFolder, sid.ToString("X")); if (System.IO.File.Exists(path)) stored = System.IO.File.ReadAllBytes(path); } catch (System.IO.IOException) { }
            _logos[sid] = stored;
            return stored.Length > 0 ? stored : null;
        }

        private void KeepLogo(uint sid, byte[] picture)
        {
            _logos[sid] = picture;
            try { System.IO.Directory.CreateDirectory(LogoFolder); System.IO.File.WriteAllBytes(System.IO.Path.Combine(LogoFolder, sid.ToString("X")), picture); }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
        }

        // the first sub-channel that carries MOT in packet mode, once FIG 0/3 and 0/1 have told where it is
        private void CreateDataDecoder()
        {
            lock (_fic)
                foreach (var (subChId, _, dscty) in _fic.Ensemble.PacketComponents.OrderBy(c => c.SubChId))
                {
                    if (dscty != 60 || !_fic.SubChannels.TryGetValue(subChId, out var sub) || !sub.InUse || sub.BitRateKbps <= 0) continue;
                    var decoder = new DabMscLiveDecoder(sub, data: true);
                    if (!decoder.IsValid) continue;
                    var carousel = new DabDataCarousel();
                    carousel.LogoFound += KeepLogo;
                    _carousel = carousel; _dataDecoder = decoder;
                    AppLog.Write("DAB", $"guida programmi: sottocanale dati {subChId}, {sub.BitRateKbps} kbit/s");
                    return;
                }
        }

        public (int Packets, int Groups, int Objects, int Logos) DataStats => (_carousel?.Packets ?? 0, _carousel?.DataGroups ?? 0, _carousel?.Objects ?? 0, _logos.Count(l => l.Value.Length > 0));
        public string? ItemArtist { get; private set; }
        public int SlideVersion { get; private set; }

        public void SelectListenService(uint sid)
        {
            if (!_fic.Services.TryGetValue(sid, out var svc))
                throw new InvalidOperationException(Loc.T("Servizio non ancora noto (attendi che l'ensemble sia stato ricevuto).", "Service not known yet (wait until the ensemble has been received)."));
            if (svc.AudioServiceComponentType != 63 && svc.AudioServiceComponentType != 0)
                throw new InvalidOperationException(Loc.T("Si possono ascoltare solo i servizi audio (DAB+ e DAB classico), non i servizi dati.", "Only audio services (DAB+ and classic DAB) can be listened to, not data services."));

            _listenGeneration++;
            _listenTargetSId = sid;
            _resyncs = 0; _catchUpBase = _catchUps; _loggedAudioSeconds = 0;
            _liveMscDecoder = null; // re-resolved on the next frame that has this sub-channel's info
            DynamicLabelText = "";
            SlideBytes = null;
            SlideVersion = 0;
            ItemTitle = ItemArtist = null;
            _padHandler = new DabPadHandler
            {
                OnDynamicLabel = text => DynamicLabelText = text,
                OnItem = (title, artist) => { ItemTitle = title; ItemArtist = artist; },
                OnSlideComplete = mot =>
                {
                    if (mot.CompleteBytes == null) return;
                    SlideBytes = mot.CompleteBytes;
                    SlideVersion++;
                },
            };
            _audioListener.Start(sid);
        }

        public void StopListening()
        {
            _listenGeneration++;
            _audioListener.Stop();
            _listenTargetSId = null;
            _liveMscDecoder = null;
            _padHandler = null;
            DynamicLabelText = "";
            ItemTitle = ItemArtist = null;
            SlideBytes = null;
            SlideVersion = 0;
        }

        // Resolves the target service's sub-channel from FIG 0/1 + FIG 0/2 info as soon as both
        // have actually been seen (may take a few frames after SelectListenService is called -
        // FIGs cycle, not every frame repeats every fact) - same "resolve when available" pattern
        // DecodeAudioAsync uses for the file-based path. Returns null (and is retried next frame)
        // until the sub-channel's protection profile is fully known.
        private DabMscLiveDecoder? TryCreateLiveMscDecoder(uint sid)
        {
            if (!_fic.Services.TryGetValue(sid, out var svc) || svc.PrimarySubChannelId is not int subChId)
                return null;
            if (!_fic.SubChannels.TryGetValue(subChId, out var sub) || !sub.InUse || sub.BitRateKbps <= 0)
                return null;

            var decoder = new DabMscLiveDecoder(sub, svc.AudioServiceComponentType == 0);
            if (!decoder.IsValid) return null;
            Console.WriteLine($"[DAB live audio] resolved SId=0x{sid:X} label='{svc.Label}' -> subChId={subChId}, startCu={sub.StartAddrCu}, lengthCu={sub.LengthCu}, bitRate={sub.BitRateKbps}kbps, {(sub.ShortForm ? "UEP" : "EEP")} protLevel={sub.ProtLevel}");
            return decoder;
        }

        public DabEngine(EventBroadcaster broadcaster) => _broadcaster = broadcaster;

        // seedPpmCorrection: optional starting point for the hardware PPM correction (rtl_tcp
        // command 0x05), seeded once at connect time instead of waiting for UpdatePpmCorrection's
        // own incremental (max 3ppm/2s) auto-convergence to get there on its own. Added live after
        // the auto-correction was observed oscillating -2..+3ppm and never trending anywhere near
        // the 77.16ppm this dongle's crystal error was independently measured at via qirx on 7D
        // (194.064MHz, in the same ballpark as the ~72.64ppm qirx measured on 227MHz much earlier
        // in this investigation - both readings are the same physical crystal, ppm is frequency-
        // independent) - seeding it directly is a lot faster than waiting out dozens of 2-second
        // steps, and the existing auto-correction mechanism still refines from this starting point
        // exactly as it would from 0, just from a much better initial guess.
        public async Task StartAsync(int deviceIndex, long centerFrequencyHz, string channelLabel, int seedPpmCorrection = 0,
            bool gainAuto = false, int gainTenthsDb = 496, bool rtlAgc = false)
        {
            if (IsRunning) throw new InvalidOperationException(Loc.T("Il modulo DAB è già in esecuzione.", "The DAB module is already running."));

            DeviceIndex = deviceIndex;
            CenterFrequencyHz = centerFrequencyHz;
            ChannelLabel = channelLabel;
            _gainAuto = gainAuto;
            _gainTenthsDb = gainTenthsDb;
            _rtlAgc = rtlAgc;
            SyncLocked = false;
            _softAgc = null;
            FramesDecoded = 0;
            // Reset per-session: a stale value from a previous, possibly very different channel
            // would otherwise bias the new session's hysteresis toward a wrong shift initially.
            // _appliedPpmCorrection is deliberately NOT reset here - the dongle's crystal ppm
            // error is a property of the hardware, not the channel, so carrying it forward across
            // a channel change lets convergence start from a good estimate instead of from zero.
            // An explicit non-zero seed overrides this, since the caller is telling us they have a
            // better estimate than whatever this instance happened to converge to previously.
            if (seedPpmCorrection != 0) _appliedPpmCorrection = seedPpmCorrection;
            _searchCenterBins = (int)Math.Round(-TuneOffsetHz / 1000.0 * TuneOffsetSign);
            _lastCoarseShiftBins = _searchCenterBins;
            ResetSyncAccumulator();
            NullSymbolDepthDb = null;
            NoNullSymbol = false;
            // Without this, switching channels (or restarting on the same one) kept showing the
            // PREVIOUS session's ensemble/station list forever - found live when the user changed
            // channel in the UI and the station table didn't update. _fic is a long-lived field
            // (one per DabEngine instance, spanning every session), never cleared on its own.
            _fic.Reset();
            _slopePhasor = Complex.Zero;
            _constellation = null; _impulse = null; _snrDb = null;
            _dataDecoder = null; _carousel = null;
            _tii.Reset(); _tiiNull = null; Transmitters = Array.Empty<DabTransmitter>();

            // Cheap regression guard, entirely offline: verifies the convolutional-encode ->
            // puncture -> Viterbi-decode -> energy-dispersal -> CRC round trip, the FFT's
            // phase-preservation property, and the Phase Reference Symbol table's internal
            // consistency. Caught a real trellis-transition bug once already.
            // once per program run (a channel scan starts about fifty engines; the tests take ~100 ms each time and never change)
            if (!_selfTestsDone)
            {
                _selfTestsDone = true;
                Console.Error.WriteLine("[DAB] self-test: " + DabSelfTest.Run());
                Console.Error.WriteLine("[DAB] fft-phase self-test: " + DabSelfTest.RunFftPhaseTest());
                Console.Error.WriteLine("[DAB] phase-reference self-test: " + DabSelfTest.RunPhaseReferenceTest());
                Console.Error.WriteLine("[DAB] coarse-frequency self-test: " + DabSelfTest.RunCoarseFrequencyTest());
            }

            var port = await RtlTcpHub.Instance.EnsureAsync(deviceIndex);

            var client = new TcpClient();
            var attempts = 0;
            while (true)
            {
                attempts++;
                try { await client.ConnectAsync(IPAddress.Loopback, port); break; }
                catch (SocketException)
                {
                    if (!RtlTcpHub.Instance.IsAlive(deviceIndex) || attempts > 30)
                    {
                        client.Dispose();
                        throw new InvalidOperationException(Loc.T("Impossibile connettersi a rtl_tcp: dongle non disponibile o driver non WinUSB (vedi Zadig).", "Cannot connect to rtl_tcp: dongle not available or driver is not WinUSB (see Zadig)."));
                    }
                    await Task.Delay(100);
                }
            }

            _client = client;
            _running = true;
            _cts = new CancellationTokenSource();
            _ = Task.Run(() => ReadLoop(client, _cts.Token));
        }

        public void Stop()
        {
            _cts?.Cancel();
            _running = false;
            var client = _client;
            _client = null;
            // Just closing the socket hands the dongle back - the hub's rtl_tcp stays open on USB.
            try { client?.Dispose(); } catch { /* best effort */ }
            lock (_controlLock) { _controlStream = null; }
            SyncLocked = false;
            StopListening();
        }

        // Offline/deterministic diagnostic mode: runs the exact same sync + differential-demod +
        // FIC decode path as the live ReadLoop, but sourcing samples from a raw IQ capture file
        // (see DabSampleReader's Stream generalization) instead of a live rtl_tcp connection - no
        // ppm/hardware feedback (nothing to retune on a file), no channel-condition variability,
        // same bytes every run. Built after an independent decoder (welle.io) fully decoded a
        // 15s capture taken with this app's own rtl_tcp settings/gain, proving the raw acquisition
        // itself is correct - this exists to find out whether THIS code's own OFDM/FIC path can
        // decode that same, proven-good data, without the live-radio noise that made every
        // previous live test a moving target.
        public async Task<string> DecodeFileAsync(string filePath, CancellationToken token, bool usePreciseNullSearch = true)
        {
            _lastCoarseShiftBins = 0;
            ResetSyncAccumulator();
            await using var fileStream = File.OpenRead(filePath);
            var reader = new DabSampleReader(fileStream);
            var fic = new DabFicDecoder();
            _lastFic = fic;
            var frameCount = 0;
            var needsBlindNullSearch = true;
            var framesSinceLastFibOk = 0;
            var shiftProbe = new CoarseShiftProbe();
            var lastFibsOk = 0;

            while (!token.IsCancellationRequested)
            {
                // FRAME-PERIOD TRACKING, NOT RE-ACQUISITION EVERY FRAME (README "Aggiornamento 17" -
                // the actual bug behind the whole "strong sync, zero decode" mystery): comparing
                // this project's own file-position bookkeeping against dab-cmdline's revealed the
                // decoder was consuming almost EXACTLY 2x one DAB frame's worth of file bytes (TF,
                // 196608 samples) per "frame" it reported - confirmed directly by instrumenting
                // WaitForNullSymbolAsync's own null-search, which was finding its "nearest low-power
                // block" roughly ONE FULL TF into its search window every single time, not near the
                // window's start where it should be if we're already frame-locked. Root cause:
                // WaitForNullSymbolAsync's wide, blind (TF+12000-sample) power-dip search - designed
                // for INITIAL acquisition from a totally unknown starting position - was being
                // re-run on EVERY frame, including all the ones after the first, where we're already
                // frame-locked and know the null's position to within a couple hundred samples. Each
                // redundant blind re-search consumed close to a whole extra TF finding "the next"
                // null, which was really the null AFTER the one we should have used - so every
                // reported "frame" was actually built from the wrong (roughly every-other) real DAB
                // frame's PRS+FIC content, with a full frame of real data silently discarded in
                // between. That explains the deep mystery from rounds 15/16: sync (which only needs
                // to find SOME real PRS) still looked strong and stable, but the differential
                // product between "L2" and "L3"/"PRS" was being computed from symbols that were
                // never actually the true consecutive OFDM symbols of one coherent frame in the
                // first place. Fixed by only doing the wide blind search ONCE (or after count
                // resyncs), then TRACKING the known, fixed TF sample spacing directly for every
                // subsequent frame - exactly how a real receiver's tracking loop works after initial
                // acquisition, instead of re-acquiring from scratch every single frame.
                if (needsBlindNullSearch)
                {
                    var found = usePreciseNullSearch
                        ? await reader.WaitForNullSymbolPreciseAsync(token)
                        : await reader.WaitForNullSymbolAsync(token);
                    if (!found) break; // end of file reached while scanning for the null symbol
                    needsBlindNullSearch = false;
                }

                Complex[] prsWindow;
                double freqOffsetHz;
                int coarseShiftBins;
                double confidence;
                int prsConsumedSamples;
                try { (prsWindow, freqOffsetHz, coarseShiftBins, confidence, prsConsumedSamples) = await AcquireSyncAsync(reader, token); }
                catch (EndOfStreamException) { break; }
                coarseShiftBins += shiftProbe.Bias;

                // TIME-DOMAIN FREQUENCY CORRECTION (README "Aggiornamento 16" - the actual fix):
                // see ApplyNco's own comment for the full story. In short: correcting the coarse
                // (integer-kHz) shift by re-indexing FFT bins after the fact, while leaving the
                // fractional residual (freqOffsetHz, historically measured up to +-500Hz - nearly
                // half a carrier spacing) to a single constant-phase multiply on the DIFFERENTIAL
                // PRODUCT, never actually corrects the fractional part BEFORE the FFT - so every
                // symbol still suffers real inter-carrier interference (ICI) from that residual,
                // which a post-hoc constant phase rotation cannot undo. Comparing against
                // dab-cmdline's own ofdmDecoder (library/src/ofdm/ofdm-decoder.cpp) - which applies
                // its frequency correction to the RAW SAMPLES via getSamples(..., coarseOffset +
                // fineOffset) before ever computing an FFT - is what surfaced this: this project's
                // architecture never had a real time-domain NCO correction step at all. Fixed by
                // applying the FULL correction (coarse + fine) to each symbol's raw time-domain
                // samples before its own FFT, using one continuous sample-time reference across the
                // whole frame - after this, every carrier's content lands exactly on its own bin
                // with no residual ICI, so the old post-hoc bin-shift and phase-multiply are gone:
                // bin lookups use the carrier index directly, and the differential product needs no
                // separate correction multiply.
                var totalFreqHz = coarseShiftBins * 1000.0 + freqOffsetHz;
                if (double.TryParse(Environment.GetEnvironmentVariable("DAB_EXTRA_CFO_HZ"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var extraCfo)) totalFreqHz += extraCfo; // TEMP diagnostic
                ApplyNco(prsWindow, totalFreqHz, 0);
                var prevFft = Fft2048(prsWindow);
                var absCoherence = ComputeCoherence(prevFft); // TEMP: no shift needed anymore after NCO

                var rawSoft = new double[9216];
                var diffValues = new System.Collections.Generic.List<Complex>(4608);
                var diffCarriers = new System.Collections.Generic.List<int>(4608);
                var hitEof = false;
                for (var l = 2; l <= 4; l++)
                {
                    Complex[] symbol;
                    try { symbol = await reader.ReadAsync(SymbolSamples, token); }
                    catch (EndOfStreamException) { hitEof = true; break; }

                    var tu = new Complex[FftSize];
                    Array.Copy(symbol, GuardSamples, tu, 0, FftSize);
                    var sampleOffset = FftSize + (l - 2) * SymbolSamples + GuardSamples;
                    ApplyNco(tu, totalFreqHz, sampleOffset);
                    var fft = Fft2048(tu);

                    var blockOffset = (l - 2) * 3072;
                    foreach (var (carrier, n) in DabFrequencyInterleaver.CarrierToIndex)
                    {
                        var bin = carrier > 0 ? carrier : FftSize + carrier;
                        var diff = fft[bin] * Complex.Conjugate(prevFft[bin]);
                        rawSoft[blockOffset + n] = diff.Real;
                        rawSoft[blockOffset + 1536 + n] = diff.Imaginary;
                        diffValues.Add(diff);
                        diffCarriers.Add(carrier);
                    }

                    prevFft = fft;
                }
                if (hitEof) break;

                // TEMP diagnostic: bucket fold ANGLE (not just magnitude) by |carrier|, to check
                // whether the ~-24.5deg mean rotation found is a genuine uniform rotation (all
                // buckets agree) or the average of a carrier-dependent phase RAMP (buckets would
                // disagree systematically, near-DC vs edge) - round 5 tested fold MAGNITUDE this
                // way (ruled out a ramp) but never the angle, and that test predates the round-17
                // frame-alignment fix anyway.
                if ((frameCount + 1) % 20 == 0)
                {
                    var buckets = new (int lo, int hi, Complex phasor, int count, double magSum)[]
                        {
                            (0, 100, Complex.Zero, 0, 0.0), (100, 200, Complex.Zero, 0, 0.0), (200, 300, Complex.Zero, 0, 0.0),
                            (300, 400, Complex.Zero, 0, 0.0), (400, 450, Complex.Zero, 0, 0.0), (450, 500, Complex.Zero, 0, 0.0),
                            (500, 525, Complex.Zero, 0, 0.0), (525, 550, Complex.Zero, 0, 0.0), (550, 575, Complex.Zero, 0, 0.0),
                            (575, 600, Complex.Zero, 0, 0.0), (600, 650, Complex.Zero, 0, 0.0), (650, 700, Complex.Zero, 0, 0.0),
                            (700, 800, Complex.Zero, 0, 0.0),
                        };
                    for (var idx2 = 0; idx2 < diffValues.Count; idx2++)
                    {
                        var d = diffValues[idx2];
                        var absCarrier = Math.Abs(diffCarriers[idx2]);
                        for (var bi = 0; bi < buckets.Length; bi++)
                        {
                            if (absCarrier >= buckets[bi].lo && absCarrier < buckets[bi].hi)
                            {
                                buckets[bi].magSum += d.Magnitude;
                                if (d.Magnitude >= 1e-9)
                                {
                                    buckets[bi].phasor += Complex.FromPolarCoordinates(1, 4 * d.Phase);
                                    buckets[bi].count++;
                                }
                                break;
                            }
                        }
                    }
                    var bucketLine = new System.Text.StringBuilder($"[DAB bucket-angle] frame {frameCount + 1}: ");
                    foreach (var b in buckets)
                    {
                        var angleDeg = b.count > 0 ? b.phasor.Phase / 4 * 180 / Math.PI : double.NaN;
                        var mag = b.count > 0 ? b.phasor.Magnitude / b.count : 0;
                        var avgDiffMag = b.count > 0 ? b.magSum / b.count : 0;
                        bucketLine.Append($"[{b.lo}-{b.hi}]: angle={angleDeg:F2}deg, fold={mag:F3}, avgDiffMag={avgDiffMag:E2}, n={b.count}  ");
                    }
                    Console.WriteLine(bucketLine.ToString());

                    // TEMP diagnostic: sweep a candidate LINEAR phase-vs-carrier slope (a sample-
                    // clock-rate error, not just a center-frequency error, produces a phase error
                    // proportional to carrier index k - unlike a plain frequency offset, which
                    // shifts all carriers roughly equally) and measure fold in the edge band
                    // (|k| 550-768, currently collapsed to ~0.04-0.2) after correcting for each
                    // candidate slope, to find whether some slope restores real coherence there.
                    for (var slopeMilliDegPerCarrier = 0; slopeMilliDegPerCarrier <= 50; slopeMilliDegPerCarrier += 2)
                    {
                        var slopeRad = slopeMilliDegPerCarrier / 1000.0 * Math.PI / 180.0;
                        var edgePhasorPos = Complex.Zero;
                        var edgeCountPos = 0;
                        var edgePhasorNeg = Complex.Zero;
                        var edgeCountNeg = 0;
                        var allPhasor = Complex.Zero;
                        var allCount = 0;
                        for (var idx3 = 0; idx3 < diffValues.Count; idx3++)
                        {
                            var absC = Math.Abs(diffCarriers[idx3]);
                            var dcPos = diffValues[idx3] * Complex.FromPolarCoordinates(1, -slopeRad * diffCarriers[idx3]);
                            var dcNeg = diffValues[idx3] * Complex.FromPolarCoordinates(1, slopeRad * diffCarriers[idx3]);
                            if (absC >= 550 && absC < 768)
                            {
                                if (dcPos.Magnitude >= 1e-9) { edgePhasorPos += Complex.FromPolarCoordinates(1, 4 * dcPos.Phase); edgeCountPos++; }
                                if (dcNeg.Magnitude >= 1e-9) { edgePhasorNeg += Complex.FromPolarCoordinates(1, 4 * dcNeg.Phase); edgeCountNeg++; }
                            }
                            if (dcPos.Magnitude >= 1e-9) { allPhasor += Complex.FromPolarCoordinates(1, 4 * dcPos.Phase); allCount++; }
                        }
                        var edgeFoldPos = edgeCountPos > 0 ? edgePhasorPos.Magnitude / edgeCountPos : 0;
                        var edgeFoldNeg = edgeCountNeg > 0 ? edgePhasorNeg.Magnitude / edgeCountNeg : 0;
                        var allFold = allCount > 0 ? allPhasor.Magnitude / allCount : 0;
                        Console.WriteLine($"[DAB slope-sweep] frame {frameCount + 1}: slope=+{slopeMilliDegPerCarrier}mdeg/carrier: edgeFold={edgeFoldPos:F4}, allFold={allFold:F4}  |  slope=-{slopeMilliDegPerCarrier}mdeg/carrier: edgeFold={edgeFoldNeg:F4}");
                    }
                }

                // Constellation "fold": angle of each differential product mod 90deg (doubled and
                // averaged as a unit phasor for a proper circular mean/spread), how tightly folded
                // angles cluster across the frame - near 1 for a real QPSK lock, near 0 for noise.
                var foldPhasor = Complex.Zero;
                foreach (var d in diffValues)
                {
                    if (d.Magnitude < 1e-9) continue;
                    foldPhasor += Complex.FromPolarCoordinates(1, 4 * d.Phase);
                }
                var foldConcentration = diffValues.Count > 0 ? foldPhasor.Magnitude / diffValues.Count : 0;
                // The fold phasor's own ANGLE (divided by 4, since fold uses 4x-angle to be
                // rotation-invariant) is the mean residual constellation rotation mod 90deg -
                // fold's magnitude alone can't reveal this, but if it's non-zero (and not a clean
                // multiple of 90deg itself), the real/imag components fed to QuantizeSoftBits are
                // measuring the WRONG axes for a Gray-coded QPSK bit decision even while fold
                // magnitude looks perfect, since fold by design cannot see a constant rotation.
                var foldAngleDeg = diffValues.Count > 0 ? foldPhasor.Phase / 4 * 180 / Math.PI : 0;

                // DE-ROTATION FIX: a real, consistent ~-24.5deg residual constellation rotation
                // was found here (frame-by-frame foldAngleDeg on the best-locked frames of a
                // capture dab-cmdline itself fully decodes) - invisible to "fold" by design (the
                // 4x-angle trick that makes fold rotation-invariant), but very much NOT invisible
                // to a Gray-coded QPSK bit decision, which reads the real/imaginary axes directly.
                // Rotating every carrier's differential product back by this frame's own measured
                // mean rotation (mod 90deg) before quantizing re-aligns the constellation to the
                // axes QuantizeSoftBits/DabViterbiDecoder actually expect.
                // SLOPE FIX (README "Aggiornamento 20"): the constant-only de-rotation above wasn't
                // the whole story. Bucketing fold by |carrier| revealed the real shape - fold
                // declines smoothly from ~0.95 near DC to ~0.03 at the band edges while amplitude
                // stays flat, the signature of a phase error LINEAR IN CARRIER INDEX (a sample-
                // CLOCK-RATE error, which scales the whole frequency axis, not a plain center-
                // frequency offset, which would shift all carriers roughly equally). An empirical
                // slope sweep on the edge band (|carrier| 550-768) found a sharp fold-magnitude
                // peak at ~-0.0345deg/carrier - applied here PER CARRIER, before the constant-
                // rotation fix (recomputed fresh from the slope-corrected data, not reused from
                // above, since including un-deramped edge-carrier noise in that earlier estimate
                // would bias it).
                const double slopeRadPerCarrier = 0; // round 33: was -0.0345deg/carrier, empirically found to HALVE fold (0.30->0.15 at frame 300 on a fresh 7D capture) once the coarse-shift comb-ambiguity fix (below in AcquireSyncAsync) is in place - it was compensating for that bug, not a real signal property. See README "Aggiornamento 33".
                for (var block = 0; block < 3; block++)
                {
                    var blockOffset = block * 3072;
                    var carrierBase = block * 1536;
                    for (var n = 0; n < 1536; n++)
                    {
                        var carrier = diffCarriers[carrierBase + n];
                        var slopeCorrection = Complex.FromPolarCoordinates(1, -slopeRadPerCarrier * carrier);
                        var c = new Complex(rawSoft[blockOffset + n], rawSoft[blockOffset + 1536 + n]) * slopeCorrection;
                        rawSoft[blockOffset + n] = c.Real;
                        rawSoft[blockOffset + 1536 + n] = c.Imaginary;
                    }
                }

                // ROUND 38 (README "Aggiornamento 38"): removed the per-frame self-estimated
                // constant-rotation correction that used to sit here. dab-cmdline's own
                // ofdm-decoder.cpp::decode() quantizes the raw fft*conj(prevFft) differential
                // product directly with no such step, and cross-validating on real weak-channel
                // captures (9A, identical bytes) proved this project's own version was actively
                // harmful: a decision-directed correction estimated from the frame's own (noisy,
                // on a weak signal) differential products, necessary back when a real coarse-
                // shift/lag bug existed (round 20) but left in place after round 33/36/37 fixed
                // those underlying bugs - exactly on the weaker channels where the self-estimate
                // is least reliable. Removing it: 9A went from a fibsOk~9 plateau to fibsOk=5616/
                // fibsFailed=0 (matching the reference decoder's own ensemble exactly); 12C and 7D
                // (already working) both went from real, nonzero fibsFailed counts to a clean
                // fibsFailed=0 too (12C: 4374/1254 -> 5628/0; 7D: 10728/4260 -> 14988/0).
                var frameBits = QuantizeSoftBits(rawSoft);
                fic.ProcessFrame(frameBits);
                frameCount++;

                if (fic.FibsOk > lastFibsOk) { lastFibsOk = fic.FibsOk; framesSinceLastFibOk = 0; }
                else framesSinceLastFibOk++;

                // TEMP diagnostic: post-correction fold, bucketed the same way as before, to
                // verify the slope+rotation fix actually restored full-band coherence rather than
                // just fixing the isolated edge-only test.
                if (frameCount == 67 || frameCount == 70 || frameCount == 73)
                {
                    var postBuckets = new (int lo, int hi, Complex phasor, int count)[]
                        { (0, 150, Complex.Zero, 0), (150, 350, Complex.Zero, 0), (350, 550, Complex.Zero, 0), (550, 800, Complex.Zero, 0) };
                    for (var i = 0; i < 4608; i++)
                    {
                        var block = i / 1536;
                        var n = i % 1536;
                        var carrier = Math.Abs(diffCarriers[i]);
                        var c = new Complex(rawSoft[block * 3072 + n], rawSoft[block * 3072 + 1536 + n]);
                        if (c.Magnitude < 1e-9) continue;
                        for (var bi = 0; bi < postBuckets.Length; bi++)
                        {
                            if (carrier >= postBuckets[bi].lo && carrier < postBuckets[bi].hi)
                            {
                                postBuckets[bi].phasor += Complex.FromPolarCoordinates(1, 4 * c.Phase);
                                postBuckets[bi].count++;
                                break;
                            }
                        }
                    }
                    var postLine = new System.Text.StringBuilder($"[DAB post-correction bucket] frame {frameCount}: ");
                    foreach (var b in postBuckets)
                    {
                        var angleDeg = b.count > 0 ? b.phasor.Phase / 4 * 180 / Math.PI : double.NaN;
                        var mag = b.count > 0 ? b.phasor.Magnitude / b.count : 0;
                        postLine.Append($"[{b.lo}-{b.hi}]: angle={angleDeg:F2}deg, fold={mag:F3}, n={b.count}  ");
                    }
                    Console.WriteLine(postLine.ToString());
                }

                shiftProbe.OnFrame(foldConcentration, fic.FibsOk, "DAB file");
                Console.WriteLine($"[DAB file] frame {frameCount}: coarseShiftBins={coarseShiftBins}, freqOffsetHz={freqOffsetHz:F1}, confidence={confidence:F2}, absCoherence={absCoherence:F4}, fold={foldConcentration:F4}, foldAngleDeg={foldAngleDeg:F2}, metrics=[{string.Join(",", fic.LastMetrics)}], fibsOk={fic.FibsOk}, fibsFailed={fic.FibsFailed}, filePos={fileStream.Position}");

                // Deterministic frame-period skip (see the big comment above): TF (T_null + 76
                // symbols) is a fixed constant of the standard, not something to re-measure via a
                // blind search every frame - skip exactly what's left of it after what this frame's
                // own AcquireSyncAsync + 3 FIC reads already consumed, landing right where the next
                // null should end (AcquireSyncAsync's own +-252 search absorbs the small residual
                // uncertainty from there, same as it always did for the position WaitForNullSymbolAsync
                // used to hand it).
                const int frameSamples = 196_608; // TF, Mode I
                var alreadyConsumedThisCycle = prsConsumedSamples + 3 * SymbolSamples;
                var deterministicSkip = frameSamples - alreadyConsumedThisCycle;
                try { await reader.SkipAsync(deterministicSkip, token); }
                catch (EndOfStreamException) { break; }

                // RESYNC-ON-STALL (README round 22, the follow-up to the null-precision fix): pure
                // TF-additive tracking (the comment above, Aggiornamento 17) never re-validates its
                // own anchor once locked - fine for a short, uniformly strong capture, but this
                // project's own real-world test file has genuine time-varying signal quality (fold
                // measured stable at 0.92-0.94 for ~15 consecutive frames, then fading back to
                // noise-level 0.01-0.03 for many frames after - dab-cmdline's own log on the same
                // file shows the identical pattern of intermittent findIndex FAILs and resyncs, so
                // this is the recording's real behavior, not a bug). Without an escape, a fade means
                // silently tracking a dead position for the rest of the file. If real FIC progress
                // (fic.FibsOk increasing) stalls for this many consecutive frames, force a fresh
                // blind null search next iteration instead of continuing to trust the drifted
                // anchor - gives the decoder a chance to re-find a strong region exactly like a real
                // receiver's own sync-loss recovery.
                const int stallFramesBeforeResync = 30;
                if (framesSinceLastFibOk >= stallFramesBeforeResync)
                {
                    Console.WriteLine($"[DAB file] {framesSinceLastFibOk} frames without FIC progress - forcing full resync");
                    needsBlindNullSearch = true;
                    framesSinceLastFibOk = 0;
                    // Without this, AcquireSyncAsync's own coarse-shift hysteresis (bestShift only
                    // switches away from _lastCoarseShiftBins if the new candidate's peak beats the
                    // old one by 3x) defeats the entire point of this "force a fresh acquisition"
                    // escape: the blind null search above genuinely re-anchors in time, but the very
                    // next AcquireSyncAsync call then compares its fresh candidate against the SAME
                    // stale _lastCoarseShiftBins field (a plain class field, never touched by this
                    // stall path before this fix) and, on a weak/marginal signal where no candidate
                    // clears that 3x bar, silently reverts right back to the exact wrong comb-
                    // ambiguity alias every single time - explaining why coarseShiftBins was observed
                    // stuck at one fixed (wrong) value through dozens of consecutive forced resyncs.
                    _lastCoarseShiftBins = 0;
                    ResetSyncAccumulator();
                }
            }

            return $"Decoded {frameCount} frames from file. fibsOk={fic.FibsOk}, fibsFailed={fic.FibsFailed}, " +
                   $"ensemble='{fic.Ensemble.Label}' eid=0x{fic.Ensemble.EId:X}, services={fic.Services.Count}, " +
                   $"fileBytesConsumed={fileStream.Position} of {fileStream.Length}";
        }

        public string DumpServicesAndSubChannels()
        {
            if (_lastFic == null) return "(no decode run yet)";
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Ensemble: '{_lastFic.Ensemble.Label}' eid=0x{_lastFic.Ensemble.EId:X}");
            foreach (var svc in _lastFic.Services.Values)
            {
                var subChInfo = "";
                if (svc.PrimarySubChannelId is int subChId && _lastFic.SubChannels.TryGetValue(subChId, out var sub))
                    subChInfo = $" [subCh {subChId}: startCu={sub.StartAddrCu}, lengthCu={sub.LengthCu}, shortForm={sub.ShortForm}, protLevel={sub.ProtLevel}, bitRate={sub.BitRateKbps}kbps]";
                sb.AppendLine($"  SId=0x{svc.SId:X} label='{svc.Label}' subChId={svc.PrimarySubChannelId} ASCTy={svc.AudioServiceComponentType} ({(svc.AudioServiceComponentType == 63 ? "DAB+" : svc.AudioServiceComponentType == 0 ? "DAB/MP2" : "?")}){subChInfo}");
            }
            return sb.ToString();
        }

        // MSC/audio extraction (README round 22, the follow-up to finally getting FIC decode
        // working): full per-frame decode identical to DecodeFileAsync for the PRS+FIC portion
        // (same sync, slope+rotation correction, resync-on-stall), but ALSO demodulates the 72
        // MSC OFDM symbols (L5..L76) every frame, assembles them into 4 CIFs (Common Interleaved
        // Frames, 18 symbols/CIF = 55296 bits, clause 6.1), and once the target service's
        // sub-channel is known from FIG 0/1 (discovered via the SAME fic.ProcessFrame calls -
        // may take a few frames), extracts that sub-channel's bits from every CIF and runs them
        // through the MSC pipeline: time de-interleave (DabTimeDeinterleaver, clause 12) ->
        // convolutional deconvolve (DabMscProtection, EEP/UEP per clause 11.3) -> energy dispersal
        // (DabEnergyDispersal, same PRBS as FIC, reset every CIF). Writes the resulting decoded
        // bytes (24 * bitRate bits per CIF, i.e. every 24ms) to `outFile` - for DAB (ASCTy=0) this
        // is a raw MPEG-1/2 Layer II elementary stream, directly playable; DAB+ (ASCTy=63) needs
        // further RS(120,110) + superframe/AU framing not yet implemented, so its raw (still
        // RS-protected) bytes are written as-is for inspection.
        private static readonly int MscQuadrantTestK = int.TryParse(Environment.GetEnvironmentVariable("DAB_MSC_QUADRANT"), out var qk) ? qk : 0;

        public async Task<string> DecodeAudioAsync(string filePath, uint targetSId, string outFile, CancellationToken token, bool usePreciseNullSearch = true, long sampleOffsetBase = 0)
        {
            _lastCoarseShiftBins = 0;
            ResetSyncAccumulator();
            await using var fileStream = File.OpenRead(filePath);
            var reader = new DabSampleReader(fileStream);
            var fic = new DabFicDecoder();
            _lastFic = fic;
            var frameCount = 0;
            var needsBlindNullSearch = true;
            var framesSinceLastFibOk = 0;
            var lastFibsOk = 0;

            DabTimeDeinterleaver? deinterleaver = null;
            bool[]? indexTable = null;
            int subChBitRate = 0, subChInfoBits = 0, subChStartCu = 0, subChLengthCu = 0;
            var cifsProcessed = 0;
            var audioBytesWritten = 0L;
            await using var writer = File.Create(outFile);

            // DAB+ superframe assembly (mp4processor.cpp's addtoFrame/processSuperframe): 5
            // consecutive CIFs' worth of decoded sub-channel bytes form one superframe
            // (RSDims*120 bytes, RSDims = bitRate/8), stored in a 5-slot rotating buffer. The
            // firecode (DabFirecode) over the first 11 bytes is checked before any Reed-Solomon
            // work - a cheap, fast ground-truth signal (same role FIC's own CRC-16 played) for
            // whether the CIF ordering/alignment feeding it is actually correct.
            byte[]? superframeBytes = null;
            var blockFillIndex = 0;
            var blocksInBuffer = 0;
            var firecodeOk = 0;
            var firecodeFail = 0;
            DabReedSolomon? rsGf = null;
            var rsOk = 0;
            var rsFail = 0;
            DabAudioStreamParams? aacStreamParams = null;

            var cifDumpCount = 0;
            const string cifDumpPath = @"C:\Users\Juri\AppData\Local\Temp\dab-crossvalidation\sdrcrew_cif_subch.txt";
            StreamWriter? cifDumpWriter = null;
            var samplesConsumed = sampleOffsetBase;

            while (!token.IsCancellationRequested)
            {
                if (needsBlindNullSearch)
                {
                    var found = usePreciseNullSearch
                        ? await reader.WaitForNullSymbolPreciseAsync(token)
                        : await reader.WaitForNullSymbolAsync(token);
                    if (!found) break;
                    needsBlindNullSearch = false;
                }

                Complex[] prsWindow;
                double freqOffsetHz;
                int coarseShiftBins;
                int prsConsumedSamples;
                try { (prsWindow, freqOffsetHz, coarseShiftBins, _, prsConsumedSamples) = await AcquireSyncAsync(reader, token); }
                catch (EndOfStreamException) { break; }

                var totalFreqHz = coarseShiftBins * 1000.0 + freqOffsetHz;
                ApplyNco(prsWindow, totalFreqHz, 0);
                var prevFft = Fft2048(prsWindow);

                var ficRaw = new double[9216];
                var mscRaw = new double[4][]; // one 55296-bit CIF per quarter-frame
                for (var c = 0; c < 4; c++) mscRaw[c] = new double[55296];
                var hitEof = false;

                for (var l = 2; l <= SymbolsPerFrame; l++)
                {
                    Complex[] symbol;
                    try { symbol = await reader.ReadAsync(SymbolSamples, token); }
                    catch (EndOfStreamException) { hitEof = true; break; }

                    var tu = new Complex[FftSize];
                    Array.Copy(symbol, GuardSamples, tu, 0, FftSize);
                    var sampleOffset = FftSize + (l - 2) * SymbolSamples + GuardSamples;
                    ApplyNco(tu, totalFreqHz, sampleOffset);
                    var fft = Fft2048(tu);

                    // l=2..4 -> FIC blocks 0..2; l=5..76 -> MSC, 18 symbols/CIF (block 0..17 within
                    // whichever of the 4 CIFs this symbol belongs to).
                    double[] targetArray;
                    int blockOffset;
                    if (l <= 4) { targetArray = ficRaw; blockOffset = (l - 2) * 3072; }
                    else
                    {
                        var mscSymbolIndex = l - 5; // 0..71
                        var cifIndex = mscSymbolIndex / 18;
                        var blockInCif = mscSymbolIndex % 18;
                        targetArray = mscRaw[cifIndex];
                        blockOffset = blockInCif * 3072;
                    }

                    const double slopeRadPerCarrier = 0; // round 33: was -0.0345deg/carrier, empirically found to HALVE fold (0.30->0.15 at frame 300 on a fresh 7D capture) once the coarse-shift comb-ambiguity fix (below in AcquireSyncAsync) is in place - it was compensating for that bug, not a real signal property. See README "Aggiornamento 33".
                    // TEMP diagnostic (round 22, MSC quadrant test): fold's rotation estimate is
                    // mod-90deg ambiguous by construction - FIC's canonical (no-swap) convention
                    // happened to be right after the null-search fix, but MSC's own protection/
                    // deinterleave path is new code, so test whether IT independently needs one of
                    // the other three 90deg-multiple quadrants. 0=none, 1/2/3 = 90/180/270deg extra
                    // rotation, applied to MSC data only (FIC already proven correct, left alone).
                    var mscQuadrantTest = l > 4 ? MscQuadrantTestK : 0;
                    foreach (var (carrier, n) in DabFrequencyInterleaver.CarrierToIndex)
                    {
                        var bin = carrier > 0 ? carrier : FftSize + carrier;
                        var diff = fft[bin] * Complex.Conjugate(prevFft[bin]);
                        var slopeCorrection = Complex.FromPolarCoordinates(1, -slopeRadPerCarrier * carrier);
                        var c2 = diff * slopeCorrection;
                        double re = c2.Real, im = c2.Imaginary;
                        for (var q = 0; q < mscQuadrantTest; q++) (re, im) = (-im, re); // rotate +90deg
                        targetArray[blockOffset + n] = re;
                        targetArray[blockOffset + 1536 + n] = im;
                    }

                    prevFft = fft;
                }
                if (hitEof) break;

                // ROUND 38: removed the per-frame self-estimated constant-rotation correction that
                // used to sit here (see DecodeFileAsync for the full story/measurements) - it was
                // actively harmful on weaker signals, and dab-cmdline's own decoder applies no
                // equivalent step at all.
                fic.ProcessFrame(QuantizeSoftBits(ficRaw));
                frameCount++;
                if (fic.FibsOk > lastFibsOk) { lastFibsOk = fic.FibsOk; framesSinceLastFibOk = 0; }
                else framesSinceLastFibOk++;

                // Resolve the target sub-channel as soon as FIG 0/1 + FIG 0/2 have both arrived for
                // it (may take a handful of frames after lock - FIGs cycle, not every frame repeats
                // every fact). Build the protection index table once its BitRate/ProtLevel are known.
                if (deinterleaver == null
                    && fic.Services.TryGetValue(targetSId, out var svc)
                    && svc.PrimarySubChannelId is int subChId
                    && fic.SubChannels.TryGetValue(subChId, out var sub)
                    && sub.InUse && sub.BitRateKbps > 0)
                {
                    indexTable = sub.ShortForm
                        ? DabMscProtection.BuildUepIndexTable(sub.BitRateKbps, sub.ProtLevel, out subChInfoBits)
                        : DabMscProtection.BuildEepIndexTable(sub.BitRateKbps, sub.ProtLevel, out subChInfoBits);
                    if (indexTable != null)
                    {
                        subChBitRate = sub.BitRateKbps;
                        subChStartCu = sub.StartAddrCu;
                        subChLengthCu = sub.LengthCu;
                        deinterleaver = new DabTimeDeinterleaver(subChLengthCu * 64);
                        Console.WriteLine($"[DAB audio] resolved SId=0x{targetSId:X} label='{svc.Label}' -> subChId={subChId}, startCu={subChStartCu}, lengthCu={subChLengthCu}, shortForm={sub.ShortForm}, protLevel={sub.ProtLevel}, bitRate={subChBitRate}kbps, ASCTy={svc.AudioServiceComponentType}");
                    }
                }

                if (deinterleaver != null && indexTable != null)
                {
                    superframeBytes ??= new byte[(subChBitRate / 8) * 120];
                    var nbitsPerCif = 24 * subChBitRate;
                    var nbytesPerCif = nbitsPerCif / 8;

                    for (var c = 0; c < 4; c++)
                    {
                        var fragment = new double[subChLengthCu * 64];
                        Array.Copy(mscRaw[c], subChStartCu * 64, fragment, 0, fragment.Length);
                        var soft = QuantizeSoftBits(fragment);

                        // TEMP diagnostic (round 22, MSC cross-validation): dump this sub-channel's
                        // raw pre-deinterleave soft bits, tagged with file position, for direct
                        // comparison against dab-cmdline's own cifVector dump (msc-handler.cpp) at
                        // the same sub-channel/position - the same method that resolved the FIC
                        // mystery, now applied to find the "firecode passes 1.6% of the time" bug.
                        if (cifDumpCount < 100)
                        {
                            cifDumpWriter ??= new StreamWriter(cifDumpPath);
                            cifDumpWriter.Write(cifDumpCount);
                            cifDumpWriter.Write('\t');
                            cifDumpWriter.Write((samplesConsumed + c * 49152) * 2); // samples -> bytes
                            foreach (var s in soft) { cifDumpWriter.Write(','); cifDumpWriter.Write((int)s); }
                            cifDumpWriter.Write('\n');
                            cifDumpWriter.Flush();
                            cifDumpCount++;
                        }

                        var deinterleaved = deinterleaver.Push(soft);
                        cifsProcessed++;
                        if (deinterleaved == null) continue; // still filling the 16-CIF interleaver history

                        var decoded = DabMscProtection.Deconvolve(deinterleaved, indexTable, subChInfoBits, out var metric);
                        DabEnergyDispersal.Descramble(decoded, 0, decoded.Length);

                        for (var i = 0; i < nbytesPerCif; i++)
                        {
                            byte b = 0;
                            for (var bit = 0; bit < 8; bit++) b = (byte)((b << 1) | decoded[i * 8 + bit]);
                            superframeBytes[blockFillIndex * nbytesPerCif + i] = b;
                        }

                        blocksInBuffer++;
                        blockFillIndex = (blockFillIndex + 1) % 5;

                        if (blocksInBuffer >= 5)
                        {
                            var superframeStart = blockFillIndex * nbytesPerCif;
                            var ok = DabFirecode.Check(superframeBytes, superframeStart);
                            if (ok) firecodeOk++; else firecodeFail++;

                            // Reed-Solomon is the REAL gate, not firecode: firecode is a fragile
                            // 16-bit check over just the first 11 bytes with essentially no error
                            // tolerance, while RS(120,110) can correct up to 5 byte errors per
                            // codeword - a much stronger and more forgiving validator. dab-cmdline's
                            // own mp4processor.cpp gates RS behind firecode passing first (a quick
                            // reject, not a "RS will fix it" step); this project attempts RS
                            // regardless, since a real receiver on a marginal channel will see
                            // firecode fail far more often than a genuinely bad decode would suggest.
                            rsGf ??= new DabReedSolomon(8, 0x11D, 0, 1, 10);
                            var rsDims = subChBitRate / 8;
                            var rsIn = new byte[120];
                            var outVector = new byte[rsDims * 110];
                            var rsAllOk = true;
                            for (var j = 0; j < rsDims; j++)
                            {
                                for (var k = 0; k < 120; k++)
                                    rsIn[k] = superframeBytes[(superframeStart + j + k * rsDims) % (rsDims * 120)];
                                var rsOut = new byte[110];
                                var ler = rsGf.Decode(rsIn, rsOut, 135);
                                if (ler < 0) { rsAllOk = false; break; }
                                for (var k = 0; k < 110; k++) outVector[j + k * rsDims] = rsOut[k];
                            }

                            if (rsAllOk)
                            {
                                rsOk++;
                                blocksInBuffer = 0;
                                var aus = DabSuperframeParser.ExtractAccessUnits(outVector, out var streamParams);
                                if (aacStreamParams == null)
                                {
                                    aacStreamParams = streamParams;
                                    Console.WriteLine($"[DAB audio] AAC stream params: dacRate={streamParams.DacRate}, sbrFlag={streamParams.SbrFlag}, stereo={streamParams.AacChannelMode}, psFlag={streamParams.PsFlag}, coreSrIndex={streamParams.CoreSrIndex}");
                                }
                                // Each AU wrapped as its own LATM/LOAS AudioMuxElement (verified
                                // against ffmpeg's own `loas` demuxer - README "Aggiornamento 23"):
                                // plain ADTS can't reliably signal SBR/PS, which HE-AACv2 (DAB+'s
                                // usual profile) needs a decoder to know about up front.
                                foreach (var au in aus)
                                {
                                    var latmFrame = DabAacFramer.BuildLatmFrame(au.Frame.Length, streamParams, au.Frame);
                                    await writer.WriteAsync(latmFrame, token);
                                    audioBytesWritten += latmFrame.Length;
                                }
                            }
                            else
                            {
                                rsFail++;
                                blocksInBuffer = 4; // shift one CIF, matching mp4processor.cpp's own recovery
                            }

                            if (Environment.GetEnvironmentVariable("DAB_AUDIO_VERBOSE") == "1")
                                Console.WriteLine($"[DAB audio verbose] cif={cifsProcessed}, metric={metric}, firecode={(ok ? "OK" : "fail")}, rs={(rsAllOk ? "OK" : "fail")}");
                        }
                        if (cifsProcessed % 40 == 0)
                            Console.WriteLine($"[DAB audio] cif {cifsProcessed}: metric={metric}, firecodeOk={firecodeOk}, firecodeFail={firecodeFail}, bytesWritten={audioBytesWritten}");
                    }
                }

                const int frameSamples = 196_608;
                var alreadyConsumedThisCycle = prsConsumedSamples + (SymbolsPerFrame - 1) * SymbolSamples;
                try { await reader.SkipAsync(frameSamples - alreadyConsumedThisCycle, token); }
                catch (EndOfStreamException) { break; }
                samplesConsumed += frameSamples;

                const int stallFramesBeforeResync = 30;
                if (framesSinceLastFibOk >= stallFramesBeforeResync)
                {
                    Console.WriteLine($"[DAB audio] {framesSinceLastFibOk} frames without FIC progress - forcing full resync");
                    needsBlindNullSearch = true;
                    framesSinceLastFibOk = 0;
                    // See the matching comment in DecodeFileAsync's own resync-on-stall block: without
                    // this, AcquireSyncAsync's coarse-shift hysteresis just re-locks onto the same
                    // stale (possibly wrong) _lastCoarseShiftBins every time, defeating this escape.
                    _lastCoarseShiftBins = 0;
                    ResetSyncAccumulator();
                }
            }

            cifDumpWriter?.Dispose();
            return $"Processed {frameCount} frames, {cifsProcessed} CIFs, wrote {audioBytesWritten} bytes to {outFile}. " +
                   $"fibsOk={fic.FibsOk}, fibsFailed={fic.FibsFailed}, ensemble='{fic.Ensemble.Label}', " +
                   $"resolvedSubChannel={(deinterleaver != null)}, subChBitRate={subChBitRate}kbps, " +
                   $"firecodeOk={firecodeOk}, firecodeFail={firecodeFail}, rsOk={rsOk}, rsFail={rsFail}";
        }

        // ROUND 36: absolute ground-truth PRS locator - reads raw file bytes directly (bypassing
        // BOTH this project's own WaitForNullSymbolPreciseAsync AND dab-cmdline's timesyncer, so
        // neither tool's own null-detector bias can contaminate the answer), converts to complex
        // samples the same way DabSampleReader does, and tiles the same FFT-matched-filter
        // correlation used throughout this file across a wide ABSOLUTE byte range from a given
        // start position - reporting the single strongest PRS correlation peak's ABSOLUTE sample
        // index. This is the direct, assumption-free measurement that three earlier round-35
        // attempts tonight tried to shortcut via indirect reasoning about leadIn/searchHalfRange
        // conventions (and got wrong each time) - built after finding the diagnostic tools used for
        // those attempts (--dab-test-lag/ScanWideAcquireSyncAsync) anchor via the OLD coarse
        // WaitForNullSymbolAsync, not the precise one this project's real decode path actually
        // uses, making their "lag" values not directly comparable to AcquireSyncAsync's own.
        public async Task<string> BlindAbsolutePrsScanAsync(string filePath, long startSample, int rangeSamples, CancellationToken token)
        {
            await using var fileStream = File.OpenRead(filePath);
            fileStream.Seek(startSample * 2, SeekOrigin.Begin);
            var raw = new byte[(long)(rangeSamples + FftSize) * 2];
            var totalRead = 0;
            while (totalRead < raw.Length)
            {
                var n = await fileStream.ReadAsync(raw.AsMemory(totalRead, raw.Length - totalRead), token);
                if (n == 0) break;
                totalRead += n;
            }
            var totalSamples = totalRead / 2;
            var samples = new Complex[totalSamples];
            for (var i = 0; i < totalSamples; i++)
                samples[i] = new Complex((raw[i * 2] - 128.0) / 128.0, (raw[i * 2 + 1] - 128.0) / 128.0);

            var ref0 = GetShiftedReference(0);
            var results = new System.Collections.Generic.List<(long absPos, double mag)>();
            const int step = 1024; // 50% overlap with FftSize=2048, so no candidate position is ever missed between tiles
            for (var basePos = 0; basePos + FftSize <= totalSamples; basePos += step)
            {
                var tileFft = new Complex[FftSize];
                Array.Copy(samples, basePos, tileFft, 0, FftSize);
                Fft.Forward(tileFft);
                var v = new Complex[FftSize];
                for (var i = 0; i < FftSize; i++) v[i] = tileFft[i] * Complex.Conjugate(ref0[i]);
                for (var i = 0; i < FftSize; i++) v[i] = Complex.Conjugate(v[i]);
                Fft.Forward(v);
                for (var i = 0; i < FftSize; i++) v[i] = Complex.Conjugate(v[i]) / FftSize;
                for (var lag = 0; lag < step + (FftSize - step); lag++)
                {
                    if (lag >= FftSize) break;
                    results.Add((startSample + basePos + lag, v[lag].Magnitude));
                }
            }

            var lines = new System.Text.StringBuilder();
            lines.AppendLine($"Blind absolute PRS scan: startSample={startSample}, rangeSamples={rangeSamples}, shift=0");
            var top = results.OrderByDescending(r => r.mag).Take(10).ToList();
            var avg = results.Count > 0 ? results.Average(r => r.mag) : 0;
            lines.AppendLine($"Background avg magnitude over whole scan: {avg:F3}");
            foreach (var (absPos, mag) in top)
                lines.AppendLine($"  absPos={absPos}, mag={mag:F1}, ratio={mag / Math.Max(avg, 1e-9):F1}");
            return lines.ToString();
        }

        // Companion to BlindAbsolutePrsScanAsync: takes an ABSOLUTE file sample position (as found
        // by that scan) and directly tests real fold + all 16 bit-convention FIC decodes there,
        // reading straight from the file with no null-detector or frame-relative lag involved at
        // all - the most direct possible verification that a ground-truth-located PRS position
        // actually decodes.
        public async Task<string> TestAbsolutePositionDecodeAsync(string filePath, long absPos, int shiftKHz, CancellationToken token, double fineHz = 0, double slopeMilliDegPerCarrier = 0)
        {
            await using var fileStream = File.OpenRead(filePath);
            fileStream.Seek(absPos * 2, SeekOrigin.Begin);
            const int needed = FftSize + 4 * SymbolSamples;
            var raw = new byte[needed * 2];
            var totalRead = 0;
            while (totalRead < raw.Length)
            {
                var n = await fileStream.ReadAsync(raw.AsMemory(totalRead, raw.Length - totalRead), token);
                if (n == 0) break;
                totalRead += n;
            }
            if (totalRead < raw.Length) return $"not enough samples in file from absPos={absPos} (got {totalRead / 2}, needed {needed})";
            var window = new Complex[needed];
            for (var i = 0; i < needed; i++)
                window[i] = new Complex((raw[i * 2] - 128.0) / 128.0, (raw[i * 2 + 1] - 128.0) / 128.0);

            var totalFreqHz = shiftKHz * 1000.0 + fineHz;
            var slopeRadPerCarrier = slopeMilliDegPerCarrier / 1000.0 * Math.PI / 180.0;
            var variants = new (bool SwapHalves, bool InvertReal, bool InvertImag, bool ReverseCarriers)[16];
            {
                var idxv = 0;
                for (var a = 0; a < 2; a++)
                for (var b = 0; b < 2; b++)
                for (var c = 0; c < 2; c++)
                for (var d = 0; d < 2; d++)
                    variants[idxv++] = (a == 1, b == 1, c == 1, d == 1);
            }

            Complex[]? prevFft = null;
            var rawSoft = new double[9216];
            var foldPhasor = Complex.Zero;
            for (var step = 0; step < 4; step++)
            {
                var symStart = step * SymbolSamples;
                var tu = new Complex[FftSize];
                Array.Copy(window, symStart, tu, 0, FftSize);
                ApplyNco(tu, totalFreqHz, step * SymbolSamples);
                var fft = Fft2048(tu);
                if (prevFft != null)
                {
                    var blockOffset = (step - 1) * 3072;
                    foreach (var (carrier, n) in DabFrequencyInterleaver.CarrierToIndex)
                    {
                        var bin = carrier > 0 ? carrier : FftSize + carrier;
                        var diff = fft[bin] * Complex.Conjugate(prevFft[bin]);
                        diff *= Complex.FromPolarCoordinates(1, slopeRadPerCarrier * carrier);
                        rawSoft[blockOffset + n] = diff.Real;
                        rawSoft[blockOffset + 1536 + n] = diff.Imaginary;
                        foldPhasor += diff.Magnitude < 1e-9 ? Complex.Zero : Complex.FromPolarCoordinates(1, 4 * diff.Phase);
                    }
                }
                prevFft = fft;
            }

            var foldConcentration = foldPhasor.Magnitude / 4608.0;
            var rotationCorrection = Complex.FromPolarCoordinates(1, -foldPhasor.Phase / 4);
            for (var block = 0; block < 3; block++)
            {
                var blockOffset = block * 3072;
                for (var n = 0; n < 1536; n++)
                {
                    var c = new Complex(rawSoft[blockOffset + n], rawSoft[blockOffset + 1536 + n]) * rotationCorrection;
                    rawSoft[blockOffset + n] = c.Real;
                    rawSoft[blockOffset + 1536 + n] = c.Imaginary;
                }
            }

            var canonical = QuantizeSoftBits(rawSoft);
            var lines = new System.Text.StringBuilder();
            lines.AppendLine($"Absolute position test at absPos={absPos}, shiftKHz={shiftKHz}, fineHz={fineHz}: fold={foldConcentration:F4}");
            for (var v = 0; v < variants.Length; v++)
            {
                var (swapHalves, invertReal, invertImag, reverseCarriers) = variants[v];
                var fb = new sbyte[9216];
                for (var block = 0; block < 3; block++)
                {
                    var blockOffset = block * 3072;
                    for (var n = 0; n < 1536; n++)
                    {
                        var src = reverseCarriers ? 1535 - n : n;
                        var r = canonical[blockOffset + src];
                        var i = canonical[blockOffset + 1536 + src];
                        if (invertReal) r = (sbyte)-r;
                        if (invertImag) i = (sbyte)-i;
                        if (!swapHalves) { fb[blockOffset + n] = r; fb[blockOffset + 1536 + n] = i; }
                        else { fb[blockOffset + n] = i; fb[blockOffset + 1536 + n] = r; }
                    }
                }
                var fic = new DabFicDecoder();
                fic.ProcessFrame(fb);
                lines.AppendLine($"  variant {v} ({variants[v]}): fibsOk={fic.FibsOk}, fibsFailed={fic.FibsFailed}, ensemble='{fic.Ensemble.Label}'");
            }

            return lines.ToString();
        }

        // Tests whether AcquireSyncAsync's narrow +-252 matched-filter search (searchHalfRange)
        // is missing a STRONGER, real PRS peak elsewhere in the null-search's margin - inspired by
        // reading dab-cmdline's own dab-processor.cpp, whose phaseSynchronizer.findIndex searches
        // the FULL T_u=2048-sample window after its null detector, not a narrow +-252 slice. If
        // this project's own nullEnd estimate has a bias larger than searchHalfRange but smaller
        // than one whole symbol period, the earlier k*T_s-stepped ScanSymbolOffsetDecodeAsync
        // sweep (which only tested EXACT multiples of T_s away) would never have found it either -
        // this is the missing granularity. Reports the top candidates by matched-filter magnitude
        // across the WHOLE valid lag range, and for the top few, runs real FIC decode (with the
        // round-20 slope+rotation fix, all 16 conventions) to see if any of them actually work.
        public async Task<string> ScanWideAcquireSyncAsync(string filePath, int targetFrameNumber, CancellationToken token)
        {
            _lastCoarseShiftBins = 0;
            ResetSyncAccumulator();
            await using var fileStream = File.OpenRead(filePath);
            var reader = new DabSampleReader(fileStream);
            var needsBlindNullSearch = true;
            var frameCount = 0;

            while (frameCount < targetFrameNumber - 1)
            {
                if (needsBlindNullSearch)
                {
                    var found = await reader.WaitForNullSymbolAsync(token);
                    if (!found) return "ran out of file before reaching target frame";
                    needsBlindNullSearch = false;
                }
                int prsConsumedSamplesSkip;
                try { (_, _, _, _, prsConsumedSamplesSkip) = await AcquireSyncAsync(reader, token); }
                catch (EndOfStreamException) { return "EOF before target frame"; }
                await reader.SkipAsync(3 * SymbolSamples, token);
                const int frameSamplesSkip = 196_608;
                await reader.SkipAsync(frameSamplesSkip - (prsConsumedSamplesSkip + 3 * SymbolSamples), token);
                frameCount++;
            }

            if (needsBlindNullSearch)
            {
                var found2 = await reader.WaitForNullSymbolAsync(token);
                if (!found2) return "ran out of file before reaching target frame";
            }

            // leadIn = FftSize keeps enough room before AND after the search range for both the
            // guardStart CFO calc (needs leadIn+lag-GuardSamples >= 0 for any lag in [0,FftSize))
            // and the final tu extraction (needs leadIn+lag+FftSize <= window.Length).
            var leadIn = FftSize;
            var window = await reader.PeekAsync(leadIn + 2 * FftSize, token);

            var rawFft = new Complex[FftSize];
            Array.Copy(window, leadIn, rawFft, 0, FftSize);
            Fft.Forward(rawFft);

            const int maxShift = 100;
            var candidates = new System.Collections.Generic.List<(int shift, int lag, double peak, double background)>();

            for (var shift = -maxShift; shift <= maxShift; shift++)
            {
                var shiftedRef = GetShiftedReference(shift);
                var v = (Complex[])rawFft.Clone();
                for (var i = 0; i < FftSize; i++) v[i] *= Complex.Conjugate(shiftedRef[i]);
                for (var i = 0; i < FftSize; i++) v[i] = Complex.Conjugate(v[i]);
                Fft.Forward(v);
                for (var i = 0; i < FftSize; i++) v[i] = Complex.Conjugate(v[i]) / FftSize;

                var bestMagThisShift = -1.0;
                var bestLagThisShift = 0;
                for (var lag = 0; lag < FftSize; lag++)
                {
                    if (v[lag].Magnitude > bestMagThisShift) { bestMagThisShift = v[lag].Magnitude; bestLagThisShift = lag; }
                }
                var backgroundSum = 0.0;
                for (var i = 0; i < FftSize / 2; i++) backgroundSum += v[i].Magnitude;
                var background = backgroundSum / (FftSize / 2.0);
                candidates.Add((shift, bestLagThisShift, bestMagThisShift, background));
            }

            var lines = new System.Text.StringBuilder();
            lines.AppendLine($"Wide AcquireSync scan at frame {targetFrameNumber} (full [0,{FftSize}) lag range, not just +-252 around GuardSamples={GuardSamples}):");
            var topByPeak = candidates.OrderByDescending(c => c.peak).Take(15);
            foreach (var c in topByPeak)
                lines.AppendLine($"  shift={c.shift,4}, lag={c.lag,5} (vs narrow-search range [{GuardSamples - 252},{GuardSamples + 252}]), peak={c.peak:F1}, ratio={c.peak / c.background:F2}");

            // Also report the FULL per-lag profile at shift=0 specifically (the shift my normal
            // hysteresis-based search has been converging to, and where fold is independently
            // known to be excellent, 0.86-0.98) - to see if a stronger lag exists OUTSIDE the
            // narrow [252,756] window even at this same, fold-verified-good shift.
            {
                var shiftedRef = GetShiftedReference(0);
                var v = (Complex[])rawFft.Clone();
                for (var i = 0; i < FftSize; i++) v[i] *= Complex.Conjugate(shiftedRef[i]);
                for (var i = 0; i < FftSize; i++) v[i] = Complex.Conjugate(v[i]);
                Fft.Forward(v);
                for (var i = 0; i < FftSize; i++) v[i] = Complex.Conjugate(v[i]) / FftSize;
                var perLag = new System.Collections.Generic.List<(int lag, double mag)>();
                for (var lag = 0; lag < FftSize; lag++) perLag.Add((lag, v[lag].Magnitude));
                lines.AppendLine("\nTop 15 lags at shift=0 specifically (full range):");
                foreach (var p in perLag.OrderByDescending(p => p.mag).Take(15))
                    lines.AppendLine($"  lag={p.lag,5} (narrow range was [{GuardSamples - 252},{GuardSamples + 252}]): mag={p.mag:F2}");
            }

            return lines.ToString();
        }

        // Directly tests real FIC decode (slope+rotation-corrected, all 16 conventions) using a
        // SPECIFIC (shift, lag) candidate as the PRS position - built to test the lag=1029
        // candidate found by ScanWideAcquireSyncAsync (stronger matched-filter magnitude than
        // anything in the normal +-252 search window, and never tested by the earlier k*T_s-
        // stepped symbol-offset scan since it's a sub-symbol-period, larger-than-252-sample gap).
        public async Task<string> TestSpecificLagDecodeAsync(string filePath, int targetFrameNumber, int shift, int lag, CancellationToken token)
        {
            _lastCoarseShiftBins = 0;
            ResetSyncAccumulator();
            await using var fileStream = File.OpenRead(filePath);
            var reader = new DabSampleReader(fileStream);
            var needsBlindNullSearch = true;
            var frameCount = 0;

            while (frameCount < targetFrameNumber - 1)
            {
                if (needsBlindNullSearch)
                {
                    var found = await reader.WaitForNullSymbolAsync(token);
                    if (!found) return "ran out of file before reaching target frame";
                    needsBlindNullSearch = false;
                }
                int prsConsumedSamplesSkip;
                try { (_, _, _, _, prsConsumedSamplesSkip) = await AcquireSyncAsync(reader, token); }
                catch (EndOfStreamException) { return "EOF before target frame"; }
                await reader.SkipAsync(3 * SymbolSamples, token);
                const int frameSamplesSkip = 196_608;
                await reader.SkipAsync(frameSamplesSkip - (prsConsumedSamplesSkip + 3 * SymbolSamples), token);
                frameCount++;
            }

            if (needsBlindNullSearch)
            {
                var found2 = await reader.WaitForNullSymbolAsync(token);
                if (!found2) return "ran out of file before reaching target frame";
            }

            var leadIn = FftSize;
            var window = await reader.PeekAsync(leadIn + 2 * FftSize + 4 * SymbolSamples, token);
            var totalFreqHz = shift * 1000.0; // no fine CFO refinement for this direct test - coarse shift only

            const double slopeRadPerCarrier = 0; // round 33: see the matching comment in DecodeFileAsync - this stale +-0.0345deg/carrier constant was found to actively hurt fold, not help it, once the coarse-shift bug is fixed.
            var variants = new (bool SwapHalves, bool InvertReal, bool InvertImag, bool ReverseCarriers)[16];
            {
                var idxv = 0;
                for (var a = 0; a < 2; a++)
                for (var b = 0; b < 2; b++)
                for (var c = 0; c < 2; c++)
                for (var d = 0; d < 2; d++)
                    variants[idxv++] = (a == 1, b == 1, c == 1, d == 1);
            }

            var startBase = leadIn + lag; // PRS's own useful-part start
            Complex[]? prevFft = null;
            var rawSoft = new double[9216];
            var foldPhasor = Complex.Zero;
            for (var step = 0; step < 4; step++)
            {
                var symStart = startBase + step * SymbolSamples;
                if (symStart + FftSize > window.Length) return "window too short for this lag - increase peek margin";
                var tu = new Complex[FftSize];
                Array.Copy(window, symStart, tu, 0, FftSize);
                ApplyNco(tu, totalFreqHz, step * SymbolSamples);
                var fft = Fft2048(tu);
                if (prevFft != null)
                {
                    var blockOffset = (step - 1) * 3072;
                    foreach (var (carrier, n) in DabFrequencyInterleaver.CarrierToIndex)
                    {
                        var bin = carrier > 0 ? carrier : FftSize + carrier;
                        var diff = fft[bin] * Complex.Conjugate(prevFft[bin]);
                        diff *= Complex.FromPolarCoordinates(1, slopeRadPerCarrier * carrier);
                        rawSoft[blockOffset + n] = diff.Real;
                        rawSoft[blockOffset + 1536 + n] = diff.Imaginary;
                        foldPhasor += diff.Magnitude < 1e-9 ? Complex.Zero : Complex.FromPolarCoordinates(1, 4 * diff.Phase);
                    }
                }
                prevFft = fft;
            }

            var foldConcentration = foldPhasor.Magnitude / 4608.0;
            var rotationCorrection = Complex.FromPolarCoordinates(1, -foldPhasor.Phase / 4);
            for (var block = 0; block < 3; block++)
            {
                var blockOffset = block * 3072;
                for (var n = 0; n < 1536; n++)
                {
                    var c = new Complex(rawSoft[blockOffset + n], rawSoft[blockOffset + 1536 + n]) * rotationCorrection;
                    rawSoft[blockOffset + n] = c.Real;
                    rawSoft[blockOffset + 1536 + n] = c.Imaginary;
                }
            }

            var canonical = QuantizeSoftBits(rawSoft);
            var lines = new System.Text.StringBuilder();
            lines.AppendLine($"Direct test at frame {targetFrameNumber}, shift={shift}, lag={lag}: fold={foldConcentration:F4}");
            for (var v = 0; v < variants.Length; v++)
            {
                var (swapHalves, invertReal, invertImag, reverseCarriers) = variants[v];
                var fb = new sbyte[9216];
                for (var block = 0; block < 3; block++)
                {
                    var blockOffset = block * 3072;
                    for (var n = 0; n < 1536; n++)
                    {
                        var src = reverseCarriers ? 1535 - n : n;
                        var r = canonical[blockOffset + src];
                        var i = canonical[blockOffset + 1536 + src];
                        if (invertReal) r = (sbyte)-r;
                        if (invertImag) i = (sbyte)-i;
                        if (!swapHalves) { fb[blockOffset + n] = r; fb[blockOffset + 1536 + n] = i; }
                        else { fb[blockOffset + n] = i; fb[blockOffset + 1536 + n] = r; }
                    }
                }
                var fic = new DabFicDecoder();
                fic.ProcessFrame(fb);
                lines.AppendLine($"  variant {v} ({variants[v]}): fibsOk={fic.FibsOk}, fibsFailed={fic.FibsFailed}, ensemble='{fic.Ensemble.Label}'");
            }

            return lines.ToString();
        }

        // Fine-grained sweep of the Viterbi path metric itself (not fold, not matched-filter
        // magnitude - the ground-truth "how close to a real, confident decode" measure) for small
        // (+-40 sample) perturbations around AcquireSyncAsync's own chosen PRS position, with full
        // fine-CFO correction and the round-20 slope+rotation fix applied - checks whether a
        // slightly different integer sample offset, too small to show up in fold (rotation-
        // invariant) but not tested by the coarse +-252/whole-symbol scans, meaningfully lowers
        // the metric toward dab-cmdline's own validated-good range (54000-113000, this project's
        // best so far is 138000-146000, noise baseline ~148775).
        public async Task<string> ScanFineMetricAsync(string filePath, int targetFrameNumber, CancellationToken token)
        {
            _lastCoarseShiftBins = 0;
            ResetSyncAccumulator();
            await using var fileStream = File.OpenRead(filePath);
            var reader = new DabSampleReader(fileStream);
            var needsBlindNullSearch = true;
            var frameCount = 0;

            while (frameCount < targetFrameNumber - 1)
            {
                if (needsBlindNullSearch)
                {
                    var found = await reader.WaitForNullSymbolAsync(token);
                    if (!found) return "ran out of file before reaching target frame";
                    needsBlindNullSearch = false;
                }
                int prsConsumedSamplesSkip;
                try { (_, _, _, _, prsConsumedSamplesSkip) = await AcquireSyncAsync(reader, token); }
                catch (EndOfStreamException) { return "EOF before target frame"; }
                await reader.SkipAsync(3 * SymbolSamples, token);
                const int frameSamplesSkip = 196_608;
                await reader.SkipAsync(frameSamplesSkip - (prsConsumedSamplesSkip + 3 * SymbolSamples), token);
                frameCount++;
            }

            if (needsBlindNullSearch)
            {
                var found2 = await reader.WaitForNullSymbolAsync(token);
                if (!found2) return "ran out of file before reaching target frame";
            }

            const int sweepHalfRange = 40;
            var leadIn = sweepHalfRange + 10;
            var window = await reader.PeekAsync(leadIn + 4 * SymbolSamples + sweepHalfRange, token);

            Complex[] prsWindow0;
            double freqOffsetHz;
            int coarseShiftBins;
            try { (prsWindow0, freqOffsetHz, coarseShiftBins, _, _) = await AcquireSyncAsync(reader, token); }
            catch (EndOfStreamException) { return "EOF acquiring sync (note: this consumes the reader position AFTER the peek above, fine since we only needed the peek for the window contents)"; }
            var totalFreqHz = coarseShiftBins * 1000.0 + freqOffsetHz;
            const double slopeRadPerCarrier = 0; // round 33: see the matching comment in DecodeFileAsync - this stale +-0.0345deg/carrier constant was found to actively hurt fold, not help it, once the coarse-shift bug is fixed.

            var lines = new System.Text.StringBuilder();
            lines.AppendLine($"Fine metric scan at frame {targetFrameNumber}, coarseShiftBins={coarseShiftBins}, freqOffsetHz={freqOffsetHz:F1}:");
            var results = new System.Collections.Generic.List<(int d, int bestMetric, double fold)>();

            for (var d = -sweepHalfRange; d <= sweepHalfRange; d++)
            {
                var startBase = leadIn + d;
                if (startBase < 0 || startBase + 4 * SymbolSamples > window.Length) continue;

                Complex[]? prevFft = null;
                var rawSoft = new double[9216];
                var foldPhasor = Complex.Zero;
                for (var step = 0; step < 4; step++)
                {
                    var symStart = startBase + step * SymbolSamples;
                    var tu = new Complex[FftSize];
                    Array.Copy(window, symStart, tu, 0, FftSize);
                    ApplyNco(tu, totalFreqHz, step * SymbolSamples);
                    var fft = Fft2048(tu);
                    if (prevFft != null)
                    {
                        var blockOffset = (step - 1) * 3072;
                        foreach (var (carrier, n) in DabFrequencyInterleaver.CarrierToIndex)
                        {
                            var bin = carrier > 0 ? carrier : FftSize + carrier;
                            var diff = fft[bin] * Complex.Conjugate(prevFft[bin]);
                            diff *= Complex.FromPolarCoordinates(1, slopeRadPerCarrier * carrier);
                            rawSoft[blockOffset + n] = diff.Real;
                            rawSoft[blockOffset + 1536 + n] = diff.Imaginary;
                            foldPhasor += diff.Magnitude < 1e-9 ? Complex.Zero : Complex.FromPolarCoordinates(1, 4 * diff.Phase);
                        }
                    }
                    prevFft = fft;
                }
                var fold = foldPhasor.Magnitude / 4608.0;
                var rotationCorrection = Complex.FromPolarCoordinates(1, -foldPhasor.Phase / 4);
                for (var block = 0; block < 3; block++)
                {
                    var blockOffset = block * 3072;
                    for (var n = 0; n < 1536; n++)
                    {
                        var c = new Complex(rawSoft[blockOffset + n], rawSoft[blockOffset + 1536 + n]) * rotationCorrection;
                        rawSoft[blockOffset + n] = c.Real;
                        rawSoft[blockOffset + 1536 + n] = c.Imaginary;
                    }
                }
                var q = QuantizeSoftBits(rawSoft);
                var fic = new DabFicDecoder();
                fic.ProcessFrame(q);
                var bestMetric = fic.LastMetrics.Min();
                results.Add((d, bestMetric, fold));
            }

            foreach (var r in results.OrderBy(r => r.bestMetric).Take(15))
                lines.AppendLine($"  d={r.d,4}: bestMetric={r.bestMetric}, fold={r.fold:F4}");

            return lines.ToString();
        }

        // Tries REAL FIC decode (slope+rotation-corrected, all 16 bit conventions) at EVERY
        // possible symbol offset within +-one frame of the position AcquireSyncAsync currently
        // chooses (README "Aggiornamento 21") - absCoherence can't distinguish "true PRS" from
        // "some other real symbol" on a genuinely multipath channel (the ideal PRS table only
        // matches up to an unknown per-carrier channel phase, which is exactly why DAB uses
        // differential encoding instead of requiring channel estimation - ScanSymbolOffsetAsync's
        // null result doesn't rule out a wrong-symbol hypothesis, it just means that test can't
        // see it either way). A real FIC decode success (CRC passing at a non-chance rate) is
        // possible ONLY at the true L1-L4 position, immune to multipath, so this is the
        // decisive version of the same underlying question.
        public async Task<string> ScanSymbolOffsetDecodeAsync(string filePath, int targetFrameNumber, CancellationToken token, int maxK = 76)
        {
            _lastCoarseShiftBins = 0;
            ResetSyncAccumulator();
            await using var fileStream = File.OpenRead(filePath);
            var reader = new DabSampleReader(fileStream);
            var needsBlindNullSearch = true;
            var frameCount = 0;

            while (frameCount < targetFrameNumber - 1)
            {
                if (needsBlindNullSearch)
                {
                    var found = await reader.WaitForNullSymbolAsync(token);
                    if (!found) return "ran out of file before reaching target frame";
                    needsBlindNullSearch = false;
                }
                int prsConsumedSamplesSkip;
                try { (_, _, _, _, prsConsumedSamplesSkip) = await AcquireSyncAsync(reader, token); }
                catch (EndOfStreamException) { return "EOF before target frame"; }
                await reader.SkipAsync(3 * SymbolSamples, token);
                const int frameSamplesSkip = 196_608;
                await reader.SkipAsync(frameSamplesSkip - (prsConsumedSamplesSkip + 3 * SymbolSamples), token);
                frameCount++;
            }

            if (needsBlindNullSearch)
            {
                var found2 = await reader.WaitForNullSymbolAsync(token);
                if (!found2) return "ran out of file before reaching target frame";
            }

            Complex[] prsWindow0;
            double freqOffsetHz;
            int coarseShiftBins;
            try { (prsWindow0, freqOffsetHz, coarseShiftBins, _, _) = await AcquireSyncAsync(reader, token); }
            catch (EndOfStreamException) { return "EOF acquiring sync"; }
            var totalFreqHz = coarseShiftBins * 1000.0 + freqOffsetHz;

            var margin = maxK * SymbolSamples + 4 * SymbolSamples + 100;
            var window = await reader.PeekAsync(margin * 2, token);
            var zeroInWindow = margin; // k=0's own useful-part start (matches prsWindow0's position)
            const double slopeRadPerCarrier = 0; // round 33: see the matching comment in DecodeFileAsync - this stale +-0.0345deg/carrier constant was found to actively hurt fold, not help it, once the coarse-shift bug is fixed.

            var variants = new (bool SwapHalves, bool InvertReal, bool InvertImag, bool ReverseCarriers)[16];
            {
                var idxv = 0;
                for (var a = 0; a < 2; a++)
                for (var b = 0; b < 2; b++)
                for (var c = 0; c < 2; c++)
                for (var d = 0; d < 2; d++)
                    variants[idxv++] = (a == 1, b == 1, c == 1, d == 1);
            }

            var lines = new System.Text.StringBuilder();
            lines.AppendLine($"Symbol-offset DECODE scan at frame {targetFrameNumber}, k in [-{maxK},{maxK}], 16 conventions each:");
            var bestResults = new System.Collections.Generic.List<(int k, int variant, int fibsOk)>();

            for (var k = -maxK; k <= maxK; k++)
            {
                var startBase = zeroInWindow + k * SymbolSamples;
                if (startBase - GuardSamples < 0 || startBase + 4 * SymbolSamples > window.Length) continue;

                Complex[]? prevFft = null;
                var rawSoft = new double[9216];
                var foldPhasor = Complex.Zero;
                for (var step = 0; step < 4; step++)
                {
                    var symStart = startBase + step * SymbolSamples;
                    var tu = new Complex[FftSize];
                    Array.Copy(window, symStart, tu, 0, FftSize);
                    ApplyNco(tu, totalFreqHz, (long)(k + step) * SymbolSamples);
                    var fft = Fft2048(tu);
                    if (prevFft != null)
                    {
                        var blockOffset = (step - 1) * 3072;
                        foreach (var (carrier, n) in DabFrequencyInterleaver.CarrierToIndex)
                        {
                            var bin = carrier > 0 ? carrier : FftSize + carrier;
                            var diff = fft[bin] * Complex.Conjugate(prevFft[bin]);
                            diff *= Complex.FromPolarCoordinates(1, slopeRadPerCarrier * carrier);
                            rawSoft[blockOffset + n] = diff.Real;
                            rawSoft[blockOffset + 1536 + n] = diff.Imaginary;
                            foldPhasor += diff.Magnitude < 1e-9 ? Complex.Zero : Complex.FromPolarCoordinates(1, 4 * diff.Phase);
                        }
                    }
                    prevFft = fft;
                }

                var rotationCorrection = Complex.FromPolarCoordinates(1, -foldPhasor.Phase / 4);
                for (var block = 0; block < 3; block++)
                {
                    var blockOffset = block * 3072;
                    for (var n = 0; n < 1536; n++)
                    {
                        var c = new Complex(rawSoft[blockOffset + n], rawSoft[blockOffset + 1536 + n]) * rotationCorrection;
                        rawSoft[blockOffset + n] = c.Real;
                        rawSoft[blockOffset + 1536 + n] = c.Imaginary;
                    }
                }

                var canonical = QuantizeSoftBits(rawSoft);
                for (var v = 0; v < variants.Length; v++)
                {
                    var (swapHalves, invertReal, invertImag, reverseCarriers) = variants[v];
                    var fb = new sbyte[9216];
                    for (var block = 0; block < 3; block++)
                    {
                        var blockOffset = block * 3072;
                        for (var n = 0; n < 1536; n++)
                        {
                            var src = reverseCarriers ? 1535 - n : n;
                            var r = canonical[blockOffset + src];
                            var i = canonical[blockOffset + 1536 + src];
                            if (invertReal) r = (sbyte)-r;
                            if (invertImag) i = (sbyte)-i;
                            if (!swapHalves) { fb[blockOffset + n] = r; fb[blockOffset + 1536 + n] = i; }
                            else { fb[blockOffset + n] = i; fb[blockOffset + 1536 + n] = r; }
                        }
                    }
                    var fic = new DabFicDecoder();
                    fic.ProcessFrame(fb);
                    if (fic.FibsOk > 0) bestResults.Add((k, v, fic.FibsOk));
                }
            }

            bestResults.Sort((a, b) => b.fibsOk.CompareTo(a.fibsOk));
            lines.AppendLine($"Found {bestResults.Count} (k,variant) combos with fibsOk>0 (out of {(2 * maxK + 1) * 16} total, chance rate ~{(2 * maxK + 1) * 16 * 12 / 65536.0:F2} expected by pure luck):");
            foreach (var r in bestResults.Take(30))
                lines.AppendLine($"  k={r.k}, variant={r.variant} ({variants[r.variant]}), fibsOk={r.fibsOk}");

            return lines.ToString();
        }

        // Tests whether the TRUE PRS symbol sits a WHOLE NUMBER of symbol periods away from the
        // position AcquireSyncAsync currently chooses (README "Aggiornamento 20"/21) - if this
        // project's null/timing search is landing on a genuine, real OFDM symbol boundary (the
        // excellent post-slope-fix fold proves it is) but the WRONG symbol within the frame (e.g.
        // some MSC symbol instead of the true PRS/L1), the true PRS would be offset by k*T_s for
        // some integer k, not a small sub-symbol sample count - unlike the earlier
        // ScanWideLagCoherenceAsync sweep (which found nothing, but never applied the slope
        // correction now known to be needed), absCoherence is computed here on SLOPE-CORRECTED
        // FFT bins at each candidate, so a real PRS match isn't masked by the same ICI that used
        // to hide it.
        public async Task<string> ScanSymbolOffsetAsync(string filePath, int targetFrameNumber, CancellationToken token)
        {
            _lastCoarseShiftBins = 0;
            ResetSyncAccumulator();
            await using var fileStream = File.OpenRead(filePath);
            var reader = new DabSampleReader(fileStream);
            var needsBlindNullSearch = true;
            var frameCount = 0;

            while (frameCount < targetFrameNumber - 1)
            {
                if (needsBlindNullSearch)
                {
                    var found = await reader.WaitForNullSymbolAsync(token);
                    if (!found) return "ran out of file before reaching target frame";
                    needsBlindNullSearch = false;
                }
                int prsConsumedSamplesSkip;
                try { (_, _, _, _, prsConsumedSamplesSkip) = await AcquireSyncAsync(reader, token); }
                catch (EndOfStreamException) { return "EOF before target frame"; }
                await reader.SkipAsync(3 * SymbolSamples, token);
                const int frameSamplesSkip = 196_608;
                await reader.SkipAsync(frameSamplesSkip - (prsConsumedSamplesSkip + 3 * SymbolSamples), token);
                frameCount++;
            }

            if (needsBlindNullSearch)
            {
                var found2 = await reader.WaitForNullSymbolAsync(token);
                if (!found2) return "ran out of file before reaching target frame";
            }

            Complex[] prsWindow;
            double freqOffsetHz;
            int coarseShiftBins;
            try { (prsWindow, freqOffsetHz, coarseShiftBins, _, _) = await AcquireSyncAsync(reader, token); }
            catch (EndOfStreamException) { return "EOF acquiring sync"; }
            var totalFreqHz = coarseShiftBins * 1000.0 + freqOffsetHz;

            // Peek a window spanning +-78 symbol periods (a bit more than one full frame each way)
            // around the chosen PRS position, so we can extract a full FFT-sized symbol at any
            // candidate offset without needing to re-read from the stream each time.
            const int maxK = 78;
            var margin = maxK * SymbolSamples + FftSize + 100;
            var window = await reader.PeekAsync(margin * 2, token);
            var centerInWindow = margin; // PRS's own useful-part start, by construction of the peek

            var slopeRad = 0.0; // round 33: see DecodeFileAsync's matching comment - the old empirically-found slope constant was found to be a compensation for the coarse-shift comb-ambiguity bug, not a real signal property, and now hurts fold.

            var lines = new System.Text.StringBuilder();
            lines.AppendLine($"Symbol-offset scan at frame {targetFrameNumber}: testing k*T_s offsets from the chosen PRS position (T_s={SymbolSamples} samples), slope-corrected absCoherence:");
            var results = new System.Collections.Generic.List<(int k, double coh)>();
            for (var k = -maxK; k <= maxK; k++)
            {
                var start = centerInWindow + k * SymbolSamples;
                if (start < 0 || start + FftSize > window.Length) continue;
                var tu = new Complex[FftSize];
                Array.Copy(window, start, tu, 0, FftSize);
                ApplyNco(tu, totalFreqHz, (long)k * SymbolSamples);
                var fft = Fft2048(tu);
                // Apply the slope correction per-carrier before scoring against the ideal PRS table.
                foreach (var (carrier, _) in DabPhaseReference.IdealSymbol)
                {
                    var bin = carrier > 0 ? carrier : FftSize + carrier;
                    fft[bin] *= Complex.FromPolarCoordinates(1, slopeRad * carrier);
                }
                var coh = ComputeCoherence(fft);
                results.Add((k, coh));
            }

            var top = results.OrderByDescending(r => r.coh).Take(15);
            foreach (var r in top)
                lines.AppendLine($"  k={r.k,4} (offset {r.k * SymbolSamples,7} samples = {(r.k * SymbolSamples / (double)SymbolSamples):F0} symbol periods): absCoherence={r.coh:F4}");

            return lines.ToString();
        }

        // Diagnostic for the round-15 "comb ambiguity" open issue: AcquireSyncAsync's matched-
        // filter magnitude search picks its lag from only a +-252 window, but the PRS reference's
        // own period-16-in-frequency structure produces comparably-strong correlation peaks every
        // ~128 samples - if the TRUE peak (the one with high absCoherence against the ideal PRS
        // table) isn't the magnitude-winner within that narrow window, this tool finds out by
        // scanning a much WIDER lag range and reporting magnitude AND absCoherence together at
        // every local peak, for the one frame in the file with the highest already-observed fold.
        public async Task<string> ScanWideLagCoherenceAsync(string filePath, int targetFrameNumber, CancellationToken token, int wideHalfRangeParam = 2000, int step = 4)
        {
            _lastCoarseShiftBins = 0;
            ResetSyncAccumulator();
            await using var fileStream = File.OpenRead(filePath);
            var reader = new DabSampleReader(fileStream);
            var needsBlindNullSearch = true;
            var frameCount = 0;

            while (frameCount < targetFrameNumber - 1)
            {
                if (needsBlindNullSearch)
                {
                    var found = await reader.WaitForNullSymbolAsync(token);
                    if (!found) return "ran out of file before reaching target frame";
                    needsBlindNullSearch = false;
                }
                int prsConsumedSamplesSkip;
                try { (_, _, _, _, prsConsumedSamplesSkip) = await AcquireSyncAsync(reader, token); }
                catch (EndOfStreamException) { return "EOF before target frame"; }
                await reader.SkipAsync(3 * SymbolSamples, token);
                const int frameSamplesSkip = 196_608;
                await reader.SkipAsync(frameSamplesSkip - (prsConsumedSamplesSkip + 3 * SymbolSamples), token);
                frameCount++;
            }

            if (needsBlindNullSearch)
            {
                var found2 = await reader.WaitForNullSymbolAsync(token);
                if (!found2) return "ran out of file before reaching target frame";
            }

            // Now positioned right where AcquireSyncAsync would normally search narrowly. Instead,
            // peek a WIDE window and search the full matched-filter correlation magnitude AND
            // absCoherence across +-2000 samples (well beyond the usual +-252), at the shift the
            // normal narrow search would pick (read once to get coarseShiftBins/freqOffsetHz, but
            // don't consume - re-peek wider afterward).
            // Direct per-candidate absCoherence scan (not the IFFT-based matched-filter trick,
            // which only gives valid values for a lag within one circular FftSize period and
            // can't safely cover a +-2000 range) - amplitude-independent, unit-normalized phase
            // match against the ideal PRS table, computed fresh at every candidate offset so
            // there's no wraparound concern at all.
            var wideHalfRange = wideHalfRangeParam;
            var leadIn = wideHalfRange + GuardSamples;
            var window = await reader.PeekAsync(leadIn + FftSize + wideHalfRange + GuardSamples, token);

            var lines = new System.Text.StringBuilder();
            lines.AppendLine($"Wide lag scan at frame {targetFrameNumber}, halfRange={wideHalfRange}, step={step}, leadIn={leadIn}, nominal offset=0 is where AcquireSyncAsync's narrow +-252 search is centered:");
            var results = new System.Collections.Generic.List<(int lag, double coh)>();
            for (var lag = GuardSamples - wideHalfRange; lag <= GuardSamples + wideHalfRange; lag += step)
            {
                if (lag < 0 || leadIn + lag + FftSize > window.Length) continue;
                var tu = new Complex[FftSize];
                Array.Copy(window, leadIn + lag, tu, 0, FftSize);
                var fft = Fft2048(tu);
                var coh = ComputeCoherence(fft);
                results.Add((lag, coh));
            }

            var byCoh = results.OrderByDescending(r => r.coh).Take(15);
            lines.AppendLine("Top 15 by absCoherence (amplitude-independent PRS phase match):");
            foreach (var r in byCoh)
                lines.AppendLine($"  lag={r.lag - GuardSamples,6} (offset from AcquireSyncAsync's normal search center), absCoherence={r.coh:F4}");

            return lines.ToString();
        }

        // Cross-implementation diff tool: dumps every FIC symbol's quantized soft bits (same
        // [real_0..1535, imag_0..1535] per-symbol layout as everywhere else in this file) to a
        // plain text file, one line per symbol, tagged with a running symbol index and the file
        // byte position where that symbol's OWN useful part started - so an external script can
        // line this up against dab-cmdline's own ibits[] dump (added to ofdm-decoder.cpp) via
        // cross-correlation, without needing to know in advance which of dab-cmdline's many
        // (it loops the file) processed symbols corresponds to which of ours. Usage:
        //   dotnet run -- --dab-dump-softbits <inFile> <outFile>
        public async Task<string> DumpSoftBitsAsync(string filePath, string outFile, CancellationToken token)
        {
            _lastCoarseShiftBins = 0;
            ResetSyncAccumulator();
            await using var fileStream = File.OpenRead(filePath);
            var reader = new DabSampleReader(fileStream);
            await using var writer = new StreamWriter(outFile);
            var frameCount = 0;
            var symbolIndex = 0;
            var needsBlindNullSearch = true;

            while (!token.IsCancellationRequested)
            {
                if (needsBlindNullSearch)
                {
                    var found = await reader.WaitForNullSymbolPreciseAsync(token);
                    if (!found) break;
                    needsBlindNullSearch = false;
                }

                Complex[] prsWindow;
                double freqOffsetHz;
                int coarseShiftBins;
                int prsConsumedSamples;
                try { (prsWindow, freqOffsetHz, coarseShiftBins, _, prsConsumedSamples) = await AcquireSyncAsync(reader, token); }
                catch (EndOfStreamException) { break; }

                var totalFreqHz = coarseShiftBins * 1000.0 + freqOffsetHz;
                ApplyNco(prsWindow, totalFreqHz, 0);
                var prevFft = Fft2048(prsWindow);

                var hitEof = false;
                for (var l = 2; l <= 4; l++)
                {
                    var symbolStartFilePos = fileStream.Position;
                    Complex[] symbol;
                    try { symbol = await reader.ReadAsync(SymbolSamples, token); }
                    catch (EndOfStreamException) { hitEof = true; break; }

                    var tu = new Complex[FftSize];
                    Array.Copy(symbol, GuardSamples, tu, 0, FftSize);
                    var sampleOffset = FftSize + (l - 2) * SymbolSamples + GuardSamples;
                    ApplyNco(tu, totalFreqHz, sampleOffset);
                    var fft = Fft2048(tu);

                    var raw = new double[3072];
                    foreach (var (carrier, n) in DabFrequencyInterleaver.CarrierToIndex)
                    {
                        var bin = carrier > 0 ? carrier : FftSize + carrier;
                        var diff = fft[bin] * Complex.Conjugate(prevFft[bin]);
                        raw[n] = diff.Real;
                        raw[1536 + n] = diff.Imaginary;
                    }
                    var q = QuantizeSoftBits(raw);
                    writer.WriteLine($"{symbolIndex}\t{frameCount}\t{l}\t{symbolStartFilePos}\t{string.Join(',', q)}");
                    symbolIndex++;

                    prevFft = fft;
                }
                if (hitEof) break;
                frameCount++;

                const int frameSamples = 196_608; // TF, Mode I
                var alreadyConsumedThisCycle = prsConsumedSamples + 3 * SymbolSamples;
                try { await reader.SkipAsync(frameSamples - alreadyConsumedThisCycle, token); }
                catch (EndOfStreamException) { break; }
            }

            return $"Dumped {symbolIndex} symbols across {frameCount} frames to {outFile}";
        }

        // TEMP diagnostic: for the FIRST frame only, sweeps the PRS extraction point over a narrow
        // +-15 sample range around whatever AcquireSyncAsync chose, and for EACH candidate,
        // measures the PRS-vs-L2 differential fold concentration that WOULD result (L2 stays fixed
        // at its own AcquireSyncAsync-chosen position). If fine timing is the issue, one nearby
        // offset should show a sharp fold spike; if none do, fine timing within this range is ruled
        // out as the explanation for the fold-is-noise mystery (README "Aggiornamento 15/16").
        public async Task<string> ScanFineLagFoldAsync(string filePath, CancellationToken token)
        {
            _lastCoarseShiftBins = 0;
            ResetSyncAccumulator();
            await using var fileStream = File.OpenRead(filePath);
            var reader = new DabSampleReader(fileStream);

            // Warm up the confidence/shift EMA over several frames first (matching every other
            // diagnostic in this investigation, which all converge to coarseShiftBins=-26,
            // confidence~17 after a handful of frames) - the very first frame alone is a poor,
            // unconverged test case.
            for (var warmup = 0; warmup < 20; warmup++)
            {
                var wFound = await reader.WaitForNullSymbolAsync(token);
                if (!wFound) return "no null symbol found during warmup";
                var (_, _, _, _, _) = await AcquireSyncAsync(reader, token);
                await reader.SkipAsync(3 * SymbolSamples, token);
                await reader.SkipAsync((SymbolsPerFrame - 3) * SymbolSamples, token);
            }

            var found = await reader.WaitForNullSymbolAsync(token);
            if (!found) return "no null symbol found";

            const int searchHalfRange = 252;
            const int leadIn = searchHalfRange;
            const int maxLag = GuardSamples + searchHalfRange;
            const int sweepHalfRange = 15;
            // Peek far enough to cover the PRS search window AND, contiguously after it, L2's own
            // guard+useful part (so we can extract L2 independently of wherever AcquireSyncAsync
            // decides to consume up to).
            var window = await reader.PeekAsync(leadIn + FftSize + maxLag + sweepHalfRange + SymbolSamples, token);

            var (prsWindow, freqOffsetHz, coarseShiftBins, _, _) = await AcquireSyncAsync(reader, token);
            var totalFreqHz = coarseShiftBins * 1000.0 + freqOffsetHz;

            // L2 at its normal, AcquireSyncAsync-chosen position (reader cursor is now right after
            // the PRS useful part, i.e. exactly at L2's guard start).
            var l2Symbol = await reader.ReadAsync(SymbolSamples, token);
            var l2Tu = new Complex[FftSize];
            Array.Copy(l2Symbol, GuardSamples, l2Tu, 0, FftSize);
            ApplyNco(l2Tu, totalFreqHz, FftSize + GuardSamples);
            var l2Fft = Fft2048(l2Tu);

            // Figure out which absolute offset into `window` AcquireSyncAsync actually used for
            // PRS, by locating prsWindow's own content (its first sample) within window via the
            // known relationship: AcquireSyncAsync extracts tu at window-relative index
            // (leadIn+bestLag) - reconstruct bestLag from prsWindow vs window directly instead of
            // re-deriving the search, by cross-correlating the (tiny, first-few-samples) prefix.
            var prsStartInWindow = -1;
            for (var candidate = 0; candidate <= maxLag + searchHalfRange; candidate++)
            {
                if (window[candidate] == prsWindow[0]) { prsStartInWindow = candidate; break; }
            }
            if (prsStartInWindow < 0) return "could not locate PRS window offset (unexpected)";

            var lines = new System.Text.StringBuilder();
            lines.AppendLine($"coarseShiftBins={coarseShiftBins}, freqOffsetHz={freqOffsetHz:F1}, chosen PRS offset in window={prsStartInWindow}");
            for (var d = -sweepHalfRange; d <= sweepHalfRange; d++)
            {
                var candidateStart = prsStartInWindow + d;
                if (candidateStart < 0 || candidateStart + FftSize > window.Length) continue;
                var candidateTu = new Complex[FftSize];
                Array.Copy(window, candidateStart, candidateTu, 0, FftSize);
                ApplyNco(candidateTu, totalFreqHz, d); // relative to the chosen position's own t=0
                var candidateFft = Fft2048(candidateTu);

                var foldPhasor = Complex.Zero;
                var count = 0;
                foreach (var (carrier, _) in DabFrequencyInterleaver.CarrierToIndex)
                {
                    var bin = carrier > 0 ? carrier : FftSize + carrier;
                    var diff = l2Fft[bin] * Complex.Conjugate(candidateFft[bin]);
                    if (diff.Magnitude < 1e-9) continue;
                    foldPhasor += Complex.FromPolarCoordinates(1, 4 * diff.Phase);
                    count++;
                }
                var fold = count > 0 ? foldPhasor.Magnitude / count : 0;
                var absCoh = ComputeCoherence(candidateFft);
                lines.AppendLine($"  lagOffset={d,4}: fold={fold:F4}, absCoherence={absCoh:F4}");
            }

            // Second sweep: PRS FIXED at its chosen position, L2's OWN extraction point swept
            // instead - tests whether L2 (not PRS) is the one slightly misaligned (e.g. if there
            // is a small, unaccounted-for gap/overlap between the PRS useful part ending and L2's
            // guard interval beginning).
            var prsTuForL2Sweep = new Complex[FftSize];
            Array.Copy(window, prsStartInWindow, prsTuForL2Sweep, 0, FftSize);
            ApplyNco(prsTuForL2Sweep, totalFreqHz, 0);
            var prsFftFixed = Fft2048(prsTuForL2Sweep);

            var l2NominalStart = prsStartInWindow + FftSize + GuardSamples;
            lines.AppendLine("--- L2 sweep (PRS fixed) ---");
            for (var d = -sweepHalfRange; d <= sweepHalfRange; d++)
            {
                var candidateStart = l2NominalStart + d;
                if (candidateStart < 0 || candidateStart + FftSize > window.Length) continue;
                var candidateTu = new Complex[FftSize];
                Array.Copy(window, candidateStart, candidateTu, 0, FftSize);
                ApplyNco(candidateTu, totalFreqHz, FftSize + GuardSamples + d);
                var candidateFft = Fft2048(candidateTu);

                var foldPhasor2 = Complex.Zero;
                var count2 = 0;
                foreach (var (carrier, _) in DabFrequencyInterleaver.CarrierToIndex)
                {
                    var bin = carrier > 0 ? carrier : FftSize + carrier;
                    var diff = candidateFft[bin] * Complex.Conjugate(prsFftFixed[bin]);
                    if (diff.Magnitude < 1e-9) continue;
                    foldPhasor2 += Complex.FromPolarCoordinates(1, 4 * diff.Phase);
                    count2++;
                }
                var fold2 = count2 > 0 ? foldPhasor2.Magnitude / count2 : 0;
                lines.AppendLine($"  lagOffset={d,4}: fold={fold2:F4}");
            }
            return lines.ToString();
        }

        // TEMP diagnostic (removed after use): tries all 8 combinations of the remaining simple
        // bit-decision conventions (which half of frameBits gets the real-derived bit, and the
        // polarity of each) against the same welle.io-validated capture file, in a single pass
        // (sync/FFT computed once, only the final bit decision differs per variant) - the
        // cheapest and most direct way to rule these in or out now that DecodeFileAsync makes
        // each variant a few seconds instead of a live-radio round trip.
        public async Task<string> SweepBitConventionsAsync(string filePath, CancellationToken token, bool usePreciseNullSearch = true, bool perCarrierNormalize = false)
        {
            _lastCoarseShiftBins = 0;
            ResetSyncAccumulator();
            await using var fileStream = File.OpenRead(filePath);
            var reader = new DabSampleReader(fileStream);

            // 16 variants, not 8: the original 8 (half-swap x real-sign x imag-sign) never
            // actually caught anything even on a file dab-cmdline itself decodes cleanly, so
            // extended with a 4th axis - reversing the carrier SCAN ORDER within each half
            // (n <-> 1535-n) - a structural possibility the sign/swap sweep alone can't probe.
            var variants = new (bool SwapHalves, bool InvertReal, bool InvertImag, bool ReverseCarriers)[16];
            var idx = 0;
            for (var a = 0; a < 2; a++)
            for (var b = 0; b < 2; b++)
            for (var c = 0; c < 2; c++)
            for (var d = 0; d < 2; d++)
                variants[idx++] = (a == 1, b == 1, c == 1, d == 1);
            var fics = variants.Select(_ => new DabFicDecoder()).ToArray();

            var frameCount = 0;
            var needsBlindNullSearch = true;
            while (!token.IsCancellationRequested)
            {
                // See DecodeFileAsync's matching comment ("Aggiornamento 17") - this tool used to
                // re-run the wide blind null search every frame instead of just the first, which
                // silently discarded every other real DAB frame and meant every previous run of
                // this sweep (including the "none of the 8 conventions work" round-11 result) was
                // comparing bit conventions on frames that weren't actually consecutive.
                if (needsBlindNullSearch)
                {
                    var found = usePreciseNullSearch
                        ? await reader.WaitForNullSymbolPreciseAsync(token)
                        : await reader.WaitForNullSymbolAsync(token);
                    if (!found) break;
                    needsBlindNullSearch = false;
                }

                Complex[] prsWindow;
                double freqOffsetHz;
                int coarseShiftBins;
                int prsConsumedSamples;
                try { (prsWindow, freqOffsetHz, coarseShiftBins, _, prsConsumedSamples) = await AcquireSyncAsync(reader, token); }
                catch (EndOfStreamException) { break; }

                var totalFreqHz = coarseShiftBins * 1000.0 + freqOffsetHz;
                ApplyNco(prsWindow, totalFreqHz, 0);
                var prevFft = Fft2048(prsWindow);

                var rawSoft = new double[9216]; // canonical (swapHalves=false, no inversion) layout
                var foldPhasor = Complex.Zero;
                var hitEof = false;
                for (var l = 2; l <= 4; l++)
                {
                    Complex[] symbol;
                    try { symbol = await reader.ReadAsync(SymbolSamples, token); }
                    catch (EndOfStreamException) { hitEof = true; break; }

                    var tu = new Complex[FftSize];
                    Array.Copy(symbol, GuardSamples, tu, 0, FftSize);
                    var sampleOffset = FftSize + (l - 2) * SymbolSamples + GuardSamples;
                    ApplyNco(tu, totalFreqHz, sampleOffset);
                    var fft = Fft2048(tu);

                    var blockOffset = (l - 2) * 3072;
                    foreach (var (carrier, n) in DabFrequencyInterleaver.CarrierToIndex)
                    {
                        var bin = carrier > 0 ? carrier : FftSize + carrier;
                        var diff = fft[bin] * Complex.Conjugate(prevFft[bin]);
                        // SLOPE FIX (README "Aggiornamento 20"): see DecodeFileAsync's matching
                        // comment - a real phase error linear in carrier index (sample-clock-rate
                        // error, not just center frequency) was found and empirically measured at
                        // ~-0.0345deg/carrier via a fold-magnitude sweep on the band edges.
                        // De-ramping here, before accumulating foldPhasor, avoids biasing the
                        // constant-rotation estimate with still-uncorrected edge-carrier noise.
                        diff *= Complex.FromPolarCoordinates(1, 0); // round 33: slope correction removed, see DecodeFileAsync's comment
                        rawSoft[blockOffset + n] = diff.Real;
                        rawSoft[blockOffset + 1536 + n] = diff.Imaginary;
                        foldPhasor += diff.Magnitude < 1e-9 ? Complex.Zero : Complex.FromPolarCoordinates(1, 4 * diff.Phase);
                    }

                    prevFft = fft;
                }
                if (hitEof) break;

                // DE-ROTATION FIX (README "Aggiornamento 20"): a real, consistent residual
                // constellation rotation remains after the slope fix - invisible to "fold" by
                // design, but not to a Gray-coded QPSK bit decision. Applied here BEFORE the
                // 16-way sweep below, since the two fixes are complementary: this removes the
                // CONTINUOUS part of the rotation (mod 90deg), the sweep's swap/invert
                // combinations resolve the remaining 90deg-multiple quadrant ambiguity that a
                // fold-derived correction can never itself distinguish (dividing the fold
                // phasor's angle by 4 yields one of four equally-valid candidates, by construction).
                var rotationCorrection = Complex.FromPolarCoordinates(1, -foldPhasor.Phase / 4);
                for (var block = 0; block < 3; block++)
                {
                    var blockOffset = block * 3072;
                    for (var n = 0; n < 1536; n++)
                    {
                        var c = new Complex(rawSoft[blockOffset + n], rawSoft[blockOffset + 1536 + n]) * rotationCorrection;
                        rawSoft[blockOffset + n] = c.Real;
                        rawSoft[blockOffset + 1536 + n] = c.Imaginary;
                    }
                }

                // TEMP diagnostic: post-correction fold per frame, to confirm this sweep tool
                // actually reaches the same excellent-lock frames DecodeFileAsync found (e.g. the
                // ~0.86-0.95 fold at frame 73 of the original 7d_capture.raw) before concluding a
                // convention/normalization change made no difference there.
                {
                    var postFoldPhasor = Complex.Zero;
                    var postFoldCount = 0;
                    for (var i = 0; i < 4608; i++)
                    {
                        var block = i / 1536;
                        var n = i % 1536;
                        var c = new Complex(rawSoft[block * 3072 + n], rawSoft[block * 3072 + 1536 + n]);
                        if (c.Magnitude < 1e-9) continue;
                        postFoldPhasor += Complex.FromPolarCoordinates(1, 4 * c.Phase);
                        postFoldCount++;
                    }
                    var postFold = postFoldCount > 0 ? postFoldPhasor.Magnitude / postFoldCount : 0;
                    Console.WriteLine($"[DAB sweep post-fold] frame {frameCount + 1}: fold={postFold:F4}");
                }

                // Quantize once in the canonical layout, then derive each variant from it: negate
                // a half to invert it, swap the two halves to swap them - equivalent to redoing
                // the sign/ordering decision per variant, but without re-quantizing 8 times.
                var canonical = perCarrierNormalize ? QuantizeSoftBitsPerCarrier(rawSoft) : QuantizeSoftBits(rawSoft);
                for (var v = 0; v < variants.Length; v++)
                {
                    var (swapHalves, invertReal, invertImag, reverseCarriers) = variants[v];
                    var fb = new sbyte[9216];
                    for (var block = 0; block < 3; block++) // 3 FIC OFDM symbols (l=2,3,4), 3072 bits each
                    {
                        var blockOffset = block * 3072;
                        for (var n = 0; n < 1536; n++)
                        {
                            var src = reverseCarriers ? 1535 - n : n;
                            var r = canonical[blockOffset + src];
                            var i = canonical[blockOffset + 1536 + src];
                            if (invertReal) r = (sbyte)-r;
                            if (invertImag) i = (sbyte)-i;
                            if (!swapHalves) { fb[blockOffset + n] = r; fb[blockOffset + 1536 + n] = i; }
                            else { fb[blockOffset + n] = i; fb[blockOffset + 1536 + n] = r; }
                        }
                    }
                    fics[v].ProcessFrame(fb);
                }
                frameCount++;

                const int frameSamples = 196_608; // TF, Mode I
                var alreadyConsumedThisCycle = prsConsumedSamples + 3 * SymbolSamples;
                try { await reader.SkipAsync(frameSamples - alreadyConsumedThisCycle, token); }
                catch (EndOfStreamException) { break; }
            }

            var lines = new System.Text.StringBuilder();
            lines.AppendLine($"Swept {frameCount} frames across {variants.Length} bit-convention variants:");
            for (var v = 0; v < variants.Length; v++)
            {
                var (swapHalves, invertReal, invertImag, reverseCarriers) = variants[v];
                lines.AppendLine($"  swapHalves={swapHalves}, invertReal={invertReal}, invertImag={invertImag}, reverseCarriers={reverseCarriers}: " +
                                  $"fibsOk={fics[v].FibsOk}, fibsFailed={fics[v].FibsFailed}, ensemble='{fics[v].Ensemble.Label}'");
            }
            return lines.ToString();
        }

        // TEMP diagnostic: wide (+-3000 sample) timing scan at a KNOWN, already frequency-
        // corrected shift, to check whether AcquireSyncAsync's narrow +-252 search (anchored on
        // WaitForNullSymbolAsync's own coarse guess) might be missing an even stronger match
        // further away - i.e. whether the null-detector's timing anchor itself still carries a
        // bias bigger than the narrow search's margin, now that frequency is known to be right.
        public async Task<string> ScanWideTimingAsync(string filePath, int shiftBins, CancellationToken token)
        {
            await using var fileStream = File.OpenRead(filePath);
            var reader = new DabSampleReader(fileStream);
            const int margin = 3000;
            const int leadIn = 3000;

            var found = await reader.WaitForNullSymbolAsync(token);
            if (!found) return "no null symbol found";

            var window = await reader.PeekAsync(leadIn + FftSize + margin, token);
            var refTime = DabPhaseReference.TimeDomain;
            var omega = 2 * Math.PI * shiftBins * 1000.0 / SampleRateHz;

            var bestMag = -1.0;
            var bestOffset = 0;
            var sums = new double[2 * margin + 1];
            for (var off = -margin; off <= margin; off++)
            {
                var sum = Complex.Zero;
                var baseIdx = leadIn + off;
                for (var k = 0; k < FftSize; k++)
                {
                    var derotated = window[baseIdx + k] * Complex.FromPolarCoordinates(1, -omega * k);
                    sum += derotated * Complex.Conjugate(refTime[k]);
                }
                var mag = sum.Magnitude;
                sums[off + margin] = mag;
                if (mag > bestMag) { bestMag = mag; bestOffset = off; }
            }

            var avg = 0.0;
            foreach (var s in sums) avg += s;
            avg /= sums.Length;

            return $"shiftBins={shiftBins}: best offset relative to GuardSamples-anchored nominal = {bestOffset} " +
                   $"(search span +-{margin}), bestMag={bestMag:F2}, avgMag={avg:F2}, ratio={bestMag / Math.Max(avg, 1e-9):F2}";
        }

        // TEMP diagnostic (removed after use): re-verifies symbol identification (which OFDM
        // symbol is really the PRS) with much higher confidence than the live-radio version
        // tried in an earlier round - checks coherence against the known PRS pattern at the
        // symbol position FineSyncSymbolAsync found AND at every neighbouring symbol position
        // (-1 through +4 relative to it) on the welle.io-validated file, averaged over several
        // frames, to rule out an off-by-one in which symbol is treated as PRS vs FIC data.
        public async Task<string> VerifySymbolPositionAsync(string filePath, CancellationToken token)
        {
            await using var fileStream = File.OpenRead(filePath);
            var reader = new DabSampleReader(fileStream);
            const int candidates = 6; // relative symbol offsets: -1, 0(believed PRS), +1, +2, +3, +4
            var sums = new double[candidates];
            var counts = new int[candidates];
            var framesChecked = 0;

            while (framesChecked < 10 && !token.IsCancellationRequested)
            {
                var found = await reader.WaitForNullSymbolAsync(token);
                if (!found) break;

                const int margin = 3000;
                const int leadIn = GuardSamples;
                Complex[] window;
                try { window = await reader.PeekAsync(leadIn + FftSize + margin + 5 * SymbolSamples, token); }
                catch (EndOfStreamException) { break; }

                var refTime = DabPhaseReference.TimeDomain;
                var bestMag = -1.0;
                var bestOffset = 0;
                for (var off = 0; off <= margin; off++)
                {
                    var sum = Complex.Zero;
                    var baseIdx = leadIn + off;
                    for (var k = 0; k < FftSize; k++)
                        sum += window[baseIdx + k] * Complex.Conjugate(refTime[k]);
                    var mag = sum.Magnitude;
                    if (mag > bestMag) { bestMag = mag; bestOffset = off; }
                }
                var prsStart = leadIn + bestOffset;

                for (var c = 0; c < candidates; c++)
                {
                    var start = prsStart + (c - 1) * SymbolSamples;
                    if (start < 0 || start + FftSize > window.Length) continue;
                    var tu = new Complex[FftSize];
                    Array.Copy(window, start, tu, 0, FftSize);
                    var fft = Fft2048(tu);
                    sums[c] += ComputeCoherence(fft);
                    counts[c]++;
                }

                reader.Consume(prsStart + FftSize);
                try { await reader.SkipAsync((SymbolsPerFrame - 1) * SymbolSamples, token); }
                catch (EndOfStreamException) { break; }
                framesChecked++;
            }

            var lines = new System.Text.StringBuilder();
            lines.AppendLine($"Symbol-position coherence over {framesChecked} frames (0 = believed PRS):");
            for (var c = 0; c < candidates; c++)
                lines.AppendLine($"  offset {c - 1}: avgCoherence={sums[c] / Math.Max(1, counts[c]):F4} (n={counts[c]})");
            return lines.ToString();
        }

        private static double ComputeCoherence(Complex[] fft)
        {
            var sum = Complex.Zero;
            var count = 0;
            foreach (var (carrier, ideal) in DabPhaseReference.IdealSymbol)
            {
                var bin = carrier > 0 ? carrier : FftSize + carrier;
                var v = fft[bin] * Complex.Conjugate(ideal);
                if (v.Magnitude < 1e-9) continue;
                sum += v / v.Magnitude;
                count++;
            }
            return count == 0 ? 0 : sum.Magnitude / count;
        }

        // TEMP diagnostic: same phase-coherence metric as ComputeCoherence, but reading each
        // carrier from its coarseShiftBins-shifted bin first - used to check whether the strong,
        // stable AcquireSyncAsync correlation peak (round 15) really corresponds to a genuine PRS
        // phase match once the same shift is applied, or is a strong-but-wrong sidelobe.
        private static double ComputeShiftedCoherence(Complex[] fft, int shiftBins)
        {
            var sum = Complex.Zero;
            var count = 0;
            foreach (var (carrier, ideal) in DabPhaseReference.IdealSymbol)
            {
                var shifted = carrier + shiftBins;
                if (shifted == 0) continue;
                var bin = shifted > 0 ? shifted : FftSize + shifted;
                var v = fft[bin] * Complex.Conjugate(ideal);
                if (v.Magnitude < 1e-9) continue;
                sum += v / v.Magnitude;
                count++;
            }
            return count == 0 ? 0 : sum.Magnitude / count;
        }

        // Time-domain frequency correction (README "Aggiornamento 16"): multiplies a block of raw
        // (pre-FFT) time-domain samples by a numerically-controlled oscillator so that, once FFT'd,
        // every carrier's content lands exactly on its own bin with no residual inter-carrier
        // interference (ICI) - see the big comment where this is called (AcquireSyncAsync's
        // caller) for why this replaced the old "bin-shift for the integer part, constant-phase
        // multiply on the differential product for the fractional part" approach. sampleOffset is
        // the ABSOLUTE sample index of samples[0], relative to one shared t=0 reference (the PRS
        // useful part's own first sample) - using one continuous reference across the whole frame
        // is what keeps the correction phase-consistent from symbol to symbol.
        private static void ApplyNco(Complex[] samples, double freqHz, long sampleOffset)
        {
            // phasor recurrence instead of a sine and a cosine per sample: the same rotation, a fraction of the time
            // (renormalised every 256 samples so the rounding error of the repeated product stays far below anything audible or decodable)
            var omega = 2 * Math.PI * freqHz / SampleRateHz;
            var step = Complex.FromPolarCoordinates(1, -omega);
            var cur = Complex.FromPolarCoordinates(1, -omega * sampleOffset);
            for (var n = 0; n < samples.Length; n++)
            {
                samples[n] *= cur;
                cur *= step;
                if ((n & 255) == 255) cur /= cur.Magnitude;
            }
        }

        // Converts the raw (unscaled) differential-product real/imaginary components collected
        // for one frame into DabViterbiDecoder's soft-value convention (README "Aggiornamento 15").
        // Normalized by the frame's OWN average magnitude rather than a fixed constant, so the
        // soft scale self-adapts to whatever signal gain/SNR this particular frame happens to have
        // instead of assuming a fixed absolute amplitude - a value near the frame's typical
        // magnitude lands near the max-confidence clamp, a much weaker (noisier) one lands close
        // to zero (low confidence), exactly the behavior a soft-decision Viterbi is designed to
        // exploit.
        // internal (not private): DabMscLiveDecoder reuses this exact quantization for live
        // MSC sub-channel fragments too, same convention as FIC's own soft-bit scaling.
        internal static sbyte[] QuantizeSoftBits(double[] raw)
        {
            var sum = 0.0;
            for (var i = 0; i < raw.Length; i++) sum += Math.Abs(raw[i]);
            var avgMag = sum / raw.Length;
            if (avgMag < 1e-12) avgMag = 1;

            const double scale = 60.0; // a typical-magnitude sample lands near +-60, leaving headroom to +-100
            var result = new sbyte[raw.Length];
            for (var i = 0; i < raw.Length; i++)
            {
                var q = raw[i] / avgMag * scale;
                result[i] = (sbyte)Math.Clamp(Math.Round(q), -100, 100);
            }
            return result;
        }

        // Alternative normalization matching dab-cmdline's own ofdm-decoder.cpp exactly (each
        // carrier's real/imag pair divided by THAT CARRIER'S OWN magnitude, discarding per-carrier
        // amplitude entirely) - built while chasing the round-22 "excellent fold, zero decode"
        // mystery. Ruled out as the fix (both normalizations failed equally at the time), but the
        // real root cause turned out to be null-symbol timing precision (WaitForNullSymbolPreciseAsync)
        // - kept as an option since it's a faithful port of the reference implementation's approach.
        // `raw` is 3*3072 laid out the same as QuantizeSoftBits expects: for each of the 3 FIC
        // symbols, 1536 real values followed by 1536 imaginary values, index n and n+1536 forming
        // one carrier's (real, imag) pair.
        private static sbyte[] QuantizeSoftBitsPerCarrier(double[] raw)
        {
            const double scale = 100.0; // matches dab-cmdline's own ibits[i] = real(r1)*128/ab1 headroom
            var result = new sbyte[raw.Length];
            for (var block = 0; block < raw.Length / 3072; block++)
            {
                var blockOffset = block * 3072;
                for (var n = 0; n < 1536; n++)
                {
                    var re = raw[blockOffset + n];
                    var im = raw[blockOffset + 1536 + n];
                    var mag = Math.Sqrt(re * re + im * im);
                    if (mag < 1e-12) mag = 1;
                    result[blockOffset + n] = (sbyte)Math.Clamp(Math.Round(re / mag * scale), -127, 127);
                    result[blockOffset + 1536 + n] = (sbyte)Math.Clamp(Math.Round(im / mag * scale), -127, 127);
                }
            }
            return result;
        }

        // ---- software gain control (the "Auto" gain setting) ----
        /// <summary>When true (default) the "auto" gain mode is our own control loop on the sample level instead of the tuner's AGC.</summary>
        private static bool _selfTestsDone;
        public static bool UseSoftwareAgc { get; set; } = true;
        /// <summary>When the classic null-symbol search fails, anchor on the null found by folding several frames (weak multiplexes).</summary>
        public static bool UseFoldedNullFallback { get; set; } = true;
        /// <summary>Where the control loop starts: a mid-high gain, from which it moves within a second or two.</summary>
        public static double AgcStartGainDb { get; set; } = 38.6;
        /// <summary>Where the control loop of the previous session ended up: the next one (another channel of the same dongle, same antenna) starts there.</summary>
        public static double? LastAgcGainDb { get; private set; }
        private RtlSoftwareAgc? _softAgc;
        private int _softAgcIndex;
        public double InputLevelDb => _softAgc?.LevelDb ?? double.NaN;
        public double InputClippedRatio => _softAgc?.ClippedRatio ?? double.NaN;
        public double CurrentGainDb => _softAgc != null ? RtlSoftwareAgc.GainTableTenthsDb[_softAgcIndex] / 10.0 : _gainTenthsDb / 10.0;

        private async Task RunSoftwareAgcAsync(NetworkStream stream, RtlSoftwareAgc agc, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(50, token);
                    var next = agc.NextGainIndex(_softAgcIndex);
                    if (next == _softAgcIndex) continue;
                    Console.WriteLine($"[DAB agc] level {agc.LevelDb:F1} dB, clipped {agc.ClippedRatio * 100:F2}% -> gain {RtlSoftwareAgc.GainTableTenthsDb[_softAgcIndex] / 10.0} -> {RtlSoftwareAgc.GainTableTenthsDb[next] / 10.0} dB");
                    _softAgcIndex = next;
                    LastAgcGainDb = RtlSoftwareAgc.GainTableTenthsDb[next] / 10.0;
                    lock (_controlLock) { SendCommand(stream, 0x04, RtlSoftwareAgc.GainTableTenthsDb[next]); }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        }

        private async Task ReadLoop(TcpClient client, CancellationToken token)
        {
            using (client)
            using (var stream = client.GetStream())
            {
                try
                {
                    var header = new byte[12];
                    await ReadExact(stream, header, token);

                    SendCommand(stream, 0x02, SampleRateHz);

                    // ROUND 44 (live test with a different, unmeasured dongle: SyncLocked stayed
                    // true but FIC never resolved a single FIB across thousands of attempts, even
                    // after seeding a previously-good 77ppm value): the PPM correction (0x05) used
                    // to be sent AFTER the center-frequency command (0x01) below, and only if
                    // non-zero. librtlsdr applies rtlsdr_set_freq_correction to the tuner's LO at
                    // the time rtlsdr_set_center_freq is (re)computed - sending correction after
                    // frequency meant it likely never actually reached the tuned LO for this
                    // session at all, and skipping the send entirely when the correction was 0
                    // meant a fresh/uncorrected session could silently inherit whatever nonzero
                    // value a PREVIOUS session left in the driver's state (RtlTcpHub keeps rtl_tcp
                    // itself alive across sessions/channel changes, only the TCP client reconnects).
                    // Fixed by always sending correction (even 0, to force a known state) and
                    // sending it BEFORE the frequency command, so the LO is tuned using the
                    // correction this session actually wants from the very first sample.
                    SendCommand(stream, 0x05, _appliedPpmCorrection);
                    Console.WriteLine($"[DAB live] seeded PPM correction: {_appliedPpmCorrection}");
                    SendCommand(stream, 0x01, (uint)(CenterFrequencyHz + TuneOffsetHz));

                    // rtl_tcp's auto gain mode (0x03=0) performed poorly on THE ORIGINAL dongle
                    // this was tuned against - manual 49.6dB was the fix at the time (see README).
                    // ROUND 44: live-tested on a DIFFERENT dongle, sync locked cleanly but fold
                    // (constellation coherence) stayed ~0.2 (should be ~0.9+) for hundreds of
                    // frames straight - the exact symptom this same gain fix was chasing originally,
                    // just possibly the opposite direction this time (a different RF front end can
                    // have a very different optimal/saturation point). Gain is now a SORGENTE card
                    // setting (same as SDR/Spettro) defaulting to the proven manual 49.6dB; an
                    // env var still exists to override per-run without a rebuild while narrowing a
                    // new dongle's sweet spot down live, since it's faster than restarting through
                    // the UI for every candidate value.
                    var gainTenthsDb = int.TryParse(Environment.GetEnvironmentVariable("DAB_GAIN_TENTHS_DB"), out var gdb) ? gdb : _gainTenthsDb;
                    var gainAuto = _gainAuto && !int.TryParse(Environment.GetEnvironmentVariable("DAB_GAIN_TENTHS_DB"), out _);
                    // an Airspy / HackRF is served with its level already normalised (SoapySdrServer.Quantize), so this loop would never see a real
                    // level and would climb to the top gain: those receivers use their own gain control instead
                    var normalisedSource = SDRCrew.Web.Services.Soapy.SoapyDevices.IsSoapyIndex(DeviceIndex) && !SDRCrew.Web.Services.Sdrplay.SdrplayStages.IsSdrplayIndex(DeviceIndex);
                    if (gainAuto && UseSoftwareAgc && !normalisedSource)
                    {
                        // "Auto" = our own gain control on the stream's level (see RtlSoftwareAgc): manual tuner gain, steered from here.
                        SendCommand(stream, 0x03, 1);
                        _softAgcIndex = RtlSoftwareAgc.IndexForGain(LastAgcGainDb ?? AgcStartGainDb);
                        SendCommand(stream, 0x04, RtlSoftwareAgc.GainTableTenthsDb[_softAgcIndex]);
                        _softAgc = new RtlSoftwareAgc(SampleRateHz);
                        Console.WriteLine($"[DAB live] gain mode: software AGC, starting at {RtlSoftwareAgc.GainTableTenthsDb[_softAgcIndex] / 10.0} dB");
                    }
                    else if (gainAuto)
                    {
                        SendCommand(stream, 0x03, 0); // the tuner's own auto gain mode
                        Console.WriteLine("[DAB live] gain mode: auto");
                    }
                    else
                    {
                        SendCommand(stream, 0x03, 1); // manual gain mode
                        SendCommand(stream, 0x04, gainTenthsDb);
                        Console.WriteLine($"[DAB live] gain mode: manual {gainTenthsDb / 10.0}dB");
                    }
                    SendCommand(stream, 0x08, _rtlAgc ? 1 : 0); // receiver (RTL chip) AGC

                    lock (_controlLock) { _controlStream = stream; }

                    var reader = new DabSampleReader(stream, backgroundPump: true);
                    if (_softAgc is { } agc)
                    {
                        reader.RawTap = agc.Process;
                        _ = Task.Run(async () => await RunSoftwareAgcAsync(stream, agc, token));
                    }

                    if (CheckForNullSymbolFirst)
                    {
                        try
                        {
                            // A gain step looks like a hollow in the envelope to the null-symbol check: measure only on a steady stream
                            // (wait until the control has not changed the gain for a moment, then look at fresh samples).
                            if (_softAgc is { } steady)
                            {
                                var waitUntil = DateTime.UtcNow.AddSeconds(3);
                                while (steady.QuietMilliseconds < 800 && DateTime.UtcNow < waitUntil) await Task.Delay(50, token);
                                await reader.SkipAsync(reader.BacklogSamples, token);
                            }
                            var firstSamples = await reader.PeekAsync(DabChannelPrefilter.RequiredSamples, token);
                            var depth = DabChannelPrefilter.Analyze(firstSamples);
                            NullSymbolDepthDb = depth;
                            NoNullSymbol = depth < DabChannelPrefilter.PresentThresholdDb;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) { Console.WriteLine($"[DAB live] null-symbol check failed ({ex.GetType().Name}): continuing normally"); }
                    }

                    var needsBlindNullSearch = true;
                    var lastLiveFibsOk = 0;
                    var framesSinceLastLiveFibOk = 0;
                    var firstNullSearch = true; // later re-anchors only need a short window (see WaitForNullSymbolPreciseAsync)
                    var goodRunFrames = 0; // consecutive frames that produced FIC progress
                    var shiftProbe = new CoarseShiftProbe();
                    var lockedBeforeStall = 0; // length of the good run that just ended
                    _heldShift = null; _decodingShift = null;
                    var mscResynced = false; // the next audio work item follows a gap: its superframe alignment has to be found again
                    var mscFree = System.Threading.Channels.Channel.CreateUnbounded<MscWork>();
                    for (var wi = 0; wi < 3; wi++) mscFree.Writer.TryWrite(new MscWork());
                    var mscWork = System.Threading.Channels.Channel.CreateUnbounded<MscWork>();
                    _mscWork = mscWork;
                    _ = Task.Run(() => MscWorkerAsync(mscWork, mscFree, token));
                    while (!token.IsCancellationRequested)
                    {
                        // See DecodeFileAsync's matching comment ("Aggiornamento 17") for the full
                        // story: re-running the wide blind null search every frame, instead of just
                        // the first time, was silently discarding every other real DAB frame's
                        // worth of data - the actual root cause of the long-standing decode
                        // stalemate, not just a sync-quality issue.
                        if (needsBlindNullSearch)
                        {
                            // WaitForNullSymbolPreciseAsync (README round 22): the old block-scan
                            // null search only ever got AcquireSyncAsync's +-252 search close enough
                            // to a real, strongly-locked frame by chance - the fix that finally
                            // unlocked real FIC decode (fold 0.89-0.94, sustained across many
                            // consecutive frames, vs the old block scan's noise-level fold almost
                            // everywhere in the file).
                            var found = await reader.WaitForNullSymbolPreciseAsync(token, firstNullSearch ? FirstNullSearchFrames : 3);
                            // a weak multiplex has only a shallow hollow where the null symbol is: the classic search above never sees it
                            if (!found && UseFoldedNullFallback) found = await reader.AnchorOnFoldedNullAsync(token);
                            firstNullSearch = false;
                            if (!found)
                            {
                                // the stream is gone (dongle unplugged, rtl_tcp exited): stop here, retrying would spin for ever
                                if (reader.StreamFailed) throw new IOException("the sample stream stopped");
                                Console.WriteLine("[DAB live] no null symbol found - resetting sync accumulator");
                                SyncLocked = false;
                                ResetSyncAccumulator();
                                continue;
                            }
                            needsBlindNullSearch = false;
                        }

                        var iterWatch = System.Diagnostics.Stopwatch.StartNew();
                        var gcPauseBefore = GC.GetTotalPauseDuration().TotalMilliseconds;
                        long tAcq = 0, tFic = 0, tMscSym = 0, tCif = 0;
                        var (prsWindow, freqOffsetHz, coarseShiftBins, confidence, prsConsumedSamples) = await AcquireSyncAsync(reader, token);
                        tAcq = iterWatch.ElapsedMilliseconds;
                        coarseShiftBins += shiftProbe.Follow(coarseShiftBins, freqOffsetHz);
                        SyncConfidence = confidence;
                        // Require several consecutive accumulated-confidence readings above
                        // threshold before reporting a genuine lock, and drop it again only after
                        // several consecutive weak ones - see AcquireSyncAsync for why
                        // (a single frame's raw correlation peak is too noisy to trust alone).
                        if (confidence >= SyncConfidenceThreshold)
                            _confidentStreak = Math.Min(_confidentStreak + 1, RequiredConfidentStreak);
                        else
                            _confidentStreak = Math.Max(_confidentStreak - 1, 0);
                        SyncLocked = _confidentStreak >= RequiredConfidentStreak;

                        // Safety net for the live path only (README "Aggiornamento 17"): the
                        // deterministic frame-period tracking above assumes the dongle keeps
                        // streaming continuously - if confidence collapses for many frames in a row
                        // (a real dropout, a retune, the device being unplugged), fall back to a
                        // fresh blind null search rather than keep blindly skipping TF-sized chunks
                        // of a stream that may no longer be frame-aligned at all.
                        _lowConfidenceStreak = confidence < SyncConfidenceThreshold ? _lowConfidenceStreak + 1 : 0;
                        // The confidence figure alone must not throw a lock away: on many receivers/antennas it sits just under the threshold while the FIC
                        // decodes every single FIB. Re-anchoring costs the rest of the current frame (4 CIFs), and a lost CIF ruins the next 16 of the time
                        // deinterleaver: audio holes every ~2 s on a perfectly good signal. So a long run of low confidence only forces a new search when the
                        // FIC has also stopped delivering.
                        if (_lowConfidenceStreak > 20 && framesSinceLastLiveFibOk >= 6)
                        {
                            needsBlindNullSearch = true;
                            _lowConfidenceStreak = 0;
                            _resyncs++; mscResynced = true;
                            // Same fix as the FIC-stall resync below (round 28): without clearing
                            // _lastCoarseShiftBins here too, AcquireSyncAsync's hysteresis can snap
                            // the fresh acquisition straight back to the same stale coarse-shift lock.
                            _lastCoarseShiftBins = _searchCenterBins;
                            ResetSyncAccumulator();
                        }

                        // coarseShiftBins (an integer number of whole 1kHz carrier spacings) now
                        // comes straight from AcquireSyncAsync, which finds it BEFORE the PRS
                        // matched-filter timing search and uses it to correct that search too - see
                        // the big comment on AcquireSyncAsync ("Aggiornamento 15") for why computing
                        // it only afterward, as this used to do, was the actual root cause first
                        // suspected for the long-standing decode stalemate (a real, kept fix, but
                        // not the full story - see AcquireSyncAsync's caller in DecodeFileAsync for
                        // "Aggiornamento 16", the time-domain NCO correction applied below).
                        LastFrequencyOffsetHz = freqOffsetHz + coarseShiftBins * 1000.0;
                        // ROUND 39: stopped calling UpdatePpmCorrection here. Live sessions were
                        // found to have freqOffsetHz swinging across the ENTIRE +-500Hz measurable
                        // range frame to frame (e.g. 391->-495Hz in a single frame, a real live
                        // 12C session) - this project's own confirmed-good captures (file decode,
                        // ppm FIXED the whole session) never show this, so it's specific to the
                        // live hardware-retuning loop. Root cause: each correction step here was up
                        // to maxStepPpm(3) * CenterFrequencyHz/1e6 =~582Hz at 194-229MHz - LARGER
                        // than the entire +-500Hz range the fine CFO estimate can measure without
                        // wrapping, so a single correction could push the NEXT measurement straight
                        // past the wrap boundary, feeding back into another bad correction. Verified
                        // live: with this call removed (seed-only ppm, applied once at connect),
                        // 12C went from a permanently-growing fibsFailed to a clean fibsOk=3168/
                        // fibsFailed=0 sustained over a full live session, including while actively
                        // streaming audio (previously live listening never started at all). The
                        // seeded value (SeedPpmCorrection, e.g. 77 - see round 32) already gets the
                        // hardware close enough that further live correction isn't worth this risk;
                        // UpdatePpmCorrection is kept (unused for now) in case a future, properly
                        // rate-limited/small-step version is worth revisiting.

                        var totalFreqHz = coarseShiftBins * 1000.0 + freqOffsetHz;
                        ApplyNco(prsWindow, totalFreqHz, 0);
                        var prevFft = Fft2048(prsWindow);

                        if (_tiiNull is { } nullSymbol)
                        {
                            _tiiNull = null;
                            if (SyncLocked)
                            {
                                ApplyNco(nullSymbol, totalFreqHz, 0);
                                _tii.Add(Fft2048(nullSymbol));
                                // a fresh list every ~10 s; the sum then restarts so that a change of reception shows
                                if (_tii.Frames % 25 == 0) Transmitters = _tii.Detect();
                                if (_tii.Frames >= 100) _tii.Reset();
                            }
                        }

                        var rawSoft = new double[9216];
                        var diffCarriers = new int[4608];
                        // Rotation-invariant "fold" statistic on the live differential product
                        // (README "Aggiornamento 17"): kept as a permanent per-frame diagnostic -
                        // it's what revealed that AcquireSyncAsync's coarse-shift search
                        // occasionally locks onto a false, higher-scoring PRS comb alias (the
                        // reference table's inherent period-16 ambiguity) instead of the true
                        // shift, collapsing this value to the noise floor even while the reported
                        // sync confidence looks fine or even higher than usual.
                        var foldPhasor = Complex.Zero;
                        var foldCount = 0;
                        for (var l = 2; l <= 4; l++)
                        {
                            var symbol = await reader.ReadAsync(SymbolSamples, token);
                            var tu = new Complex[FftSize];
                            Array.Copy(symbol, GuardSamples, tu, 0, FftSize);
                            var sampleOffset = FftSize + (l - 2) * SymbolSamples + GuardSamples;
                            ApplyNco(tu, totalFreqHz, sampleOffset);
                            var fft = Fft2048(tu);

                            var blockOffset = (l - 2) * 3072;
                            var carrierBase = (l - 2) * 1536;
                            foreach (var (carrier, n) in DabFrequencyInterleaver.CarrierToIndex)
                            {
                                var bin = carrier > 0 ? carrier : FftSize + carrier;
                                var diff = fft[bin] * Complex.Conjugate(prevFft[bin]);
                                rawSoft[blockOffset + n] = diff.Real;
                                rawSoft[blockOffset + 1536 + n] = diff.Imaginary;
                                diffCarriers[carrierBase + n] = carrier;
                            }

                            prevFft = fft;
                        }
                        // SAMPLE CLOCK ERROR (2026-12-14). A dongle whose clock is off by p ppm moves the signal by p * 2552e-6 samples from one symbol to
                        // the next: the differential product of carrier k then turns by slope * k. At 100 ppm that is 34 degrees on the outer carriers
                        // of a DQPSK signal, and nothing was received at all even with a strong signal. The slope is read from the data itself: the fourth
                        // power removes the modulation, and the phase between carriers 64 apart, averaged over the frames, is 4 * 64 * slope.
                        const int slopeSpan = 64;
                        var fourth = new Complex[FftSize];
                        var slopeSum = Complex.Zero;
                        for (var block = 0; block < 3; block++)
                        {
                            Array.Clear(fourth);
                            for (var n = 0; n < 1536; n++)
                            {
                                var d = new Complex(rawSoft[block * 3072 + n], rawSoft[block * 3072 + 1536 + n]);
                                var m = d.Magnitude;
                                if (m <= 1e-9) continue;
                                var u = d / m; u *= u; u *= u;
                                fourth[diffCarriers[block * 1536 + n] + FftSize / 2] = u;
                            }
                            for (var k = 0; k + slopeSpan < FftSize; k++) slopeSum += fourth[k + slopeSpan] * Complex.Conjugate(fourth[k]);
                        }
                        _slopePhasor = 0.9 * _slopePhasor + slopeSum;
                        // a slope is only believed when the phasors agree; noise alone stays far below this
                        var slope = _slopePhasor.Magnitude > 600 ? // four times what noise alone adds up to
                            _slopePhasor.Phase / (4 * slopeSpan) : 0;
                        var turn = new Complex[FftSize]; // indexed by FFT bin
                        foreach (var (carrier, _) in DabFrequencyInterleaver.CarrierToIndex)
                            turn[carrier > 0 ? carrier : FftSize + carrier] = Complex.FromPolarCoordinates(1, -slope * carrier);
                        for (var block = 0; block < 3; block++)
                        {
                            var blockOffset = block * 3072;
                            for (var n = 0; n < 1536; n++)
                            {
                                var carrier = diffCarriers[block * 1536 + n];
                                var c = new Complex(rawSoft[blockOffset + n], rawSoft[blockOffset + 1536 + n]) * turn[carrier > 0 ? carrier : FftSize + carrier];
                                rawSoft[blockOffset + n] = c.Real;
                                rawSoft[blockOffset + 1536 + n] = c.Imaginary;
                                if (c.Magnitude > 1e-9)
                                {
                                    var ang = 4 * c.Phase;
                                    foldPhasor += new Complex(Math.Cos(ang), Math.Sin(ang));
                                    foldCount++;
                                }
                            }
                        }
                        var foldConcentration = foldCount > 0 ? foldPhasor.Magnitude / foldCount : 0.0;

                        // The fourth power of a clean DQPSK difference always points the same way; how much it scatters gives the phase noise
                        // (exp(-8 sigma^2)), and the difference of two symbols has a phase variance of one over the signal to noise ratio.
                        _snrDb = foldConcentration is > 0.02 and < 0.9999 ? 10 * Math.Log10(8 / -Math.Log(foldConcentration)) : null;
                        if (_pictureFrames++ % 5 == 0)
                        {
                            var points = new float[2 * 384];
                            var mean = 1e-12;
                            for (var i = 0; i < 384; i++)
                                mean += Math.Sqrt(rawSoft[4 * i] * rawSoft[4 * i] + rawSoft[1536 + 4 * i] * rawSoft[1536 + 4 * i]) / 384;
                            for (var i = 0; i < 384; i++) { points[2 * i] = (float)(rawSoft[4 * i] / mean); points[2 * i + 1] = (float)(rawSoft[1536 + 4 * i] / mean); }
                            _constellation = points;
                        }

                        // ROUND 38: removed the per-frame self-estimated constant-rotation
                        // correction that used to sit here (see DecodeFileAsync for the full
                        // story/measurements) - it was actively harmful on weaker signals, and
                        // dab-cmdline's own decoder applies no equivalent step at all.
                        lock (_fic) _fic.ProcessFrame(QuantizeSoftBits(rawSoft)); // the service list is read from other threads under the same lock
                        FramesDecoded++;
                        tFic = iterWatch.ElapsedMilliseconds;

                        if (_fic.FibsOk > lastLiveFibsOk)
                        {
                            lastLiveFibsOk = _fic.FibsOk; framesSinceLastLiveFibOk = 0; goodRunFrames++;
                        }
                        else
                        {
                            if (framesSinceLastLiveFibOk == 0) lockedBeforeStall = goodRunFrames;
                            framesSinceLastLiveFibOk++;
                            goodRunFrames = 0;
                        }
                        // the FIC delivering every frame IS the proof of lock: do not show "acquiring" because the correlation figure sits a little under its threshold
                        if (goodRunFrames >= 3) SyncLocked = true;
                        if (goodRunFrames >= 3) _decodingShift = _lastCoarseShiftBins;
                        _heldShift = framesSinceLastLiveFibOk < 10 ? _decodingShift : null;

                        // Per-frame diagnostic on the live path, matching what DecodeFileAsync
                        // already prints for file-based debugging - previously only the one-time
                        // startup self-test was visible in the console for a live session, giving
                        // no way to see what the sync/decode pipeline is actually doing against a
                        // real live signal (vs. the static reference file this was tuned against).
                        shiftProbe.OnFrame(foldConcentration, _fic.FibsOk, "DAB live");
                        // one line when the lock changes and one every ~10 s: one per frame filled the log
                        if (SyncLocked != _loggedLock || FramesDecoded % 100 == 0)
                        {
                            _loggedLock = SyncLocked;
                            Console.WriteLine($"[DAB live] frame {FramesDecoded}: syncLocked={SyncLocked}, coarseShiftBins={coarseShiftBins}, freqOffsetHz={freqOffsetHz:F1}, confidence={confidence:F2}, fold={foldConcentration:F3}, lag={_lastBestLag}, pos={reader.TotalConsumed}, backlogMs={reader.BacklogSamples / 2048.0:F0}, recvDev={reader.TotalReceived - reader.ReceiveClock.Elapsed.TotalSeconds * 2_048_000.0:F0}, fibsOk={_fic.FibsOk}, fibsFailed={_fic.FibsFailed}, ensemble='{_fic.Ensemble.Label}'");
                        }

                        const int frameSamples = 196_608; // TF, Mode I
                        var alreadyConsumedThisCycle = prsConsumedSamples + 3 * SymbolSamples;

                        // Live MSC/audio decode (README "Aggiornamento 25"): only reads the 72
                        // remaining MSC OFDM symbols (L5..L76) when a listen target is actually
                        // selected - skipping them (as always) otherwise keeps this loop's CPU cost
                        // identical to before for the common "just watching the station list" case.
                        if (_listenTargetSId != null)
                        {
                            var createWatch = System.Diagnostics.Stopwatch.StartNew();
                            // a reconfiguration of the multiplex can move or resize the sub-channel: the decoder is then made again
                            (int, int, int, int)? layout = null;
                            lock (_fic)
                                if (_fic.Services.TryGetValue(_listenTargetSId.Value, out var target) && target.PrimarySubChannelId is int targetSub
                                    && _fic.SubChannels.TryGetValue(targetSub, out var now) && now.InUse)
                                    layout = (now.StartAddrCu, now.LengthCu, now.ProtLevel, now.BitRateKbps);
                            if (_liveMscDecoder != null && layout != null && _decoderLayout != null && layout != _decoderLayout) { _liveMscDecoder = null; mscResynced = true; }
                            if (_liveMscDecoder == null) _decoderLayout = layout;
                            _liveMscDecoder ??= TryCreateLiveMscDecoder(_listenTargetSId.Value);
                            if (createWatch.ElapsedMilliseconds > 100) Console.WriteLine($"[DAB timing] creating the live MSC decoder took {createWatch.ElapsedMilliseconds} ms");

                            var mscWatch = System.Diagnostics.Stopwatch.StartNew();
                            var decoderNow = _liveMscDecoder;
                            var generationNow = _listenGeneration;
                            // a work item with its own four buffers when there is a decoder to feed (taken back by the worker thread when done);
                            // otherwise the symbols are still read and demodulated into a scratch set, to keep the frame position
                            MscWork? work = null;
                            if (decoderNow != null) work = await mscFree.Reader.ReadAsync(token);
                            var mscRaw = work?.Raw ?? (_mscRawBuffers ??= new[] { new double[55296], new double[55296], new double[55296], new double[55296] });

                            var bufPrev = _mscPrev ??= new Complex[FftSize];
                            var bufCur = _mscCur ??= new Complex[FftSize];
                            Array.Copy(prevFft, bufPrev, FftSize);
                            var carriers = LiveCarrierTable;
                            for (var l = 5; l <= SymbolsPerFrame; l++)
                            {
                                await reader.ReadSymbolIntoAsync(bufCur, GuardSamples, SymbolSamples, token);
                                var sampleOffset = FftSize + (l - 2) * SymbolSamples + GuardSamples;
                                ApplyNco(bufCur, totalFreqHz, sampleOffset);
                                Fft.Forward(bufCur);

                                var mscSymbolIndex = l - 5; // 0..71
                                var cifIndex = mscSymbolIndex / 18;
                                var blockOffset = (mscSymbolIndex % 18) * 3072;
                                var targetArray = mscRaw[cifIndex];

                                // differential product of this symbol with the previous one (c * conj(p)), turned back by the sample clock slope
                                for (var i = 0; i < carriers.Length; i++)
                                {
                                    var (bin, n) = carriers[i];
                                    var c = bufCur[bin]; var pv = bufPrev[bin];
                                    var re = c.Real * pv.Real + c.Imaginary * pv.Imaginary;
                                    var im = c.Imaginary * pv.Real - c.Real * pv.Imaginary;
                                    var w = turn[bin];
                                    targetArray[blockOffset + n] = re * w.Real - im * w.Imaginary;
                                    targetArray[blockOffset + 1536 + n] = re * w.Imaginary + im * w.Real;
                                }

                                (bufPrev, bufCur) = (bufCur, bufPrev);
                            }
                            _mscPrev = bufPrev; _mscCur = bufCur;

                            var mscSymbolsMs = mscWatch.Elapsed.TotalMilliseconds;
                            tMscSym = iterWatch.ElapsedMilliseconds;
                            mscWatch.Restart();
                            if (work != null)
                            {
                                work.Decoder = decoderNow!; work.Pad = _padHandler; work.Generation = generationNow;
                                if (_dataDecoder == null) CreateDataDecoder();
                                work.DataDecoder = _dataDecoder; work.Carousel = _carousel;
                                work.SamplePosition = reader.TotalConsumed; work.AfterGap = mscResynced; mscResynced = false;
                                mscWork.Writer.TryWrite(work);
                            }

                            alreadyConsumedThisCycle = prsConsumedSamples + (SymbolsPerFrame - 1) * SymbolSamples;
                            tCif = iterWatch.ElapsedMilliseconds;
                            if (Environment.GetEnvironmentVariable("SDRCREW_RTL_DIAG") == "1" && ++_mscDiagFrames % 5 == 0)
                                Console.WriteLine($"[DAB timing] frame {FramesDecoded}: MSC symbols (read+NCO+FFT) {mscSymbolsMs:F0} ms, hand-over {mscWatch.Elapsed.TotalMilliseconds:F0} ms, backlog {reader.BacklogSamples / 2_048_000.0 * 1000:F0} ms");
                        }

                        // Deterministic frame-period skip, not a blind re-search - see the comment
                        // at the top of this loop ("Aggiornamento 17").
                        // TIMING TRACKING (round 42): the dongle's sample clock is never exactly nominal (and drifts as it
                        // warms up), so the PRS creeps through the lag search window by ~0.1 sample per frame. Measured live: lag
                        // 219 -> 156 over two minutes, ending in a lock that loses the MSC first (fold 0.29 -> 0.15, audio
                        // gone for 10-20 s while the stronger FIC still decodes). Nothing fed the lag back, so it only ever
                        // ended at the window edge. Nudge the skip so the PRS stays near the centre of the window.
                        // A large clock error moves it faster than that nudge can follow (20 samples a frame at 100 ppm), so the drift already known from the
                        // carrier slope is applied first and the nudge only takes care of what is left.
                        var clockDrift = -slope * FftSize / (2 * Math.PI) / SymbolSamples * frameSamples;
                        var lagTrim = (int)Math.Round(clockDrift) + Math.Clamp((int)Math.Round(0.25 * (_lastBestLag - LagSearchCenter)), -10, 10);
                        var nullAhead = await reader.PeekAsync(TiiNullOffset + FftSize, token);
                        _tiiNull = nullAhead.AsSpan(TiiNullOffset, FftSize).ToArray();
                        await reader.SkipAsync(frameSamples - alreadyConsumedThisCycle + lagTrim, token);

                        // CATCH-UP (last resort): when the decoder falls far behind real time (a very slow PC, another program using all the CPU) the pump
                        // keeps queueing 2 M samples a second (32 MB/s as Complex): memory grew without limit (5 GB in a quarter of an hour) and the audio
                        // lagged more and more. Being a few seconds late is harmless for radio and costs nothing, but every frame dropped here ruins the
                        // audio of the next ~1.5 s (a lost CIF contaminates the 16 the time deinterleaver spans), so only act when the delay is really
                        // large, and then go back to a little over half a second of delay in one go. A whole number of frames keeps the frame alignment.
                        const int catchUpAboveFrames = 30, catchUpKeepFrames = 6;
                        if (reader.BacklogSamples > catchUpAboveFrames * frameSamples && Environment.GetEnvironmentVariable("SDRCREW_DAB_NOCATCHUP") != "1")
                        {
                            var drop = (reader.BacklogSamples - catchUpKeepFrames * frameSamples) / frameSamples * frameSamples;
                            await reader.SkipAsync(drop, token);
                            _catchUps++; mscResynced = true;
                            if (_catchUps <= 3 || _catchUps % 20 == 0) Console.WriteLine($"[DAB live] decoder far behind real time: dropped {drop / frameSamples} frames ({_catchUps} times) - the PC is too slow or busy");
                        }
                        if (Environment.GetEnvironmentVariable("DAB_PROFILE") == "1")
                        {
                            _profN++; _profAcq += tAcq; _profFic += tFic - tAcq; _profMsc += _listenTargetSId != null ? tMscSym - tFic : 0; _profCif += _listenTargetSId != null ? tCif - tMscSym : 0; _profTot += iterWatch.ElapsedMilliseconds;
                            if (_profN % 50 == 0) { Console.WriteLine($"[DAB profile] last 50 frames, average ms per frame: acquire {_profAcq / 50.0:F1}, FIC {_profFic / 50.0:F1}, MSC symbols {_profMsc / 50.0:F1}, CIF+AAC (own thread, parallel) {System.Threading.Interlocked.Exchange(ref _profWorkerMs, 0) / 50.0:F1}, wait for it {_profCif / 50.0:F1}, total {_profTot / 50.0:F1} (budget 96)"); _profAcq = _profFic = _profMsc = _profCif = _profTot = 0; }
                        }
                        if (iterWatch.ElapsedMilliseconds > 400 && Environment.GetEnvironmentVariable("SDRCREW_RTL_DIAG") == "1")
                            Console.WriteLine($"[DAB timing] SLOW frame {FramesDecoded}: {iterWatch.ElapsedMilliseconds} ms total (acquire {tAcq}, FIC done at {tFic}, MSC symbols done at {tMscSym}, CIFs done at {tCif}), GC pause during it {GC.GetTotalPauseDuration().TotalMilliseconds - gcPauseBefore:F0} ms, backlog {reader.BacklogSamples / 2048.0:F0} ms");

                        // RESYNC-ON-STALL (README round 22): complements the low-confidence resync
                        // above - a real DAB comb-ambiguity alias (round 15) can show fine matched-
                        // filter confidence and even decent fold while still landing on the WRONG
                        // one of several period-128-sample candidates, so confidence alone can't
                        // always catch a bad-but-stable lock. Real FIC progress (fibsOk increasing)
                        // is the only ground truth that can't be fooled this way - if it stalls for
                        // too long despite confidence looking fine, force a fresh acquisition too.
                        // FAST RECOVERY (round 42): a solid lock (5+ frames in a row with FIC progress) that suddenly
                        // stops decoding almost always means the sample stream skipped - a dropped USB block shifts every
                        // following frame boundary by a few hundred samples, which the fixed-step tracking can never
                        // repair. Re-anchor after 3 dead frames (~0.3 s) instead of waiting 30 (~3 s + reacquisition).
                        // A weak channel rarely builds a 5-frame run, so it keeps the patient 30-frame behaviour.
                        // (two dead frames are enough when the constellation is gone too: that is lost samples, not a weak signal)
                        var lostSolidLock = (framesSinceLastLiveFibOk >= 3 || (framesSinceLastLiveFibOk >= 2 && foldConcentration < 0.1)) && lockedBeforeStall >= 5 && Environment.GetEnvironmentVariable("SDRCREW_DAB_NOFASTRESYNC") != "1";
                        if (framesSinceLastLiveFibOk >= 30 || lostSolidLock)
                        {
                            Console.WriteLine($"[DAB live] {framesSinceLastLiveFibOk} frames without FIC progress{(lostSolidLock ? " after a solid lock (stream skipped?)" : "")} - forcing full resync");
                            lockedBeforeStall = 0;
                            needsBlindNullSearch = true;
                            framesSinceLastLiveFibOk = 0;
                            // REAL BUG FOUND LIVE (round 28): this resync-on-stall path forces a
                            // fresh WaitForNullSymbolPreciseAsync (a genuinely new timing anchor,
                            // confirmed by dipStart varying every time in the logs) but was never
                            // clearing _lastCoarseShiftBins - a plain class field read by
                            // AcquireSyncAsync's coarse-shift hysteresis (bestShift only overrides
                            // _lastCoarseShiftBins if the new candidate's peak beats the old one by
                            // 3x). On a weak/marginal live signal, observed coarseShiftBins get
                            // stuck at one fixed wrong value (e.g. 94) through dozens of consecutive
                            // forced resyncs - each one genuinely re-anchored in time, then
                            // immediately snapped back to the SAME comb-ambiguity alias by the
                            // hysteresis, since nothing ever beat it by the required 3x margin. This
                            // silently defeated the entire purpose of resync-on-stall (README round
                            // 22) for exactly the failure mode it was built to escape. Also reset
                            // ResetSyncAccumulator() so the confidence/CFO EMAs don't carry over
                            // stale values from the abandoned lock either.
                            // try the shift that was decoding first; after 30 dead frames it is given up and the whole range is searched again
                            _lastCoarseShiftBins = lostSolidLock ? _decodingShift ?? _searchCenterBins : _searchCenterBins;
                            _heldShift = null; mscResynced = true; _resyncs++;
                            ResetSyncAccumulator();
                        }

                        Publish();
                    }
                }
                catch (OperationCanceledException) { }
                catch (IOException ex)
                {
                    // Used to be silently swallowed, making an rtl_tcp crash indistinguishable
                    // from "just never synced" - a real, reproducible rtl_tcp.exe access
                    // violation (0xc0000005 in ntdll.dll, confirmed via Windows Event Log,
                    // Application Error) was found on this system during a side-by-side test
                    // with another DAB app sharing the same rtl_tcp.exe binary. If that or
                    // anything else is killing the stream mid-session here too, this is what
                    // would prove it - logged loudly instead of silently, covers
                    // EndOfStreamException too (device unplugged / rtl_tcp exited).
                    var exited = !RtlTcpHub.Instance.IsAlive(DeviceIndex);
                    Console.Error.WriteLine($"[DAB] stream ended unexpectedly: {ex.GetType().Name}: {ex.Message} (rtl_tcp exited={exited})");
                }
                catch (ObjectDisposedException) { /* Stop() closed the socket under us */ }
                finally
                {
                    _mscWork?.Writer.TryComplete();
                    if (ReferenceEquals(_client, client)) _running = false;
                }
            }
        }

        // Fine timing sync via matched filter against the Phase Reference Symbol's known,
        // standard-defined pattern (clause 14.3.2, see DabPhaseReference) - matches Qt-DAB's own
        // correlator.cpp structure: FFT the received symbol, multiply bin-by-bin by the conjugate
        // of the PRS's own frequency-domain pattern, IFFT back to get a time-domain correlation
        // function, then search it for a peak. This replaced an earlier from-scratch time-domain
        // sliding correlation that searched a wide, blind +-3000 sample margin; mathematically the
        // two are the same cross-correlation (confirmed via Fft.Forward's own proven correctness),
        // but the SEARCH RANGE differs: Qt-DAB searches only +-T_g/2 (252 samples) around the
        // nominal guard-interval position, trusting the null-symbol framing to be roughly right.
        // A search as wide as +-3000 is far more likely to lock onto a spurious peak when the
        // underlying correlation is weak - a real receiver's narrower, more trusting search simply
        // never considers those distant false peaks. This change measurably improved
        // coarse-frequency tracking stability (see README "Aggiornamento 11") but did not, on its
        // own, close the remaining FIC decode gap.
        //
        // MULTI-FRAME ACCUMULATION (README "Aggiornamento 13"/14): building and instrumenting an
        // independent, real decoder (dab-cmdline, same DSP lineage as Qt-DAB/welle.io) against the
        // same welle.io-validated capture this project has used throughout proved the bug was
        // never in this codebase - that library's OWN single-shot version of this exact correlator
        // shows the identical symptom on the identical file: a peak/background ratio that
        // oscillates ~1.4-4.1 and a peak POSITION that jumps by dozens of samples frame to frame.
        // Low-pass-filtering (EMA) the correlation magnitude profile across frames made the
        // confidence metric itself far more stable, but round 14 found that alone doesn't close
        // the FIC gap. Round 15 keeps a simpler version of that same idea (_confidenceEma below,
        // smoothing just the scalar peak/background ratio rather than the whole profile) layered
        // on top of the frequency fix.
        //
        // JOINT COARSE-FREQUENCY + FINE-TIMING ACQUISITION (README "Aggiornamento 15" - the actual
        // fix): re-deriving this from first principles found the real structural bug. This dongle's
        // crystal error was independently measured at 72.64ppm by qirx - at Band III (~227MHz) that
        // is ~16.5kHz of carrier frequency offset, i.e. 16+ whole carrier spacings (1kHz each). The
        // matched-filter correlation above compares FFT bin i of the received symbol against bin i
        // of the KNOWN, CFO-FREE reference pattern - but with 16+ bins of uncorrected offset,
        // carrier c's real energy shows up at bin (c + coarseShiftBins), not bin c, so EVERY per-bin
        // product in the old code was comparing unrelated carriers. That does not smear the
        // correlation peak, it destroys it almost entirely, at every candidate timing lag
        // simultaneously - exactly the "always marginal, never a strong peak, threshold flickers
        // regardless of which lag is tried" symptom chased across the whole investigation. The
        // coarse integer-bin shift (FindCoarseFrequencyOffsetBins, added back in round 2) already
        // existed and was already being applied correctly to the DIFFERENTIAL FIC demod downstream
        // (both symbols in a difference shift by the same amount, so it cancels there regardless of
        // ordering) - but it was only ever computed AFTER this timing search, from the
        // already-extracted PRS symbol, never fed INTO this absolute (non-differential) match.
        //
        // First attempt at fixing this estimated the coarse shift from a single "nominal" window at
        // the null-detector's own guess position, BEFORE the fine timing search - but that position
        // can itself be off by up to a symbol's worth of samples (the null-power-dip detector has no
        // memory and only ~128-sample block granularity), which turned out to make that lone
        // frequency estimate MORE erratic, not less (measured live: coarseShiftBins started swinging
        // wildly across the whole +-100 search range instead of the milder jitter seen before this
        // attempt). The actual fix has to search frequency and timing JOINTLY: for every candidate
        // integer-kHz shift in +-100kHz, build the correlation function against that shift's own
        // frequency-shifted reference pattern (GetShiftedReference) and find its own best timing
        // lag/peak within the usual +-252-sample range, then keep whichever (shift, lag) PAIR gives
        // the single strongest peak over the whole received window - not the best guess from an
        // unreliable single position. This reuses the received window's own FFT (computed once) for
        // every candidate shift, since only the reference multiply + IFFT differ per shift; at
        // ~201 candidates x one 2048-point IFFT each, this is cheap enough to run every single
        // frame (well under real time at the ~10 frames/sec this produces).
        private async Task<(Complex[] usefulPart, double freqOffsetHz, int coarseShiftBins, double confidence, int prsConsumedSamples)> AcquireSyncAsync(DabSampleReader reader, CancellationToken token)
        {
            // ROUND 35 - three fix attempts tried and REVERTED tonight (see memory/README for full
            // narrative, kept out of this file to avoid re-accumulating stale in-code theories):
            // (1) narrowing the search window around GuardSamples - made fold go to 0, exposed that
            // the "good" lag is nowhere near GuardSamples at all; (2) recentering on a lag found via
            // a --dab-test-lag sweep - picked a stable lag but live fold still went to ~0 with wild
            // CFO; (3) bypassing fine CFO correction - ruled out CFO as the cause, fold stayed ~0
            // regardless. Root cause finally identified as a METHODOLOGY bug, not a code bug: the
            // --dab-test-lag/ScanWideAcquireSyncAsync sweep tools anchor via WaitForNullSymbolAsync
            // (coarse, ~128-sample block precision), while this method's real callers anchor via
            // WaitForNullSymbolPreciseAsync (sample-exact) - two DIFFERENT null-symbol detectors
            // with different precision, so "lag" values measured by the sweep tools do not translate
            // directly onto this method's own real, precise-anchored window[0]. Left open for a
            // future session with the sweep redone against the PRECISE anchor this method actually
            // uses (e.g. a wide-lag-vs-real-fold sweep added directly at a target frame inside
            // DecodeFileAsync's own loop, not via the separate coarse-anchored diagnostic tools).
            const int searchHalfRange = 252; // Qt-DAB's SEARCH_OFFSET = T_g / 2
            // leadIn keeps room BEFORE the correlation window: the best lag can come back as low
            // as GuardSamples-searchHalfRange, which needs guardStart = leadIn+bestLag-GuardSamples
            // to stay >= 0 for the CFO calculation below - without this, a lag below GuardSamples
            // makes guardStart negative and indexes off the front of the buffer (found live: threw
            // IndexOutOfRangeException on the very first frame).
            const int leadIn = searchHalfRange;
            const int maxLag = GuardSamples + searchHalfRange; // 756
            var window = await reader.PeekAsync(leadIn + FftSize + maxLag, token);

            var rawFft = new Complex[FftSize];
            Array.Copy(window, leadIn, rawFft, 0, FftSize);
            Fft.Forward(rawFft); // the window's own spectrum, computed once and reused per candidate shift below

            const int maxShift = 100; // matches FindCoarseFrequencyOffsetBins's own +-100kHz margin
            // The search window is +-100 bins around where the signal is EXPECTED: 0 when tuned on the channel, or the deliberate
            // tuning offset (TuneOffsetHz) when the dongle is tuned away from a strong neighbour.
            var center = _searchCenterBins;
            var bestShift = center;
            var bestLag = GuardSamples;
            var bestPeak = -1.0;
            var bestBackground = 0.0;
            // Per-shift best (lag, peak) - kept for every candidate, not just the global winner,
            // so the coherence re-ranking below (round 33) can consider more than one shift.
            var perShiftBest = new (int lag, double peak)[2 * maxShift + 1];

            // Once locked, the integer-kHz frequency offset cannot move by more than a bin or so in a couple of seconds (1 ppm is 0.2 bin at 227 MHz), so
            // trying all 201 candidate shifts every frame (a 2048-point FFT each: about 30 ms of the 96 ms the frame has) is wasted work: look only at the
            // neighbourhood of the shift in use (and at the expected one), and do the full search again on a loss of lock and every 25 frames.
            var narrowSearch = _confidentStreak >= RequiredConfidentStreak && _framesSinceFullShiftSearch < 25
                && Environment.GetEnvironmentVariable("DAB_FULL_SHIFT_SEARCH") != "1";
            if (narrowSearch) _framesSinceFullShiftSearch++; else _framesSinceFullShiftSearch = 0;
            var shiftLo = narrowSearch ? Math.Max(center - maxShift, _lastCoarseShiftBins - 3) : center - maxShift;
            var shiftHi = narrowSearch ? Math.Min(center + maxShift, _lastCoarseShiftBins + 3) : center + maxShift;
            for (var shift = center - maxShift; shift <= center + maxShift; shift++)
            {
                if (narrowSearch && shift != center && (shift < shiftLo || shift > shiftHi)) continue;
                var shiftedRef = GetShiftedReference(shift);
                var v = (Complex[])rawFft.Clone();
                for (var i = 0; i < FftSize; i++)
                    v[i] *= Complex.Conjugate(shiftedRef[i]);
                // IFFT via the conjugate trick: IFFT(X) = conj(FFT(conj(X))) / N.
                for (var i = 0; i < FftSize; i++) v[i] = Complex.Conjugate(v[i]);
                Fft.Forward(v);
                for (var i = 0; i < FftSize; i++) v[i] = Complex.Conjugate(v[i]) / FftSize;
                // v[lag] now measures how well window[leadIn+lag .. leadIn+lag+FftSize) matches the
                // ideal PRS under this candidate frequency shift (lag relative to the window start).

                var shiftBestLag = GuardSamples;
                var shiftBestPeak = -1.0;
                for (var lag = GuardSamples - searchHalfRange; lag <= GuardSamples + searchHalfRange; lag++)
                {
                    var mag = v[lag].Magnitude;
                    if (mag > shiftBestPeak) { shiftBestPeak = mag; shiftBestLag = lag; }
                    if (mag > bestPeak)
                    {
                        bestPeak = mag;
                        bestShift = shift;
                        bestLag = lag;
                        var backgroundSum = 0.0;
                        for (var i = 0; i < FftSize / 2; i++) backgroundSum += v[i].Magnitude;
                        bestBackground = backgroundSum / (FftSize / 2.0);
                    }
                }
                perShiftBest[shift - center + maxShift] = (shiftBestLag, shiftBestPeak);
            }

            // SECOND COMB-AMBIGUITY, THIS TIME IN THE COARSE-SHIFT SEARCH (round 33): live testing
            // against a fresh capture on the real 7D (194.064MHz, 77ppm hardware-corrected at
            // capture time) found the raw matched-filter magnitude search above choosing shift=8
            // with a peak 13x STRONGER than shift=0's own peak (11.3 vs 0.9) - yet forcing shift=0
            // took fold from ~0.03 (noise floor, zero services after ~4000 good FIBs) to ~0.3 and
            // real, CRC-passing FIC decodes. An independent reference decoder (dab-cmdline) got
            // fold 0.94-0.95 and the full 20-service list on the IDENTICAL bytes, proving shift=8's
            // dominant peak was a strong-but-wrong sidelobe, not signal. This never surfaced before
            // because every earlier capture in this project had NO hardware ppm pre-correction,
            // needing a genuinely large (16+ bin) coarse shift that legitimately dominated the
            // search - only now that ppm correction is seeded live (round 32) or applied at capture
            // time does the TRUE shift sit near 0.
            //
            // Two more-principled fixes were tried and both FAILED live on this exact capture,
            // choosing candidates worse than the naive "just try 0" baseline:
            //  1. ComputeShiftedCoherence (built in round 15 for exactly this check per its own
            //     doc comment, but never actually wired in until now) - re-ranking the top
            //     magnitude candidates by this picked shift=-4 (fold ~0.08, zero FIBs in 20 frames).
            //  2. The same ComputeCoherence used successfully elsewhere in this file, but evaluated
            //     via a proper time-domain NCO correction per candidate (not bin-reindexing) -
            //     shift=+-4 and +-8 ALL scored ~0.33-0.35, indistinguishable from each other, while
            //     shift=0 scored a consistent ~0.02-0.04 - yet 0 is the one that actually decodes.
            //     This is itself informative: it means the comb-ambiguity here isn't just in raw
            //     correlation magnitude, it fools phase-coherence too, at multiple candidates
            //     spaced 4 bins apart simultaneously - a real open question for a future session
            //     (why do 4 different metrics, sampled at 4-bin spacing, all overstate non-zero
            //     shifts relative to the one that empirically decodes?).
            //
            // Given no available metric in this codebase reliably discriminates the true shift from
            // these comb-ambiguity sidelobes, and 0 is both the physically-expected answer whenever
            // ppm correction is already active (round 32's seeding, or a pre-corrected capture) AND
            // the only candidate that has now, empirically, actually decoded real FIC data on this
            // capture, this is a deliberately NARROW, evidence-first override: prefer shift=0 over
            // the magnitude search's own winner whenever 0 has a non-trivial peak of its own (not
            // literal noise floor) - trusting the physical prior over every correlation-based
            // metric tried, since all of them were shown to be fooled here. This does NOT touch the
            // large-genuine-shift case (round 15's original 16+ bin fix): if shift=0's own peak is
            // negligible, the magnitude search's own winner is kept exactly as before.
            //
            // ROUND 45 (a SECOND, differently-calibrated dongle: 29ppm real crystal error, ~6 bins
            // at Band III - not 77ppm's own coincidental near-zero-after-seeding case): this override
            // was being applied UNCONDITIONALLY, even with no ppm correction seeded at all
            // (_appliedPpmCorrection == 0), silently discarding a genuinely large, correct shift on
            // EVERY channel tried that session and converging the whole engine (plus the ppm
            // calibration math built on top of it) on a small, physically-wrong "correction" instead.
            // The comment above already names the real precondition - "whenever ppm correction is
            // already active" - it just was never wired into the actual condition below. Fixed by
            // gating the override on that: only prefer shift=0 when this session's hardware LO has
            // already had a real, non-zero ppm correction applied (so a near-zero residual coarse
            // shift is the physically expected case and comb-ambiguity sidelobes are the real risk);
            // with no correction applied yet - the exact situation a fresh/blind calibration attempt
            // is in - trust the raw magnitude search's own winner, since finding a genuinely large
            // shift is the whole point of that first pass. Verified live: with this dongle and
            // _appliedPpmCorrection==0, the search's raw winner (previously discarded) matched the
            // ~6-bin shift implied by the real 29ppm value found via QIRX, and re-seeding with that
            // measured value decoded a full ensemble on the very next attempt.
            var zeroShiftPeak = perShiftBest[maxShift].peak; // index maxShift == the expected shift (0 unless tuned off-channel)
            var searchWinnerShift = bestShift; var searchWinnerPeak = bestPeak;
            if (_appliedPpmCorrection != 0 && bestShift != center && zeroShiftPeak > bestPeak / 50.0)
            {
                bestShift = center;
                bestLag = perShiftBest[maxShift].lag;
                bestPeak = zeroShiftPeak;
            }
            if (Environment.GetEnvironmentVariable("DAB_LOG_SHIFT_MARGIN") == "1")
                Console.WriteLine($"[DAB shift-override] chosen shift={bestShift} peak={bestPeak:F1} zeroShiftPeak={zeroShiftPeak:F1} (search winner was shift={searchWinnerShift} peak={searchWinnerPeak:F1}; shift+1 peak={perShiftBest[maxShift + 1].peak:F1}, shift-1 peak={perShiftBest[maxShift - 1].peak:F1})");

            // TEMP diagnostic (round 33): force the coarse shift to a fixed override value via
            // env var, for direct comparison testing against the shift=0 override above.
            var forceShiftEnv = Environment.GetEnvironmentVariable("DAB_FORCE_COARSE_SHIFT");
            if (forceShiftEnv != null && int.TryParse(forceShiftEnv, out var forcedShift))
            {
                bestShift = forcedShift;
                bestLag = perShiftBest[Math.Clamp(forcedShift - center, -maxShift, maxShift) + maxShift].lag;
            }

            // Multi-frame accumulation (README "Aggiornamento 13"/14): a single frame's peak/
            // background ratio is still noisy even after the frequency fix above, so this keeps
            // low-pass-filtering (EMA) that confidence value across consecutive frames rather than
            // trusting one reading alone - see the class-level history for why.
            const double alpha = 0.3; // ~3-frame effective accumulation window
            var confidenceNow = bestBackground > 0 ? bestPeak / bestBackground : 0;
            _confidenceEma = _confidenceEma <= 0 ? confidenceNow : alpha * confidenceNow + (1 - alpha) * _confidenceEma;

            // A shift that is delivering FIBs is proven right; a correlation peak is not (the reference has strong aliases a few carriers away, and jumping
            // to one of them stops the reception until the next resync, or for good). While the FIC decodes, the live loop holds it here.
            if (forceShiftEnv == null && _heldShift is int held)
            {
                bestShift = held;
                _lastCoarseShiftBins = held;
            }

            // Coarse shift hysteresis: stick with the previous frame's shift unless the new one
            // is a clear, strong winner - a real CFO barely moves frame to frame, so treat a
            // single-frame jump as noise unless it's decisively better.
            if (forceShiftEnv == null && bestShift != _lastCoarseShiftBins)
            {
                var prevPeak = 0.0;
                {
                    var prevRef = GetShiftedReference(_lastCoarseShiftBins);
                    var v = (Complex[])rawFft.Clone();
                    for (var i = 0; i < FftSize; i++) v[i] *= Complex.Conjugate(prevRef[i]);
                    for (var i = 0; i < FftSize; i++) v[i] = Complex.Conjugate(v[i]);
                    Fft.Forward(v);
                    for (var i = 0; i < FftSize; i++) v[i] = Complex.Conjugate(v[i]) / FftSize;
                    for (var lag = GuardSamples - searchHalfRange; lag <= GuardSamples + searchHalfRange; lag++)
                        prevPeak = Math.Max(prevPeak, v[lag].Magnitude);
                }
                if (bestPeak <= prevPeak * 3.0) bestShift = _lastCoarseShiftBins;
            }
            _lastCoarseShiftBins = bestShift;
            var coarseShiftBins = bestShift;
            var confidence = _confidenceEma;

            if (_pictureFrames % 5 == 0)
            {
                // channel impulse response: the matched filter output around the expected position of the reference symbol
                var reference = GetShiftedReference(bestShift);
                var h = new Complex[FftSize];
                for (var i = 0; i < FftSize; i++) h[i] = Complex.Conjugate(rawFft[i] * Complex.Conjugate(reference[i]));
                Fft.Forward(h);
                var response = new float[2 * searchHalfRange + 1];
                var top = 1e-12;
                for (var i = 0; i < response.Length; i++) top = Math.Max(top, h[GuardSamples - searchHalfRange + i].Magnitude);
                for (var i = 0; i < response.Length; i++) response[i] = (float)(h[GuardSamples - searchHalfRange + i].Magnitude / top);
                _impulse = response;
            }

            // ROUND 36 - REAL, FINAL FIX, verified via absolute ground truth end to end (a blind
            // matched-filter scan of raw file bytes - BlindAbsolutePrsScanAsync - found ONE
            // unambiguous PRS peak, ratio 47x background, at absolute sample 260245 on the same
            // 7D/77ppm capture used all night; TestAbsolutePositionDecodeAsync confirmed real fold
            // 0.82 there with a +100Hz fine correction, matching what AcquireSyncAsync's own CFO
            // estimator already converges to independently). The actual bug: `tu` is extracted at
            // window[leadIn+bestLag), i.e. the true PRS sits leadIn+bestLag samples after window[0]
            // - so the physically-correct search center is GuardSamples-leadIn (the useful part
            // starts ONE GUARD INTERVAL after window[0], and leadIn samples of that gap are already
            // "used up" getting to window[0]'s own index origin), NOT GuardSamples itself. With
            // leadIn=252 that's 252, not 504 - explaining exactly why the old GuardSamples-centered
            // search (range [252,756]) always found some real correlation (252 sits right at its
            // edge) but consistently preferred a stronger, wrong sidelobe ~111 samples higher
            // (confirmed live at GuardSamples-141=363, fold 0.23) over the true, weaker peak near
            // its own lower boundary. Narrowing and correctly re-centering the search directly fixes
            // this on 7D - but round 36 continued (user: "prova su tutti i canali, senza fretta")
            // cross-validated against a SECOND channel (12C, a genuinely different real ensemble,
            // "MEDIADAB") using the same ground-truth blind-scan method plus dab-cmdline itself as
            // an independent check: dab-cmdline gets fold=0.98 and the full ensemble on 12C, while
            // this project's live test there got stuck at fibsOk=10 forever. The ground-truth
            // absolute PRS position for 12C needs leadIn+bestLag=479 (bestLag=227) - almost
            // identical to 7D's own 478 (bestLag=226) - both landing just BELOW the GuardSamples=504
            // floor the round-36 fix (above) used as a hard minimum for guardStart validity. That
            // floor was never a coincidence of 7D's own signal; it's a small, consistent (~25-26
            // sample) property of THIS project's own null-detector - dipEnd (WaitForNullSymbolPreciseAsync's
            // 0.75*sLevel threshold crossing) lands a little BEFORE the guard interval has fully
            // elapsed relative to where a "clean" detector would, on every channel tested so far.
            // The fix in this round: stop assuming the full GuardSamples-length cyclic prefix is
            // always available before the useful part (it isn't, by exactly this small amount) -
            // clamp the CFO self-correlation to whatever guard-length IS actually available instead
            // of hard-requiring the full GuardSamples, which frees the search to reach the true
            // position on both channels without an artificial floor. Verified directly (via
            // TestAbsolutePositionDecodeAsync, bypassing AcquireSyncAsync entirely) that the true
            // position decodes at fold 0.81-0.82 on 12C once found - not yet dab-cmdline's 0.98, but
            // a dramatic, real improvement over the previous fibsOk=10 plateau.
            //
            // bestLag is recomputed fresh here (rather than reused from the search loop above)
            // because the coarse-shift hysteresis just above can revert coarseShiftBins back to
            // the previous frame's shift, which wouldn't otherwise match whatever shift bestLag
            // was originally found under.
            var finalRef = GetShiftedReference(coarseShiftBins);
            var finalV = (Complex[])rawFft.Clone();
            for (var i = 0; i < FftSize; i++) finalV[i] *= Complex.Conjugate(finalRef[i]);
            for (var i = 0; i < FftSize; i++) finalV[i] = Complex.Conjugate(finalV[i]);
            Fft.Forward(finalV);
            for (var i = 0; i < FftSize; i++) finalV[i] = Complex.Conjugate(finalV[i]) / FftSize;
            // Centered on 230 (splitting the difference between 7D's confirmed-true 226 and 12C's
            // confirmed-true 227), +-100: comfortably covers both real targets, stays clear of the
            // confirmed-bad sidelobe at GuardSamples-141=363 (33+ samples above this window's own
            // ceiling of 330), and stays under the 128-sample comb-ambiguity period.
            const int lagRangeCenter = 230;
            const int lagRangeHalfRange = 100;
            const int lagRangeLow = lagRangeCenter - lagRangeHalfRange; // 130
            const int lagRangeHigh = lagRangeCenter + lagRangeHalfRange; // 330
            var finalBestMag = -1.0;
            for (var lag = lagRangeLow; lag <= lagRangeHigh; lag++)
            {
                if (finalV[lag].Magnitude > finalBestMag) { finalBestMag = finalV[lag].Magnitude; bestLag = lag; }
            }
            _lastBestLag = bestLag;
            if (Environment.GetEnvironmentVariable("DAB_LOG_LAG") == "1")
                Console.WriteLine($"[DAB lag-diag] bestLag={bestLag} (mag={finalBestMag:F1}) delta={bestLag - GuardSamples} windowAbsPos={reader.TotalConsumed} prsAbsPos={reader.TotalConsumed + leadIn + bestLag}");

            // Round 36 continued: leadIn+bestLag can now legitimately be < GuardSamples (see the
            // big comment above - this is a real, ~25-26-sample property of this project's own
            // null-detector, confirmed on two different channels, not a bug in the search above).
            // Clamp the guard-interval self-correlation to whatever length is actually available
            // before window[0] instead of hard-requiring the full GuardSamples - a slightly shorter
            // guard-interval comparison is still a valid (if marginally noisier) CFO estimate, and
            // beats indexing off the front of the buffer.
            var effectiveGuardSamples = Math.Min(GuardSamples, leadIn + bestLag);
            var guardStart = leadIn + bestLag - effectiveGuardSamples;
            var cfoSum = Complex.Zero;
            for (var k = 0; k < effectiveGuardSamples; k++)
                cfoSum += window[guardStart + k] * Complex.Conjugate(window[guardStart + k + FftSize]);

            // The residual (fractional, <1kHz) CFO measured over just one 504-sample guard
            // interval swung by hundreds of Hz frame to frame even after the coarse-shift fix
            // above (measured live: -464Hz to +490Hz across consecutive frames on the same
            // physical signal) - too noisy to explain by genuine crystal drift, this is
            // measurement noise on a short baseline. EMA-smoothed as a unit phasor (not the raw
            // Hz value, which would need explicit wraparound handling near +-500Hz) for the same
            // "accumulate across frames instead of trusting one noisy reading" reason as the
            // timing/confidence accumulation above.
            var cfoUnit = cfoSum.Magnitude > 1e-9 ? cfoSum / cfoSum.Magnitude : Complex.Zero;
            _cfoPhasorEma = _cfoPhasorEma == Complex.Zero ? cfoUnit : alpha * cfoUnit + (1 - alpha) * _cfoPhasorEma;
            var freqOffsetHz = _cfoPhasorEma.Magnitude > 1e-9
                ? -_cfoPhasorEma.Phase / (2 * Math.PI) * SampleRateHz / FftSize
                : 0;

            var tu = new Complex[FftSize];
            Array.Copy(window, leadIn + bestLag, tu, 0, FftSize);
            var prsConsumedSamples = leadIn + bestLag + FftSize;
            reader.Consume(prsConsumedSamples);
            return (tu, freqOffsetHz, coarseShiftBins, confidence, prsConsumedSamples);
        }

        // Reference PRS pattern (frequency domain) circularly shifted by shiftBins carrier
        // positions, so it can be matched bin-for-bin against a received symbol that carries that
        // same uncorrected integer-kHz CFO - see AcquireSyncAsync. Cached per shift value (a small,
        // bounded set - the coarse search only covers +-100 bins) since building it is an O(FftSize)
        // pass and the shift rarely changes frame to frame once converged.
        private readonly Dictionary<int, Complex[]> _shiftedRefCache = new();

        private Complex[] GetShiftedReference(int shiftBins)
        {
            if (_shiftedRefCache.TryGetValue(shiftBins, out var cached)) return cached;
            var src = DabPhaseReference.FrequencyDomain;
            var shifted = new Complex[FftSize];
            for (var i = 0; i < FftSize; i++)
            {
                if (src[i] == Complex.Zero) continue;
                var dest = ((i + shiftBins) % FftSize + FftSize) % FftSize;
                shifted[dest] = src[i];
            }
            _shiftedRefCache[shiftBins] = shifted;
            return shifted;
        }

        // Threshold on the peak/background confidence ratio above, matching dab-cmdline's own
        // THRESHOLD=3 (library/includes/dab-constants.h) for the equivalent single-frame metric -
        // deliberately the same number so the round-13 external measurement (ratios ~1.4-4.1,
        // rarely and never confidently above 3) is directly comparable to what this now measures.
        private const double SyncConfidenceThreshold = 3.0;
        // How many consecutive accumulated-confidence readings above threshold are required before
        // SyncLocked is reported true (and, symmetrically, how many below-threshold readings before
        // it drops back to false) - the actual "require confirmation across multiple frames rather
        // than a single pass" gate, on top of the EMA confidence accumulation itself.
        private const int RequiredConfidentStreak = 3;
        private double _confidenceEma;
        private int _confidentStreak;
        // Live-path resync safety net (README "Aggiornamento 17"): counts consecutive frames
        // with sub-perfect confidence; past this many in a row we stop trusting the deterministic
        // TF-sized skip and force a fresh wide blind null search, since a real dropout can leave
        // the stream no longer frame-aligned at all.
        private int _lowConfidenceStreak;
        private Complex _cfoPhasorEma;
        // Remembered coarse shift from the previous frame, for the hysteresis in AcquireSyncAsync -
        // a real CFO barely moves frame to frame, so a lone candidate has to win decisively (not
        // just narrowly) before it's trusted over what was already working.
        private int _lastCoarseShiftBins;
        private int _framesSinceFullShiftSearch;
        private int _searchCenterBins;
        /// <summary>
        /// Tune the dongle this far from the channel centre (Hz, within about +-100 kHz): a strong neighbouring multiplex then falls
        /// outside the capture and stops hiding a weak one (7C next to 7D). The frequency search looks around the offset, so the
        /// digital correction is automatic. 0 = tuned on the channel.
        /// </summary>
        public int TuneOffsetHz { get; set; }
        /// <summary>Sign of the coarse shift for a tuning offset (+1 / -1), settled by measurement.</summary>
        public static int TuneOffsetSign { get; set; } = 1;
        private int _mscDiagFrames;
        private int _lastBestLag = 230;
        private int? _heldShift;     // live path: the integer carrier shift that is currently decoding, not to be moved while it does
        private int? _decodingShift; // live path: the last shift that decoded, the first one to try again after a resync
        private const int LagSearchCenter = 230; // centre of AcquireSyncAsync's final lag window [130,330]
        private double[][]? _mscRawBuffers;

        // ROUND 42: the integer-carrier part of the frequency offset cannot be told apart from its neighbours by
        // any correlation metric (measured on a live 12C capture: the PRS matched filter scored the true shift +1 at
        // 1.4-1.8 against 2.1 for shift 0 and 5-10 for comb sidelobes at -7/+9). A wrong integer shift is invisible
        // to the fold statistic (0.99!) but every FIB fails, forever: the dongle's crystal drifts by a few ppm as it
        // warms up (1 ppm = 227 Hz at 227 MHz), so the true offset wanders across the +-500 Hz range the guard-
        // interval estimator can measure and lands on the wrong carrier. The only trustworthy judge is the FIC CRC:
        // when the frames are coherent (fold >= 0.8) yet no FIB decodes, try the neighbouring integer shifts one by
        // one until FIBs start passing, and keep the one that works. (Forcing +1 on the failing capture went from
        // fibsOk=0 to 800 with the full 25-service ensemble.)
        private sealed class CoarseShiftProbe
        {
            private static readonly int[] Candidates = { 0, 1, -1, 2, -2 };
            private const int DeadFramesBeforeProbe = 4;
            private const int FramesPerCandidate = 4;
            private const int CooldownFrames = 60;

            public int Bias { get; private set; }
            private int _lastFibsOk = -1, _dead, _trial, _cooldown, _tried, _startBias;
            private bool _probing;

            private int _lastShift = int.MinValue;
            private double _lastFineHz;

            public void Reset() { Bias = 0; _lastShift = int.MinValue; _lastFibsOk = -1; _dead = _trial = _cooldown = _tried = 0; _probing = false; }

            /// <summary>The bias to add to this frame's integer carrier shift. The fine frequency offset is only known within half a carrier
            /// (500 Hz either way): when it runs over one end and comes back from the other while the integer part stays put, the true offset has
            /// moved by a few hertz, not by a thousand, and the integer part has to take the step.</summary>
            public int Follow(int shift, double fineHz)
            {
                if (shift == _lastShift)
                {
                    if (_lastFineHz > 300 && fineHz < -300) Bias = Math.Min(Bias + 1, 3);
                    else if (_lastFineHz < -300 && fineHz > 300) Bias = Math.Max(Bias - 1, -3);
                }
                _lastShift = shift;
                _lastFineHz = fineHz;
                return Bias;
            }

            public void OnFrame(double fold, int fibsOk, string tag)
            {
                var progress = _lastFibsOk >= 0 && fibsOk > _lastFibsOk;
                _lastFibsOk = fibsOk;
                if (_cooldown > 0) _cooldown--;
                if (progress)
                {
                    if (_probing) Console.WriteLine($"[{tag}] integer carrier shift {Bias:+#;-#;0} decodes: keeping it");
                    _probing = false; _dead = 0; _trial = 0;
                    return;
                }
                // The fourth power of noise alone adds up to about 0.015, a weak but decodable signal to 0.3: the old limit of 0.8 meant that on a
                // weak channel the neighbouring shift was never tried and reception, once lost, never came back.
                if (fold < 0.15) return; // not a coherent lock: nothing to judge the shift by
                if (!_probing)
                {
                    if (_cooldown > 0 || ++_dead < DeadFramesBeforeProbe) return;
                    _probing = true; _tried = 0; _startBias = Bias;
                    Next(tag);
                    return;
                }
                if (++_trial >= FramesPerCandidate) Next(tag);
            }

            private void Next(string tag)
            {
                _trial = 0;
                while (_tried < Candidates.Length)
                {
                    var c = Candidates[_tried++];
                    if (c == _startBias) continue; // that is the shift that is not decoding
                    Bias = c;
                    Console.WriteLine($"[{tag}] coherent frames but no FIC decode: trying integer carrier shift {Bias:+#;-#;0}");
                    return;
                }
                Bias = 0; _probing = false; _dead = 0; _cooldown = CooldownFrames;
                Console.WriteLine($"[{tag}] no integer carrier shift decoded: back to 0, retrying in {CooldownFrames} frames");
            }
        }
        // Kept after DecodeFileAsync/DecodeAudioAsync return, so an offline CLI test can list the
        // services/sub-channels a run discovered (DumpServicesAndSubChannels) without needing a
        // separate decode pass or a live UI session.
        private DabFicDecoder? _lastFic;

        private void ResetSyncAccumulator()
        {
            _confidenceEma = 0;
            _confidentStreak = 0;
            _lowConfidenceStreak = 0;
            _cfoPhasorEma = Complex.Zero;
            SyncConfidence = 0;
        }

        // Coarse CFO search: tries every integer carrier-bin shift in +-100kHz (a generous margin
        // for an uncalibrated RTL-SDR's crystal error at Band III) and picks the one whose FFT
        // bins best match the Phase Reference Symbol's known frequency-domain pattern. Unlike the
        // cyclic-prefix phase estimate, this is not limited to +-500Hz. Still used standalone by
        // DabSelfTest and by the differential-FIC-demod carrier lookup downstream in ReadLoop/
        // DecodeFileAsync (which needs the same shift applied to both symbols in a difference, not
        // the joint frequency+timing search AcquireSyncAsync does for the PRS symbol itself).
        internal static int FindCoarseFrequencyOffsetBins(Complex[] prsFft)
        {
            const int maxShift = 100;
            var bestShift = 0;
            var bestMag = -1.0;
            for (var shift = -maxShift; shift <= maxShift; shift++)
            {
                var mag = CorrelationMagnitudeAtShift(prsFft, shift);
                if (mag > bestMag) { bestMag = mag; bestShift = shift; }
            }
            return bestShift;
        }

        private static double CorrelationMagnitudeAtShift(Complex[] prsFft, int shift)
        {
            var sum = Complex.Zero;
            foreach (var (carrier, ideal) in DabPhaseReference.IdealSymbol)
            {
                var shifted = carrier + shift;
                if (shifted == 0) continue; // DC bin - not a valid carrier position
                var bin = shifted > 0 ? shifted : FftSize + shifted;
                sum += prsFft[bin] * Complex.Conjugate(ideal);
            }
            return sum.Magnitude;
        }

        private static Complex[] Fft2048(Complex[] samples)
        {
            var buf = (Complex[])samples.Clone();
            Fft.Forward(buf);
            return buf;
        }

        // Raised for every live frame (background thread) with a typed copy of the "dab.status" payload;
        // only built when somebody listens.
        public event Action<SDRCrew.Web.Models.Dab.DabStatusSnapshot>? StatusUpdated;

        /// <summary>
        /// The services (stations) whose label the FIC has delivered so far, in label order. Also called from the
        /// channel scanner's thread while the read loop keeps filling the FIC tables, so a concurrent modification
        /// is retried rather than allowed to escape.
        /// </summary>
        public IReadOnlyList<SDRCrew.Web.Models.Dab.DabServiceRow> GetServiceRows()
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    return _fic.Services.Values
                        .Where(sv => !string.IsNullOrEmpty(sv.Label))
                        .OrderBy(sv => sv.Label)
                        .Select(sv => new SDRCrew.Web.Models.Dab.DabServiceRow(sv.SId, sv.Label!, sv.PrimarySubChannelId, sv.IsDataService, sv.AudioServiceComponentType))
                        .ToList();
                }
                catch (InvalidOperationException) { /* table changed while enumerating: try again */ }
            }
            return Array.Empty<SDRCrew.Web.Models.Dab.DabServiceRow>();
        }

        /// <summary>The DAB frequencies the multiplex announces (other than the tuned one), or the FM frequencies of the service listened to (kHz).</summary>
        private IReadOnlyList<int> AlsoOn(bool fm)
        {
            lock (_fic)
            {
                var id = fm ? (_listenTargetSId is uint sid ? (int)sid : -1) : _fic.Ensemble.EId;
                return _fic.Ensemble.Frequencies.Where(f => f.Fm == fm && (fm ? f.Id == id : Math.Abs(f.Khz * 1000L - CenterFrequencyHz) > 100_000))
                    .Select(f => f.Khz).Distinct().OrderBy(k => k).ToList();
            }
        }

        /// <summary>Every service with a known sub-channel, in the order the sub-channels sit in the frame.</summary>
        public IReadOnlyList<SDRCrew.Web.Models.Dab.DabMultiplexRow> GetMultiplexRows()
        {
            var rows = new List<SDRCrew.Web.Models.Dab.DabMultiplexRow>();
            lock (_fic)
                foreach (var s in _fic.Services.Values)
                {
                    if (s.PrimarySubChannelId is not int id || !_fic.SubChannels.TryGetValue(id, out var sub) || !sub.InUse) continue;
                    // UEP: levels 1 to 5; EEP: 1-A to 4-A and 1-B to 4-B (dab-cmdline's numbering keeps B as 4-7)
                    var protection = sub.ShortForm ? $"UEP {sub.ProtLevel}" : $"EEP {(sub.ProtLevel & 3) + 1}-{(sub.ProtLevel >= 4 ? 'B' : 'A')}";
                    rows.Add(new(s.SId, s.Label ?? "", id, sub.BitRateKbps, protection, sub.StartAddrCu, sub.LengthCu, s.IsDataService, s.ProgrammeType));
                }
            rows.Sort((a, b) => a.StartCu.CompareTo(b.StartCu));
            return rows;
        }

        private SDRCrew.Web.Models.Dab.DabStatusSnapshot BuildSnapshot()
        {
            int? bitRate = null, programmeType = null;
            if (_listenTargetSId.HasValue && _fic.Services.TryGetValue(_listenTargetSId.Value, out var typed)) programmeType = typed.ProgrammeType;
            var networkTime = Ensemble.UtcTime?.AddMinutes(Ensemble.LocalOffsetMinutes);
            if (_listenTargetSId.HasValue
                && _fic.Services.TryGetValue(_listenTargetSId.Value, out var listenSvc)
                && listenSvc.PrimarySubChannelId is int subChId
                && _fic.SubChannels.TryGetValue(subChId, out var listenSub))
                bitRate = listenSub.BitRateKbps;

            var services = GetServiceRows();

            return new SDRCrew.Web.Models.Dab.DabStatusSnapshot(
                DeviceIndex, ChannelLabel, CenterFrequencyHz, SyncLocked, SyncConfidence, FramesDecoded,
                LastFrequencyOffsetHz, AppliedPpmCorrection, FibsOk, FibsFailed, Ensemble.EId, Ensemble.Label,
                services, _listenTargetSId, _liveMscDecoder != null, _audioListener.IsRunning,
                DynamicLabelText, SlideVersion, bitRate,
                _audioListener.AudioSeconds, _audioListener.ConcealedSeconds, _resyncs, _catchUps - _catchUpBase,
                programmeType, ItemTitle, ItemArtist, networkTime, Transmitters, GetMultiplexRows(),
                AlsoOn(false), AlsoOn(true), _snrDb, _constellation, _impulse,
                _listenTargetSId is uint listening ? LogoOf(listening) : null);
        }

        private bool _loggedLock;

        private void Publish()
        {
            if (StatusUpdated != null) StatusUpdated.Invoke(BuildSnapshot());
            _broadcaster.Publish("dab.status", new
            {
                deviceIndex = DeviceIndex,
                channelLabel = ChannelLabel,
                centerFrequencyHz = CenterFrequencyHz,
                syncLocked = SyncLocked,
                syncConfidence = SyncConfidence,
                framesDecoded = FramesDecoded,
                frequencyOffsetHz = LastFrequencyOffsetHz,
                appliedPpmCorrection = AppliedPpmCorrection,
                fibsOk = FibsOk,
                fibsFailed = FibsFailed,
                ensemble = new { eid = Ensemble.EId, label = Ensemble.Label },
                services = _fic.Services.Values
                    .Where(s => !string.IsNullOrEmpty(s.Label))
                    .OrderBy(s => s.Label)
                    .Select(s => new { sid = s.SId, label = s.Label, subChannelId = s.PrimarySubChannelId, isDataService = s.IsDataService, audioServiceComponentType = s.AudioServiceComponentType })
                    .ToArray(),
                listening = new
                {
                    active = _listenTargetSId,
                    resolved = _liveMscDecoder != null,
                    streamRunning = _audioListener.IsRunning,
                    dynamicLabel = DynamicLabelText,
                    slideVersion = SlideVersion,
                    bitRateKbps = _listenTargetSId.HasValue
                        && _fic.Services.TryGetValue(_listenTargetSId.Value, out var listenSvc)
                        && listenSvc.PrimarySubChannelId is int listenSubChId
                        && _fic.SubChannels.TryGetValue(listenSubChId, out var listenSub)
                            ? listenSub.BitRateKbps
                            : (int?)null,
                },
            });
        }

        // Feeds the measured fine (cyclic-prefix-phase) frequency offset back to rtl_tcp as a PPM
        // correction (rtlsdr_set_freq_correction under the hood) - the same auto-calibration
        // qirx does against the detected transmitter frequency, so the dongle's own crystal
        // error gets corrected at the source instead of only compensated for in software every
        // frame. Rate-limited and only re-sent once the measured value has actually changed,
        // since each retune causes a brief settling transient on the very next symbol.
        //
        // Deliberately uses ONLY freqOffsetHz (the fine estimate, inherently bounded to +-500Hz)
        // rather than the total coarse+fine offset. The coarse search occasionally locks onto a
        // spurious peak at its own +-100kHz search boundary (noise, not a real crystal-error
        // reading) - feeding that into the hardware ppm command was found live to trigger a
        // runaway feedback loop (a bad retune made the next measurement even further off,
        // compounding over many frames until the offset diverged to tens of kHz instead of
        // staying converged). The bounded fine estimate can't do that; the coarse shift stays
        // purely a per-frame software correction (see the carrier-bin lookup below), never fed
        // back to hardware. The per-update step is also clamped (maxStepPpm) as a second layer of
        // protection against any single noisy measurement.
        private void UpdatePpmCorrection(NetworkStream stream, double freqOffsetHz)
        {
            if (CenterFrequencyHz == 0) return;
            // Sign confirmed live: the un-negated +freqOffsetHz/.../1e6 direction made the
            // residual grow every update instead of shrink (two runs diverged to -16..-25kHz
            // over 88-170 frames); negated here, then verified to converge and stay converged
            // (178Hz after 262 frames) across a fresh run.
            var measuredPpm = (int)Math.Round(-freqOffsetHz / CenterFrequencyHz * 1_000_000.0);
            if (measuredPpm == _appliedPpmCorrection) return;
            if (DateTime.UtcNow - _lastPpmUpdate < TimeSpan.FromSeconds(2)) return;

            const int maxStepPpm = 3;
            var delta = Math.Clamp(measuredPpm - _appliedPpmCorrection, -maxStepPpm, maxStepPpm);
            var newPpm = _appliedPpmCorrection + delta;

            SendCommand(stream, 0x05, newPpm);
            _appliedPpmCorrection = newPpm;
            _lastPpmUpdate = DateTime.UtcNow;
        }

        private static void SendCommand(NetworkStream stream, byte cmd, long param)
        {
            var buf = new byte[5];
            buf[0] = cmd;
            var p = (uint)param;
            buf[1] = (byte)(p >> 24);
            buf[2] = (byte)(p >> 16);
            buf[3] = (byte)(p >> 8);
            buf[4] = (byte)p;
            stream.Write(buf, 0, buf.Length);
        }

        private static async Task ReadExact(NetworkStream stream, byte[] buffer, CancellationToken token)
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), token);
                if (read == 0) throw new EndOfStreamException();
                offset += read;
            }
        }


        public void Dispose() => Stop();
    }
}
