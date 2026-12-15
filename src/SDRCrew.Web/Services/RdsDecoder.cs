using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services
{
    // RDS (Radio Data System) decoder for FM broadcast: recovers the station name (PS), the programme identifier (PI) and
    // the RadioText (RT) from the 57 kHz BPSK subcarrier riding on the wideband FM signal. It runs on the same raw IQ the
    // demodulator gets - no extra dongle or process.
    //
    // Pipeline:
    //   IQ 2.048 MS/s -> one-pole channel low-pass at ~90 kHz, same shape the WFM audio path already
    //   uses to isolate one station -> FM discriminator at the full input rate -> decimate the
    //   (now band-limited) composite down to 256 kS/s
    //   -> 19 kHz pilot PLL (diagnostics only: shows whether the station is stereo)
    //   -> 57 kHz band-pass, mixed down by a Costas loop of its own (no pilot needed: mono stations decode too) -> low-pass 2.4 kHz
    //   -> biphase matched filter (first half minus second half of each bit; the bit clock is the loop's carrier / 48, so only the
    //      offset inside the bit is unknown: 24 candidate offsets run all the time and the best one feeds the decoder)
    //   -> differential decode -> block sync (three consecutive blocks whose CRC offsets follow each other, as in redsea) ->
    //      burst-error correction -> group parsing (0A/0B name, 2A/2B RadioText, PI), text confirmed by repetition on a weak signal.
    public class RdsDecoder
    {
        private const int InputSampleRateHz = Demodulator.InputSampleRateHz;
        private const int Rate = 256_000;
        private const int Decimation = InputSampleRateHz / Rate; // 8
        private const double PilotHz = 19_000;
        // Channel-selective low-pass applied to the raw IQ, at full 2.048 MS/s, before the FM
        // discriminator runs - the same shape the already-working WFM audio path uses (see
        // Demodulator.ProcessWfm) to isolate one station out of the dongle's wide capture. The
        // previous front end instead boxcar-averaged the raw IQ by 8 straight to 256 kS/s with no
        // real stopband (a short boxcar's sidelobes reject neighbouring energy by only ~13-20 dB),
        // then ran the discriminator on that: any adjacent station or noise within the 2.048 MHz
        // capture folded straight into the composite signal and could bury the already-weak (2-4 %
        // injection) RDS subcarrier before the PLL ever saw it - no amount of fixing the PLL math
        // downstream could recover that.
        private const double FrontEndLpfHz = 90_000;
        // Three identical cascaded one-pole stages do NOT share the single-stage -3 dB point: their
        // combined -3 dB frequency shrinks to about sqrt(2^(1/3)-1) =~ 0.51x the per-stage corner. Used
        // naively at FrontEndLpfHz per stage, the combined passband narrowed to ~46 kHz - already
        // attenuating the 57 kHz RDS subcarrier itself, which is exactly backwards. Each stage's own
        // corner is raised so the three-stage COMBINED response still reaches -3 dB at FrontEndLpfHz,
        // now with an 18 dB/octave rolloff past that instead of 6 dB/octave.
        private const double CascadeCompensation = 0.5098; // sqrt(2^(1/3) - 1), N=3
        private static readonly double FrontEndAlpha = (1.0 / InputSampleRateHz) /
            (1.0 / (2 * Math.PI * (FrontEndLpfHz / CascadeCompensation)) + 1.0 / InputSampleRateHz);

        // ---- front end ----
        // Three cascaded one-pole stages (-18 dB/octave combined instead of -6 dB/octave for a single
        // stage): adequate for audio, where the ear tolerates a noisy composite, but not for a 57 kHz
        // subcarrier that starts out at only 2-4 % of the signal and sits fairly close to the channel
        // edge - a single pole barely attenuates anything just past its own cutoff, and 91.3 MHz (a
        // station reliably known to carry a clean, strong RDS signal elsewhere) showing the exact same
        // ~3-4 % block-validity ceiling as a random/weak frequency is the tell: the limiter is our own
        // filter's selectivity, not the received signal's strength.
        private double _lpI, _lpQ, _feLpI2, _feLpQ2, _feLpI3, _feLpQ3;
        private int _decimationCounter;
        private double _prevI = 1, _prevQ;

        // ---- pilot ----
        private readonly Biquad _pilotBand = Biquad.BandPass(PilotHz, 8, Rate);
        // Quadrature down-conversion against the NCO, each branch explicitly low-passed before the
        // phase detector runs - the earlier version multiplied the bandpassed pilot by a single
        // un-filtered sin/cos term, so every sample's raw product (which contains a large component
        // at twice the pilot rate) fed straight into the loop integrator; only the tiny loop gains
        // kept that from blowing up, and in practice it never let the loop settle cleanly. Filtering
        // I/Q first and using atan2 for the error is the standard, bug-resistant Costas-style design.
        private readonly Biquad _pilotLpI = Biquad.LowPass(30, Rate), _pilotLpQ = Biquad.LowPass(30, Rate);
        private double _pilotEnvelope;
        private double _phase;          // unwrapped NCO phase (radians), tracks the pilot
        private double _freqAdjust;     // rad/sample on top of the nominal 19 kHz
        // Narrowed to match SDR#'s own (open-source, shipped) FM stereo-pilot PLL, the same
        // tone-tracking problem we have here: its loop bandwidth is just 10 Hz, versus the 60 Hz we
        // were using. A wider loop locks faster but also chases noise faster - exactly what live
        // testing showed (brief genuine lock, then lost within seconds). Same alpha/beta formula SDR#
        // uses (Bn=15 Hz, zeta=0.707), scaled to our Rate-sample loop.
        private const double PilotLoopBandwidthHz = 15.0, PilotLoopZeta = 0.707;
        private static readonly double PllKp = 2.0 * PilotLoopZeta * PilotLoopBandwidthHz * 2 * Math.PI / Rate;
        private static readonly double PllKi = (PllKp * PllKp) / (4.0 * PilotLoopZeta * PilotLoopZeta);
        private static readonly double NominalStep = 2 * Math.PI * PilotHz / Rate;
        // Widened from +-120 Hz: that margin was already tight for a cold-start search and left no
        // room for the dongle's own residual sample-clock error on top of whatever the real pilot
        // offset is.
        private static readonly double MaxAdjust = 2 * Math.PI * 300 / Rate;

        // ---- 57 kHz branch: band-pass + Costas loop (see Step) ----
        private readonly Biquad _rdsBand1 = Biquad.BandPass(57_000, 12, Rate), _rdsBand2 = Biquad.BandPass(57_000, 12, Rate);
        private readonly Biquad _cLpI1 = Biquad.LowPass(2_400, Rate), _cLpI2 = Biquad.LowPass(2_400, Rate);
        private readonly Biquad _cLpQ1 = Biquad.LowPass(2_400, Rate), _cLpQ2 = Biquad.LowPass(2_400, Rate);
        private double _cPhase, _cFreqAdjust;
        private const double CostasLoopBandwidthHz = 12.0, CostasLoopZeta = 0.707;
        private static readonly double CostasKp = 2.0 * CostasLoopZeta * CostasLoopBandwidthHz * 2 * Math.PI / Rate;
        private static readonly double CostasKi = (CostasKp * CostasKp) / (4.0 * CostasLoopZeta * CostasLoopZeta);
        private static readonly double CostasNominalStep = 2 * Math.PI * 57_000 / Rate;
        private static readonly double CostasMaxAdjust = 2 * Math.PI * 60 / Rate;

        // ---- bit timing: candidate offsets inside the bit period ----
        private const int Candidates = 24;
        private readonly double[] _candPrev = new double[Candidates];
        private readonly double[] _candAcc = new double[Candidates];
        private readonly double[] _candFirst = new double[Candidates];
        private readonly double[] _candEnergy = new double[Candidates];
        private int _chosen = -1;
        private int _symbolsSinceEval;

        // ---- bit stream, block/group sync ----
        private int _prevRawChip = -1;
        private ulong _bitWindow, _bitWindowInv;
        private int _bitsInWindow;
        private bool? _polarityInverted;
        private bool _synced;
        private int _expectedBlockIndex;
        // Sync search (redsea's rule): a single block whose CRC fits one of the offset words proves nothing - on noise that happens by
        // chance about 5 times in 1024 bit positions, i.e. several times a second, and each false lock used to hold the decoder for
        // seconds while the real one went by. Sync is declared only on THREE blocks 26 bits apart (up to 6 blocks apart) whose
        // offsets follow each other (A->B->C->D->A, C' in place of C): chance of that is negligible.
        private readonly List<(long pos, int block)>[] _pulses = { new(), new() };   // [0] normal, [1] inverted polarity
        private long _bitCounter;
        // Errors among the last 50 blocks (redsea: sync is dropped above 42 = 85 %, EN 50067 C.1.2): a weak signal that still gives
        // one good block in four keeps its sync - every good block then lands in the right slot.
        private readonly bool[] _recentErrors = new bool[50];
        private int _recentIdx, _recentErrorCount;
        // Exponentially-averaged block error rate (0 = all recent blocks good, 1 = all bad), the same
        // idea as SDR#'s stereo-pilot lock detector: a smoothly time-averaged quality metric that
        // rides through a brief noisy patch, instead of the hard "N consecutive failures" counter this
        // replaced, which dropped sync (and whatever group was mid-assembly) on the first short burst.
        // Alpha gives it a ~0.5 s time constant at the RDS block rate (~45.7 blocks/s).
        private readonly ushort[] _blockData = new ushort[4];
        private readonly bool[] _blockValid = new bool[4];

        // Offset words per EN 50067 (A,B,C,D,C'); syndromes computed with this class's own Crc10 so they stay consistent.
        private static readonly int[] OffsetWords = { 0x0FC, 0x198, 0x168, 0x1B4, 0x350 };
        private static readonly int[] ExpectedSyndrome = BuildSyndromes();

        // EN 50067:1998 section B.2.2 burst error correction: the CRC is a linear code, so the
        // syndrome of a corrupted block equals the correct syndrome XOR the syndrome of the error
        // pattern alone - which doesn't depend on which offset word (A/B/C/D) was involved. Limiting
        // correction to 1- or 2-bit-wide bursts (not the full 5-bit capability the code supports) is
        // the standard's own recommendation (Kopitz & Marks, "RDS: The Radio Data System", p. 224) to
        // avoid misfiring on noise that looks like a plausible correction for a wider burst. Before
        // this, any block with even a single flipped bit was thrown away outright - on a weak signal
        // that is most blocks, and it's the main reason a real receiver (which always does this) reads
        // through noise this one simply refused to.
        private static readonly Dictionary<int, ulong> BurstErrorSyndromes = BuildBurstErrorTable();

        // ---- decoded output ----
        public string? PiCode { get; private set; }
        public string StationName { get; private set; } = "";
        public string RadioText { get; private set; } = "";
        public DateTime LastUpdatedUtc { get; private set; }

        public double PilotFrequencyHz => PilotHz + _freqAdjust * Rate / (2 * Math.PI);
        public bool IsBitSynced => _synced;
        public int BlocksOk { get; private set; }
        public int BlocksFailed { get; private set; }

        // Temporary diagnostics (not shown anywhere except the RDS status line while we track down
        // the current decode failure): pilot amplitude tells us whether the 19 kHz tone is being
        // recovered from the composite signal at all, and the chosen candidate's energy tells us
        // whether the bit-timing search is finding a biphase symbol worth locking onto.
        public double PilotLevel => _pilotEnvelope;
        public double BestCandidateEnergy => _chosen >= 0 ? _candEnergy[_chosen] : 0;

        private readonly char[] _psBuf = { ' ', ' ', ' ', ' ', ' ', ' ', ' ', ' ' };
        private readonly char[] _rtBuf = new char[64];
        private int _rtAbFlag = -1;

        public RdsDecoder()
        {
            Reset();
        }

        // Called when tuning to a different station: old data and lock state must not mix with the new station's.
        public void Reset()
        {
            _lpI = _lpQ = _feLpI2 = _feLpQ2 = _feLpI3 = _feLpQ3 = 0; _decimationCounter = 0; _prevI = 1; _prevQ = 0;
            _pilotBand.Reset(); _pilotLpI.Reset(); _pilotLpQ.Reset(); _pilotEnvelope = 0; _phase = 0; _freqAdjust = 0;
            _rdsBand1.Reset(); _rdsBand2.Reset();
            _cLpI1.Reset(); _cLpI2.Reset(); _cLpQ1.Reset(); _cLpQ2.Reset(); _cPhase = 0; _cFreqAdjust = 0;
            Array.Clear(_candPrev, 0, Candidates); Array.Clear(_candAcc, 0, Candidates);
            Array.Clear(_candFirst, 0, Candidates); Array.Clear(_candEnergy, 0, Candidates);
            _chosen = -1; _symbolsSinceEval = 0;
            _prevRawChip = -1; _bitWindow = 0; _bitWindowInv = 0; _bitsInWindow = 0;
            _polarityInverted = null; _synced = false; _expectedBlockIndex = 0; ResetRecentErrors(); _pulses[0].Clear(); _pulses[1].Clear(); _bitCounter = 0;
            BlocksOk = 0; BlocksFailed = 0;
            Array.Clear(_blockData, 0, 4); Array.Clear(_blockValid, 0, 4);
            PiCode = null; StationName = ""; RadioText = ""; _rtAbFlag = -1; _piCandidate = null; _piSeen = 0;
            Array.Clear(_psCand, 0, 8); Array.Clear(_psSeen, 0, 8); Array.Clear(_rtCand, 0, 64); Array.Clear(_rtSeen, 0, 64);
            for (var i = 0; i < 8; i++) _psBuf[i] = ' ';
            for (var i = 0; i < _rtBuf.Length; i++) _rtBuf[i] = ' ';
        }

        public void Process(byte[] iqBytes, int sampleCount)
        {
            for (var i = 0; i < sampleCount; i++)
            {
                var re = (iqBytes[i * 2] - 127.5) / 127.5;
                var im = (iqBytes[i * 2 + 1] - 127.5) / 127.5;
                _lpI += FrontEndAlpha * (re - _lpI);
                _lpQ += FrontEndAlpha * (im - _lpQ);
                _feLpI2 += FrontEndAlpha * (_lpI - _feLpI2);
                _feLpQ2 += FrontEndAlpha * (_lpQ - _feLpQ2);
                _feLpI3 += FrontEndAlpha * (_feLpI2 - _feLpI3);
                _feLpQ3 += FrontEndAlpha * (_feLpQ2 - _feLpQ3);

                // FM discriminator at the full 2.048 MS/s input rate (phase step between consecutive
                // filtered samples is tiny there, so there's no wrap risk); only the discriminator's
                // output - the composite signal itself, already band-limited to ~90 kHz by the filter
                // above - gets decimated down to the 256 kS/s the rest of this class works at.
                var cross = _prevI * _feLpQ3 - _prevQ * _feLpI3;
                var dot = _prevI * _feLpI3 + _prevQ * _feLpQ3;
                var disc = Math.Atan2(cross, dot);
                _prevI = _feLpI3; _prevQ = _feLpQ3;

                if (++_decimationCounter < Decimation) continue;
                _decimationCounter = 0;
                Step(disc);
            }
        }

        private void Step(double d)
        {
            // ---- 19 kHz pilot PLL ----
            var p = _pilotBand.Process(d);
            var mixI = _pilotLpI.Process(p * Math.Cos(_phase));
            var mixQ = _pilotLpQ.Process(p * Math.Sin(_phase));
            _pilotEnvelope += 0.0005 * (2 * Math.Sqrt(mixI * mixI + mixQ * mixQ) - _pilotEnvelope);
            // atan2 gives the signed phase difference directly (NCO phase minus pilot phase); negate
            // it so a positive error (NCO running ahead) slows the NCO down instead of speeding it up.
            var err = -Math.Atan2(mixQ, mixI);
            _freqAdjust += PllKi * err;
            if (_freqAdjust > MaxAdjust) _freqAdjust = MaxAdjust; else if (_freqAdjust < -MaxAdjust) _freqAdjust = -MaxAdjust;
            _phase += NominalStep + _freqAdjust + PllKp * err;

            // ---- 57 kHz subcarrier: band-pass, then a Costas loop of its own ----
            // The loop does not need the 19 kHz pilot (so mono stations decode too) and, measured on synthetic broadcasts at low
            // signal-to-noise, it beats a carrier derived from 3 x the pilot phase by a wide margin: that triples the pilot's own
            // phase noise. Its NCO phase / 48 is the bit clock (1187.5 = 57000 / 48).
            var r = _rdsBand2.Process(_rdsBand1.Process(d));
            var cc = Math.Cos(_cPhase); var cs = Math.Sin(_cPhase);
            var ci = _cLpI2.Process(_cLpI1.Process(r * cc));
            var cq = _cLpQ2.Process(_cLpQ1.Process(-r * cs));
            var cmag = Math.Sqrt(ci * ci + cq * cq) + 1e-12;
            var cerr = (ci >= 0 ? cq : -cq) / cmag;           // ~ sin(phase error), amplitude-independent
            _cFreqAdjust += CostasKi * cerr;
            if (_cFreqAdjust > CostasMaxAdjust) _cFreqAdjust = CostasMaxAdjust; else if (_cFreqAdjust < -CostasMaxAdjust) _cFreqAdjust = -CostasMaxAdjust;
            _cPhase += CostasNominalStep + _cFreqAdjust + CostasKp * cerr;
            if (_cPhase > 2 * Math.PI * 4800) _cPhase -= 2 * Math.PI * 4800;   // 4800 whole turns (a multiple of 48) keep the /48 bit-clock phase continuous
            var s = ci;

            // ---- bit timing: candidate offsets inside the bit period, against the carrier / 48 ----
            var basePhase = _cPhase / (96 * Math.PI);
            basePhase -= Math.Floor(basePhase);
            for (var c = 0; c < Candidates; c++)
            {
                var f = basePhase + c / (double)Candidates;
                if (f >= 1) f -= 1;
                var prev = _candPrev[c];
                _candAcc[c] += s;
                if (prev < 0.5 && f >= 0.5)
                {
                    _candFirst[c] = _candAcc[c];
                    _candAcc[c] = 0;
                }
                else if (f < prev)
                {
                    var symbol = _candFirst[c] - _candAcc[c]; // first half minus second half
                    _candAcc[c] = 0;
                    _candEnergy[c] = _candEnergy[c] * 0.985 + Math.Abs(symbol);
                    if (c == _chosen) OnBiphaseSymbol(symbol);
                    if (c == 0) OnSymbolTick();
                }
                _candPrev[c] = f;
            }
        }

        // Every ~200 symbols look again for the best sampling offset (needs the Costas rotation to have settled first).
        private void OnSymbolTick()
        {
            _symbolsSinceEval++;
            var due = _chosen < 0 ? 400 : 200;
            if (_symbolsSinceEval < due) return;
            _symbolsSinceEval = 0;

            var best = 0;
            for (var c = 1; c < Candidates; c++) if (_candEnergy[c] > _candEnergy[best]) best = c;
            if (_chosen < 0 || (best != _chosen && _candEnergy[best] > _candEnergy[_chosen] * 1.15))
            {
                _chosen = best;
                _prevRawChip = -1; _bitsInWindow = 0; _synced = false; ResetRecentErrors(); _pulses[0].Clear(); _pulses[1].Clear();
            }
        }

        private void OnBiphaseSymbol(double value)
        {
            var rawChip = value > 0 ? 1 : 0;
            if (_prevRawChip < 0) { _prevRawChip = rawChip; return; }
            var dataBit = rawChip ^ _prevRawChip; // differential decode: resolves the 180 degree ambiguity
            _prevRawChip = rawChip;
            OnDataBit(dataBit);
        }

        private void OnDataBit(int bit)
        {
            _bitCounter++;
            // Which chip value counts as 1 is a convention: track both polarities until a sync chain settles it.
            if (_polarityInverted != true) _bitWindow = ((_bitWindow << 1) | (uint)bit) & 0x3FF_FFFF;
            if (_polarityInverted != false) _bitWindowInv = ((_bitWindowInv << 1) | (uint)(bit ^ 1)) & 0x3FF_FFFF;
            _bitsInWindow++;

            if (!_synced)
            {
                if (_bitsInWindow < 26) return;
                _bitsInWindow = 25; // slide one bit at a time while searching

                for (var inv = 0; inv < (_polarityInverted.HasValue ? 1 : 2); inv++)
                {
                    var thisIsInverted = _polarityInverted ?? (inv == 1);
                    var window = thisIsInverted ? _bitWindowInv : _bitWindow;
                    var t = OffsetOfSyndrome(Crc10(window, 26));
                    if (t < 0) continue;
                    var pos = t == 4 ? 2 : t; // C' occupies the same slot as C
                    var pulses = _pulses[thisIsInverted ? 1 : 0];
                    pulses.RemoveAll(q => _bitCounter - q.pos > MaxChainSpanBits);
                    if (ChainCompletedBy(pulses, _bitCounter, pos))
                    {
                        _polarityInverted = thisIsInverted;
                        _synced = true;
                        ResetRecentErrors();
                        ClearBlockValidity();
                        StoreBlock(pos, (ushort)(window >> 10));
                        BlocksOk++;
                        _expectedBlockIndex = (pos + 1) % 4;
                        if (_expectedBlockIndex == 0) TryParseGroup();
                        _bitsInWindow = 0;
                        pulses.Clear();
                        return;
                    }
                    pulses.Add((_bitCounter, pos));
                }
                return;
            }

            if (_bitsInWindow < 26) return;
            _bitsInWindow = 0;

            var syncedWindow = _polarityInverted == true ? _bitWindowInv : _bitWindow;
            var syndrome = Crc10(syncedWindow, 26);
            var pos2 = _expectedBlockIndex;
            var expected = ExpectedSyndrome[pos2];
            var exact = syndrome == expected || (pos2 == 2 && syndrome == ExpectedSyndrome[4]);
            var ok = exact;
            // Try to correct a 1- or 2-bit burst before giving up on the block entirely (EN 50067
            // B.2.2 - see BuildBurstErrorTable). The error pattern's own syndrome is just the XOR of
            // what we got against whichever offset we were actually expecting; at position 2 (C/C')
            // either of the two legitimate offsets could be the one that got corrupted.
            if (!ok && TryCorrectBurst(syndrome, expected, ref syncedWindow)) ok = true;
            else if (!ok && pos2 == 2 && TryCorrectBurst(syndrome, ExpectedSyndrome[4], ref syncedWindow)) ok = true;
            if (ok)
            {
                StoreBlock(pos2, (ushort)(syncedWindow >> 10));
                BlocksOk++;
            }
            else
            {
                _blockValid[pos2] = false;
                BlocksFailed++;
            }
            // redsea counts a block that needed repair as an error for the sync-loss decision (it did not fit its slot as received)
            if (NoteBlockResult(!exact) )
            {
                _synced = false;
                ResetRecentErrors();
                _pulses[0].Clear(); _pulses[1].Clear();
            }

            _expectedBlockIndex = (_expectedBlockIndex + 1) % 4;
            if (_expectedBlockIndex == 0) TryParseGroup();
        }

        // Does the new sync pulse (offset slot `block`, at bit position `pos`) close a chain a -> b -> new of consistent pulses?
        private static bool ChainCompletedBy(List<(long pos, int block)> pulses, long pos, int block)
        {
            for (var i = pulses.Count - 1; i >= 0; i--)
            {
                var b = pulses[i];
                if (!CouldFollow(b.pos, b.block, pos, block)) continue;
                for (var j = i - 1; j >= 0; j--)
                    if (CouldFollow(pulses[j].pos, pulses[j].block, b.pos, b.block)) return true;
            }
            return false;
        }

        // Two blocks belong to the same stream when their distance is a whole number of blocks (at most 6) and the slots advance accordingly.
        private static bool CouldFollow(long fromPos, int fromBlock, long toPos, int toBlock)
        {
            var d = toPos - fromPos;
            if (d <= 0 || d % 26 != 0 || d / 26 > 6) return false;
            return (fromBlock + (int)(d / 26)) % 4 == toBlock;
        }

        private const long MaxChainSpanBits = 26 * 6 * 2 + 26;

        private static int OffsetOfSyndrome(int syndrome)
        {
            for (var t = 0; t < ExpectedSyndrome.Length; t++) if (syndrome == ExpectedSyndrome[t]) return t;
            return -1;
        }

        private void ResetRecentErrors()
        {
            Array.Clear(_recentErrors, 0, _recentErrors.Length);
            _recentIdx = 0; _recentErrorCount = 0;
        }

        // Records one block in the 50-block window; true = too many errors, drop the sync.
        private bool NoteBlockResult(bool error)
        {
            if (_recentErrors[_recentIdx]) _recentErrorCount--;
            _recentErrors[_recentIdx] = error;
            if (error) _recentErrorCount++;
            _recentIdx = (_recentIdx + 1) % _recentErrors.Length;
            return _recentErrorCount > 42;
        }

        private void StoreBlock(int pos, ushort info)
        {
            _blockData[pos] = info;
            _blockValid[pos] = true;
        }

        private void TryParseGroup()
        {
            // Block B (group type) is required for anything; A carries the PI, C/D the text.
            if (!_blockValid[1]) { ClearBlockValidity(); return; }

            var blockB = _blockData[1];
            if (_blockValid[0]) ConfirmPi(_blockData[0]);

            var groupType = (blockB >> 12) & 0xF;
            var versionB = (blockB >> 11) & 0x1;

            if (groupType == 0 && _blockValid[3])
            {
                var blockD = _blockData[3];
                var addr = blockB & 0x3;
                PutChar(_psBuf, _psCand, _psSeen, addr * 2, (char)((blockD >> 8) & 0xFF));
                PutChar(_psBuf, _psCand, _psSeen, addr * 2 + 1, (char)(blockD & 0xFF));
                StationName = Printable(_psBuf).TrimEnd();
                LastUpdatedUtc = DateTime.UtcNow;
            }
            else if (groupType == 2)
            {
                var addr = blockB & 0xF;
                var abFlag = (blockB >> 4) & 0x1;
                if (_rtAbFlag != -1 && _rtAbFlag != abFlag)
                {
                    // the broadcaster started a new message: nothing of the old one is valid any more
                    for (var i = 0; i < _rtBuf.Length; i++) { _rtBuf[i] = ' '; _rtCand[i] = '\0'; _rtSeen[i] = 0; }
                }
                _rtAbFlag = abFlag;

                if (versionB == 0) // 2A: 4 characters per group (blocks C + D)
                {
                    if (_blockValid[2] && _blockValid[3])
                    {
                        var blockC = _blockData[2];
                        var blockD = _blockData[3];
                        var baseIdx = addr * 4;
                        PutChar(_rtBuf, _rtCand, _rtSeen, baseIdx, (char)((blockC >> 8) & 0xFF));
                        PutChar(_rtBuf, _rtCand, _rtSeen, baseIdx + 1, (char)(blockC & 0xFF));
                        PutChar(_rtBuf, _rtCand, _rtSeen, baseIdx + 2, (char)((blockD >> 8) & 0xFF));
                        PutChar(_rtBuf, _rtCand, _rtSeen, baseIdx + 3, (char)(blockD & 0xFF));
                    }
                }
                else if (_blockValid[3]) // 2B: 2 characters per group (block D only)
                {
                    var blockD = _blockData[3];
                    var baseIdx = addr * 2;
                    PutChar(_rtBuf, _rtCand, _rtSeen, baseIdx, (char)((blockD >> 8) & 0xFF));
                    PutChar(_rtBuf, _rtCand, _rtSeen, baseIdx + 1, (char)(blockD & 0xFF));
                }
                RadioText = BuildRadioText();
                LastUpdatedUtc = DateTime.UtcNow;
            }

            ClearBlockValidity();
        }

        // A block that passes the 10-bit CRC can still be wrong (about 1 corrupted block in 1000 does, more after burst correction),
        // and on a weak signal that is a wrong letter every few seconds. So nothing is shown until it has been received twice in a
        // row for the same position: a text that repeats itself (PS every second, RadioText every few) confirms quickly, a
        // random error never does.
        private string? _piCandidate; private int _piSeen;
        private void ConfirmPi(ushort pi)
        {
            var text = pi.ToString("X4");
            if (PiCode == text) { _piCandidate = text; _piSeen = 2; LastUpdatedUtc = DateTime.UtcNow; return; }
            if (_piCandidate == text) { if (++_piSeen >= 2) { PiCode = text; LastUpdatedUtc = DateTime.UtcNow; } }
            else { _piCandidate = text; _piSeen = 1; }
        }

        private readonly char[] _psCand = new char[8];
        private readonly int[] _psSeen = new int[8];
        private readonly char[] _rtCand = new char[64];
        private readonly int[] _rtSeen = new int[64];

        private void PutChar(char[] shown, char[] cand, int[] seen, int idx, char c)
        {
            if (idx < 0 || idx >= shown.Length) return;
            if (c != '\r' && (c < 0x20 || c >= 0x7F)) return; // outside the basic set: ignored (the position keeps what it had)
            if (shown[idx] == c) { cand[idx] = c; seen[idx] = 2; return; }
            // clean reception (at most 2 errors among the last 50 blocks): a block that passed the CRC is trusted at once
            if (_recentErrorCount <= 2) { shown[idx] = c; cand[idx] = c; seen[idx] = 2; return; }
            if (cand[idx] == c) { if (++seen[idx] >= 2) shown[idx] = c; }
            else { cand[idx] = c; seen[idx] = 1; }
        }

        // the text as shown: up to the end-of-message marker, anything unprintable as a space
        private static string Printable(char[] buf)
        {
            var sb = new System.Text.StringBuilder(buf.Length);
            foreach (var ch in buf)
            {
                if (ch == '\r') break;
                sb.Append(ch >= 0x20 && ch < 0x7F ? ch : ' ');
            }
            return sb.ToString();
        }

        private string BuildRadioText() => Printable(_rtBuf).TrimEnd();

        private void ClearBlockValidity()
        {
            for (var i = 0; i < 4; i++) _blockValid[i] = false;
        }

        private static int[] BuildSyndromes()
        {
            var result = new int[OffsetWords.Length];
            for (var i = 0; i < OffsetWords.Length; i++)
                result[i] = Crc10((ulong)OffsetWords[i], 10);
            return result;
        }

        private static bool TryCorrectBurst(int actualSyndrome, int expectedSyndrome, ref ulong window)
        {
            var errorSyndrome = actualSyndrome ^ expectedSyndrome;
            if (errorSyndrome == 0 || !BurstErrorSyndromes.TryGetValue(errorSyndrome, out var errorVector)) return false;
            window ^= errorVector;
            return true;
        }

        private static Dictionary<int, ulong> BuildBurstErrorTable()
        {
            var table = new Dictionary<int, ulong>();
            const ulong blockMask = (1UL << 26) - 1;
            foreach (var burst in new ulong[] { 0b1UL, 0b11UL }) // 1-bit, then 2-adjacent-bits
            {
                for (var shift = 0; shift < 26; shift++)
                {
                    var errorVector = (burst << shift) & blockMask;
                    if (errorVector == 0) continue;
                    var syndrome = Crc10(errorVector, 26);
                    // First match wins (favour the narrower, more common 1-bit bursts, inserted first).
                    if (!table.ContainsKey(syndrome)) table[syndrome] = errorVector;
                }
            }
            return table;
        }

        // Standard RDS/RBDS (EN 50067) CRC: generator g(x) = x^10 + x^8 + x^7 + x^5 + x^4 + x^3 + 1, bit-serial MSB first.
        private static int Crc10(ulong bits, int bitCount)
        {
            const int poly = 0x1B9;
            var reg = 0;
            for (var i = bitCount - 1; i >= 0; i--)
            {
                var bit = (int)((bits >> i) & 1);
                var msb = (reg >> 9) & 1;
                reg = ((reg << 1) | bit) & 0x3FF;
                if (msb == 1) reg ^= poly;
            }
            return reg;
        }

        // 2nd-order section (RBJ cookbook), direct form I.
        private sealed class Biquad
        {
            private double _b0, _b1, _b2, _a1, _a2;
            private double _x1, _x2, _y1, _y2;

            public static Biquad LowPass(double cutoffHz, double sampleRate)
            {
                var w0 = 2 * Math.PI * cutoffHz / sampleRate;
                var cos = Math.Cos(w0);
                var alpha = Math.Sin(w0) / (2 * 0.70710678);
                var a0 = 1 + alpha;
                return new Biquad { _b0 = (1 - cos) / 2 / a0, _b1 = (1 - cos) / a0, _b2 = (1 - cos) / 2 / a0, _a1 = -2 * cos / a0, _a2 = (1 - alpha) / a0 };
            }

            public static Biquad BandPass(double centerHz, double q, double sampleRate)
            {
                var w0 = 2 * Math.PI * centerHz / sampleRate;
                var alpha = Math.Sin(w0) / (2 * q);
                var a0 = 1 + alpha;
                return new Biquad { _b0 = alpha / a0, _b1 = 0, _b2 = -alpha / a0, _a1 = -2 * Math.Cos(w0) / a0, _a2 = (1 - alpha) / a0 };
            }

            public void Reset() { _x1 = _x2 = _y1 = _y2 = 0; }

            public double Process(double x)
            {
                var y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
                _x2 = _x1; _x1 = x; _y2 = _y1; _y1 = y;
                return y;
            }
        }
    }
}
