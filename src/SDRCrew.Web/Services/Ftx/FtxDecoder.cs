using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace SDRCrew.Web.Services.Ftx
{
    /// <summary>One message decoded from a slot of audio.</summary>
    /// <summary>One decoded message. The last four fields say how it was found: by the ordered statistics decoder or not, how many of the 174 code bits differ from the hard decisions on the received data, how many of the sync symbols matched, and the fraction of symbols where the decoded tone really is the strongest.</summary>
    public sealed record FtxDecode(string Text, double FrequencyHz, double TimeSeconds, double SnrDb, byte[] Payload, int Score, string Kind, bool FromOsd = false, int RawErrors = 0, int SyncMatches = 0, double ToneHits = 0);

    /// <summary>
    /// FT8 / FT4 decoder for one slot of 12 kHz audio (15 s / 7.5 s): a spectrogram with the tones of the protocol as bins (2x oversampled in time and frequency), a search for the Costas
    /// synchronisation blocks, soft symbols for every candidate, belief propagation on the (174,91) LDPC code and the CRC. Based on the structure of the MIT-licensed ft8_lib (Karlis Goba, YL3JG).
    /// </summary>
    public sealed class FtxDecoder
    {
        public FtxProtocol Protocol { get; }
        public int SampleRate { get; }
        public FtxCallsignHash Hash { get; }
        public int TimeOsr { get; set; } = 2;
        public int FreqOsr { get; set; } = 2;
        public double MinFrequencyHz { get; set; } = 200;
        public double MaxFrequencyHz { get; set; } = 3000;
        public int MaxCandidates { get; set; } = 140;
        public int MinScore { get; set; } = 10;
        public int LdpcIterations { get; set; } = int.Parse(Environment.GetEnvironmentVariable("FTX_ITERS") ?? "25");

        private readonly int _tones, _symbolsPerMessage, _numSync, _lengthSync, _syncOffset;
        public double SymbolPeriod { get; }
        public double SlotSeconds { get; }

        public FtxDecoder(FtxProtocol protocol, int sampleRate = 12000, FtxCallsignHash? hash = null)
        {
            Protocol = protocol; SampleRate = sampleRate; Hash = hash ?? new FtxCallsignHash();
            if (!protocol.IsEight()) { MinScore = 3; MaxCandidates = 200; }         // short symbols: the sync score of a weak signal is low
            SymbolPeriod = protocol.SymbolSeconds(); SlotSeconds = protocol.SlotSeconds();
            if (protocol.IsEight()) { _tones = 8; _numSync = 3; _lengthSync = 7; _syncOffset = 36; _symbolsPerMessage = 79; }
            else { _tones = 4; _numSync = 4; _lengthSync = 4; _syncOffset = 33; _symbolsPerMessage = 105; }
        }

        // ------------------------------------------------------------------ spectrogram

        /// <summary>The magnitude (dB, 0.5 dB steps from -120 dB, one byte) of every tone bin of every symbol block, subblock and half-bin: <c>Mag[((block * TimeOsr + timeSub) * FreqOsr + freqSub) * NumBins + bin]</c>.</summary>
        public sealed class Waterfall
        {
            public int NumBlocks, NumBins, TimeOsr, FreqOsr, MinBin; public byte[] Mag = Array.Empty<byte>(); public int BlockStride => TimeOsr * FreqOsr * NumBins;
        }

        public Waterfall BuildWaterfall(ReadOnlySpan<float> signal)
        {
            var block = (int)(SampleRate * SymbolPeriod); var sub = block / TimeOsr; var nfft = block * FreqOsr;
            var minBin = (int)(MinFrequencyHz * SymbolPeriod); var maxBin = (int)(MaxFrequencyHz * SymbolPeriod) + 1; var numBins = maxBin - minBin;
            var maxBlocks = (int)(SlotSeconds / SymbolPeriod);
            var wf = new Waterfall { NumBins = numBins, TimeOsr = TimeOsr, FreqOsr = FreqOsr, MinBin = minBin };
            wf.Mag = new byte[maxBlocks * wf.BlockStride];
            var norm = 2.0 / nfft; var window = new float[nfft];
            for (var i = 0; i < nfft; i++) { var x = Math.Sin(Math.PI * i / nfft); window[i] = (float)(norm * x * x); }
            var fft = new MixedFft(nfft); var last = new float[nfft]; var input = new Complex[nfft]; var spec = new Complex[nfft];
            var pos = 0; var offset = 0;
            while (wf.NumBlocks < maxBlocks && pos + block <= signal.Length)
            {
                var framePos = pos;
                for (var ts = 0; ts < TimeOsr; ts++)
                {
                    Array.Copy(last, sub, last, 0, nfft - sub);
                    for (var i = 0; i < sub; i++) last[nfft - sub + i] = signal[framePos++];
                    for (var i = 0; i < nfft; i++) input[i] = new Complex(window[i] * last[i], 0);
                    fft.Forward(input, spec);
                    for (var fs = 0; fs < FreqOsr; fs++)
                        for (var bin = minBin; bin < maxBin; bin++)
                        {
                            var c = spec[bin * FreqOsr + fs]; var mag2 = c.Real * c.Real + c.Imaginary * c.Imaginary;
                            var db = 10 * Math.Log10(1e-12 + mag2); var scaled = (int)(2 * db + 240);
                            wf.Mag[offset++] = (byte)(scaled < 0 ? 0 : scaled > 255 ? 255 : scaled);
                        }
                }
                pos += block; wf.NumBlocks++;
            }
            return wf;
        }

        // ------------------------------------------------------------------ candidates

        public readonly record struct Candidate(int Score, int TimeOffset, int TimeSub, int FreqSub, int FreqOffset);

        private int CandMag(Waterfall wf, Candidate c)
        {
            var o = c.TimeOffset; o = o * wf.TimeOsr + c.TimeSub; o = o * wf.FreqOsr + c.FreqSub; o = o * wf.NumBins + c.FreqOffset; return o;
        }

        private int SyncScore(Waterfall wf, Candidate c)
        {
            var score = 0; var num = 0; var origin = CandMag(wf, c); var stride = wf.BlockStride; var mag = wf.Mag;
            for (var m = 0; m < _numSync; m++)
                for (var k = 0; k < _lengthSync; k++)
                {
                    var block = Protocol.IsEight() ? _syncOffset * m + k : 1 + _syncOffset * m + k;
                    var abs = c.TimeOffset + block;
                    if (abs < 0) continue; if (abs >= wf.NumBlocks) break;
                    var p = origin + block * stride; var sm = Protocol.IsEight() ? Protocol.Costas8()[k] : Protocol.Costas4()[m][k];
                    var top = _tones - 1;
                    if (sm > 0) { score += mag[p + sm] - mag[p + sm - 1]; num++; }
                    if (sm < top) { score += mag[p + sm] - mag[p + sm + 1]; num++; }
                    if (k > 0 && abs > 0) { score += mag[p + sm] - mag[p + sm - stride]; num++; }
                    if (k + 1 < _lengthSync && abs + 1 < wf.NumBlocks) { score += mag[p + sm] - mag[p + sm + stride]; num++; }
                }
            return num > 0 ? score / num : 0;
        }

        public List<Candidate> FindCandidates(Waterfall wf)
        {
            var list = new List<Candidate>();
            for (var ts = 0; ts < wf.TimeOsr; ts++)
                for (var fs = 0; fs < wf.FreqOsr; fs++)
                    for (var to = Protocol is FtxProtocol.Ft2 or FtxProtocol.Lq2 ? -20 : -10; to < (Protocol is FtxProtocol.Ft2 or FtxProtocol.Lq2 ? 40 : 20); to++)
                        for (var fo = 0; fo + _tones - 1 < wf.NumBins; fo++)
                        {
                            var c = new Candidate(0, to, ts, fs, fo); var sc = SyncScore(wf, c);
                            if (sc >= MinScore) list.Add(c with { Score = sc });
                        }
            return list.OrderByDescending(c => c.Score).Take(MaxCandidates).ToList();
        }

        // ------------------------------------------------------------------ soft symbols and decoding

        private float[] Likelihood(Waterfall wf, Candidate c)
        {
            var llr = new float[FtxCodec.N]; var origin = CandMag(wf, c); var stride = wf.BlockStride; var mag = wf.Mag;
            if (Protocol.IsEight())
            {
                var s2 = new float[8];
                for (var k = 0; k < 58; k++)
                {
                    var sym = k + (k < 29 ? 7 : 14); var bit = 3 * k; var block = c.TimeOffset + sym;
                    if (block < 0 || block >= wf.NumBlocks) continue;
                    var p = origin + sym * stride;
                    for (var j = 0; j < 8; j++) s2[j] = mag[p + FtxCodec.Ft8Gray[j]];
                    llr[bit] = Math.Max(Math.Max(s2[4], s2[5]), Math.Max(s2[6], s2[7])) - Math.Max(Math.Max(s2[0], s2[1]), Math.Max(s2[2], s2[3]));
                    llr[bit + 1] = Math.Max(Math.Max(s2[2], s2[3]), Math.Max(s2[6], s2[7])) - Math.Max(Math.Max(s2[0], s2[1]), Math.Max(s2[4], s2[5]));
                    llr[bit + 2] = Math.Max(Math.Max(s2[1], s2[3]), Math.Max(s2[5], s2[7])) - Math.Max(Math.Max(s2[0], s2[2]), Math.Max(s2[4], s2[6]));
                }
            }
            else
            {
                var s2 = new float[4];
                for (var k = 0; k < 87; k++)
                {
                    var sym = k + (k < 29 ? 5 : k < 58 ? 9 : 13); var bit = 2 * k; var block = c.TimeOffset + sym;
                    if (block < 0 || block >= wf.NumBlocks) continue;
                    var p = origin + sym * stride;
                    for (var j = 0; j < 4; j++) s2[j] = mag[p + FtxCodec.Ft4Gray[j]];
                    llr[bit] = Math.Max(s2[2], s2[3]) - Math.Max(s2[0], s2[1]);
                    llr[bit + 1] = Math.Max(s2[1], s2[3]) - Math.Max(s2[0], s2[2]);
                }
            }
            // normalise to a fixed spread (the factor found experimentally by ft8_lib)
            double sum = 0, sum2 = 0; foreach (var v in llr) { sum += v; sum2 += v * v; }
            var variance = (sum2 - sum * sum / FtxCodec.N) / FtxCodec.N;
            if (variance <= 1e-9) return llr;
            var f = (float)Math.Sqrt(24.0 / variance); for (var i = 0; i < llr.Length; i++) llr[i] *= f;
            return llr;
        }

        /// <summary>Tries one candidate; returns the 77 payload bits (10 bytes) or null.</summary>
        public byte[]? DecodeCandidate(Waterfall wf, Candidate c)
        {
            var llr = Likelihood(wf, c); var plain = new byte[FtxCodec.N];
            if (FtxCodec.BpDecode(llr, LdpcIterations, plain) > 0) return null;
            var a91 = new byte[12];
            for (var i = 0; i < FtxCodec.K; i++) if (plain[i] != 0) a91[i / 8] |= (byte)(0x80 >> (i % 8));
            var extracted = FtxCodec.ExtractCrc(a91);
            a91[9] &= 0xF8; a91[10] = 0;
            if (extracted != FtxCodec.Crc14(a91, 96 - 14)) return null;
            var payload = new byte[10];
            // the payload is the first 77 bits as sent (the CRC zero padding is not part of it)
            for (var i = 0; i < 77; i++) if (plain[i] != 0) payload[i / 8] |= (byte)(0x80 >> (i % 8));
            if (!Protocol.IsEight()) for (var i = 0; i < 10; i++) payload[i] ^= FtxCodec.Ft4Xor[i];
            return payload;
        }

        /// <summary>The plain version: one pass, soft decisions straight from the spectrogram (no fine search, no subtraction).</summary>
        public List<FtxDecode> DecodeCoarse(ReadOnlySpan<float> signal)
        {
            var wf = BuildWaterfall(signal); var cands = FindCandidates(wf);
            var results = new List<FtxDecode>(); var seen = new HashSet<string>();
            foreach (var c in cands)
            {
                var payload = DecodeCandidate(wf, c); if (payload == null) continue;
                var key = Convert.ToHexString(payload); if (!seen.Add(key)) continue;
                var freq = (wf.MinBin + c.FreqOffset + (double)c.FreqSub / wf.FreqOsr) / SymbolPeriod;
                var time = (c.TimeOffset + (double)c.TimeSub / wf.TimeOsr) * SymbolPeriod;
                if (!Describe(payload, out var kind, out var text, out _)) continue;
                results.Add(new FtxDecode(text, freq, time, c.Score * 0.5, payload, c.Score, kind));
            }
            return results;
        }

        // ------------------------------------------------------------------ the full decoder

        /// <summary>Number of times the slot is searched; after each pass the signals found are subtracted, so weaker ones below them can show up.</summary>
        public int Passes { get; set; } = int.Parse(Environment.GetEnvironmentVariable("FTX_PASSES") ?? "3");
        /// <summary>Amplitude fits per symbol when a decoded signal is subtracted (more windows follow the signal better) and the weight given to neighbouring windows.</summary>
        public int SubtractWindows { get; set; } = 1;
        public double SubtractSmoothing { get; set; } = 0.0;
        /// <summary>Worker threads for the candidates of a pass (half of the cores by default, so that the rest of the program keeps running smoothly).</summary>
        public int MaxThreads { get; set; } = Math.Max(1, Environment.ProcessorCount / 2);
        public bool UseOsd { get; set; } = true;
        /// <summary>Also run the ordered statistics decoder on the soft decisions after one and two rounds of belief propagation (as WSJT-X does).</summary>
        /// <summary>Candidates closer than this in frequency (and 0.2 s in time) are taken for one signal.</summary>
        public double ClusterHz { get; set; } = double.Parse(Environment.GetEnvironmentVariable("FTX_CLUSTER") ?? "2.0", System.Globalization.CultureInfo.InvariantCulture);
        public double OsdMinToneHits { get; set; } = double.Parse(Environment.GetEnvironmentVariable("FTX_MINHITS") ?? "0.6", System.Globalization.CultureInfo.InvariantCulture);
        /// <summary>Candidates with fewer matching synchronisation symbols (of 21, FT8) than this are dropped before decoding; 0 switches it off.</summary>
        public int MinSyncMatches { get; set; } = int.Parse(Environment.GetEnvironmentVariable("FTX_MINSYNC") ?? "7");
        /// <summary>Which of the soft decision variants found a message (diagnostics): belief propagation, ordered statistics on the variant itself, ordered statistics after belief propagation.</summary>
        public static readonly int[] VariantBpHits = new int[16], VariantOsdHits = new int[16], VariantAfterBpHits = new int[16];
        /// <summary>Diagnostics: ticks spent per stage (0 waterfall+candidates, 1 extract+sync search, 2 soft decisions, 3 belief propagation, 4 OSD on variants, 5 OSD after BP, 6 refine+subtract).</summary>
        public static readonly long[] StageTicks = new long[8];
        private static void Add(int stage, long since) => System.Threading.Interlocked.Add(ref StageTicks[stage], System.Diagnostics.Stopwatch.GetTimestamp() - since);
        /// <summary>Cut each candidate out of one spectrum of the whole recording (fast) instead of filtering it in the time domain.</summary>
        public bool FastExtract { get; set; } = Environment.GetEnvironmentVariable("FTX_FASTEXT") != "0";
        /// <summary>Also try the soft decisions normalised bit by bit (WSJT-X's fourth set).</summary>
        public bool RatioVariant { get; set; } = Environment.GetEnvironmentVariable("FTX_RATIO") != "0";
        public bool RatioMulti { get; set; } = Environment.GetEnvironmentVariable("FTX_RATIO2") == "1";
        public bool RetryOffsets { get; set; } = Environment.GetEnvironmentVariable("FTX_RETRY") != "0";
        public int RetryMinSync { get; set; } = int.Parse(Environment.GetEnvironmentVariable("FTX_RETRYSYNC") ?? "11");
        public bool PruneVariants { get; set; } = Environment.GetEnvironmentVariable("FTX_PRUNE") != "0";
        public bool KnownToneAlign { get; set; } = Environment.GetEnvironmentVariable("FTX_KNOWN") != "0";
        public int BpOsdMaxErrors { get; set; } = int.Parse(Environment.GetEnvironmentVariable("FTX_BPERR") ?? "26");
        public bool BpOsdInputs { get; set; } = Environment.GetEnvironmentVariable("FTX_BPOSD") != "0";
        /// <summary>Tells whether a callsign (a prefix is enough) can exist; used to reject the odd false decode that the ordered statistics decoder lets through. Null = no check.</summary>
        public Func<string, bool>? CallsignValidator { get; set; }
        /// <summary>Of the 21 (FT8) synchronisation symbols, how many must have the right strongest tone for a message found by the ordered statistics decoder to be accepted.</summary>
        public int OsdMinSyncMatches { get; set; } = 11;
        /// <summary>The station's own callsign: messages addressed to it are looked for with that knowledge (a-priori decoding), which reaches a few dB deeper.</summary>
        public string? MyCall { get; set; }
        public int ApVariants { get; set; } = int.Parse(Environment.GetEnvironmentVariable("FTX_APV") ?? "2");
        public bool UseAp { get; set; } = Environment.GetEnvironmentVariable("FTX_AP") != "0";
        /// <summary>Ordered statistics decoding flips every one of the 91 reliable bits and every pair among this many of the least reliable.</summary>
        public int OsdPairs { get; set; } = int.Parse(Environment.GetEnvironmentVariable("FTX_OSDP") ?? "91");

        private sealed record Found(FtxDecode Decode, byte[] Tones, double F0, double Start, bool FromOsd);
        private readonly record struct Sig(FtxDecode Decode, double Power, bool FromOsd);

        /// <summary>Decodes everything it can find in one slot of audio (12 kHz, -1..1).</summary>
        public List<FtxDecode> Decode(ReadOnlySpan<float> signal)
        {
            var x = signal.ToArray(); var fine = new FtxFine(Protocol, SampleRate) { SubWindows = SubtractWindows, SmoothSide = SubtractSmoothing };
            var results = new List<Sig>(); var seen = new HashSet<string>(); var gate = new object();
            for (var pass = 0; pass < Passes; pass++)
            {
                var tw = System.Diagnostics.Stopwatch.GetTimestamp(); var wf = BuildWaterfall(x); var cands = Cluster(wf, FindCandidates(wf)); var sp = FastExtract ? fine.Analyse(x) : null; Add(0, tw); var found = new List<Found>();
                System.Threading.Tasks.Parallel.ForEach(cands, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = MaxThreads }, c =>
                {
                    var f = TryCandidate(x, wf, c, fine, sp); if (f == null) return;
                    lock (gate) { if (!seen.Add(Convert.ToHexString(f.Decode.Payload))) return; found.Add(f); }
                });
                if (found.Count == 0) break;
                foreach (var f in found) { var ts = System.Diagnostics.Stopwatch.GetTimestamp(); var power = fine.Subtract(x, f.Tones, f.F0, f.Start); Add(6, ts); results.Add(new Sig(f.Decode, power, f.FromOsd)); }
            }
            // signal to noise ratio against the noise density measured on what is left after the subtraction (as WSJT-X, in a 2500 Hz bandwidth)
            var psd = results.Count > 0 ? NoiseDensity(x) : null;
            return results.Select(r =>
            {
                if (psd == null) return r.Decode;
                var centre = r.Decode.FrequencyHz + (fine.Tones - 1) / 2.0 * fine.ToneSpacing; var n0 = psd(centre);
                // the amplitude fitted to a symbol also contains a little noise: N0 * fs / (2 * samples per symbol) of power
                var bias = n0 * SampleRate / (2 * SymbolPeriod * SampleRate); var power = Math.Max(r.Power - bias, r.Power * 0.05);
                var snr = 10 * Math.Log10(Math.Max(power, 1e-20) / (Math.Max(n0, 1e-20) * 2500));
                return r.Decode with { SnrDb = snr };
            }).OrderBy(r => r.FrequencyHz).ToList();
        }

        /// <summary>Noise power density (per Hz) around a frequency: the median of an averaged periodogram of the audio over a +-120 Hz window, which signals still in the audio hardly move.</summary>
        private Func<double, double> NoiseDensity(float[] x)
        {
            const int Nfft = 4096; var fft = new MixedFft(Nfft); var win = new double[Nfft]; double w2 = 0;
            for (var i = 0; i < Nfft; i++) { win[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / Nfft); w2 += win[i] * win[i]; }
            var avg = new double[Nfft / 2 + 1]; var segs = 0; var input = new Complex[Nfft]; var spec = new Complex[Nfft];
            for (var at = 0; at + Nfft <= x.Length; at += Nfft / 2)
            {
                for (var i = 0; i < Nfft; i++) input[i] = new Complex(x[at + i] * win[i], 0);
                fft.Forward(input, spec);
                for (var k = 0; k < avg.Length; k++) avg[k] += spec[k].Real * spec[k].Real + spec[k].Imaginary * spec[k].Imaginary;
                segs++;
            }
            if (segs == 0) return _ => 1e-12;
            var density = new double[avg.Length]; for (var k = 0; k < avg.Length; k++) density[k] = 2 * avg[k] / segs / (w2 * SampleRate);      // one-sided power per Hz
            var binHz = (double)SampleRate / Nfft;
            return f =>
            {
                var c = (int)Math.Round(f / binHz); var half = (int)(120 / binHz); var from = Math.Max(1, c - half); var to = Math.Min(density.Length - 2, c + half);
                if (to <= from) return density[Math.Clamp(c, 0, density.Length - 1)];
                var v = new double[to - from + 1]; Array.Copy(density, from, v, 0, v.Length); Array.Sort(v); return v[v.Length / 2];
            };
        }

        private (double Freq, double Start) Coarse(Waterfall wf, Candidate c)
        {
            var f = (wf.MinBin + c.FreqOffset + (double)c.FreqSub / wf.FreqOsr) / SymbolPeriod;
            var t = (c.TimeOffset + (double)c.TimeSub / wf.TimeOsr) * SymbolPeriod - SymbolPeriod;        // the block time is one symbol after the true start of the signal
            return (f, t);
        }

        // candidates of one signal (neighbouring bins and subblocks) are kept once, the best scoring
        private List<Candidate> Cluster(Waterfall wf, List<Candidate> list)
        {
            var kept = new List<Candidate>();
            foreach (var c in list)
            {
                var (f, t) = Coarse(wf, c); var dup = false;
                foreach (var k in kept) { var (kf, kt) = Coarse(wf, k); if (Math.Abs(kf - f) < ClusterHz && Math.Abs(kt - t) < 0.2) { dup = true; break; } }
                if (!dup) kept.Add(c);
            }
            return kept;
        }

        private byte[]? PayloadFromBits(byte[] plain)
        {
            var a91 = new byte[12];
            for (var i = 0; i < FtxCodec.K; i++) if (plain[i] != 0) a91[i / 8] |= (byte)(0x80 >> (i % 8));
            var extracted = FtxCodec.ExtractCrc(a91); a91[9] &= 0xF8; a91[10] = 0;
            if (extracted != FtxCodec.Crc14(a91, 96 - 14)) return null;
            var payload = new byte[10]; for (var i = 0; i < 77; i++) if (plain[i] != 0) payload[i / 8] |= (byte)(0x80 >> (i % 8));
            if (!Protocol.IsEight()) for (var i = 0; i < 10; i++) payload[i] ^= FtxCodec.Ft4Xor[i];
            return payload;
        }

        public static Action<string>? Trace;
        public bool SearchScale { get; set; } = Environment.GetEnvironmentVariable("FTX_SCALE") != "0";
        public bool ApForFt4 { get; set; } = Environment.GetEnvironmentVariable("FTX_APFT4") != "0";
        public int CoherentMinSync { get; set; } = int.Parse(Environment.GetEnvironmentVariable("FTX_COHMIN") ?? "10");
        /// <summary>Synchronisation by coherent correlation of the 7 symbol arrays (as WSJT-X) instead of per-symbol energies: a much better frequency and time estimate for weak signals.</summary>
        public bool CoherentSync { get; set; } = Environment.GetEnvironmentVariable("FTX_COHSYNC") == "1";
        /// <summary>For FT4 and FT2 the coherent estimate replaces the energy one (measured on synthetic signals: about 1 dB of sensitivity); for FT8 it is an additional attempt that is off by default (no gain on 69 real recordings, more time).</summary>
        public bool CoherentReplaces { get; set; } = Environment.GetEnvironmentVariable("FTX_COHREPL") != "0";
        private List<(int Bit, byte Value)[]>? _ap;
        private IEnumerable<(int Bit, byte Value)[]> ApHypotheses()
        {
            if (_ap != null) return _ap;
            var l = new List<(int, byte)[]>();
            void Add(ulong n28)
            {
                var h = new List<(int, byte)>();
                for (var i = 0; i < 28; i++) h.Add((i, (byte)((n28 >> (27 - i)) & 1)));
                h.Add((28, 0));                                   // not /R
                h.Add((74, 0)); h.Add((75, 0)); h.Add((76, 1));   // message type 1
                l.Add(h.ToArray());
            }
            Add(FtxMessage.Pack28Call("CQ"));
            if (!string.IsNullOrWhiteSpace(MyCall)) { try { Add(FtxMessage.Pack28Call(MyCall.Trim().ToUpperInvariant())); } catch { /* a callsign the 28 bit code cannot hold */ } }
            _ap = l; return l;
        }

        // a message that only the ordered statistics decoder found must be of a common type and made of callsigns that can exist
        private bool PlausibleFromOsd(string kind, string text)
        {
            if (kind != "std" && kind != "nonstd" && kind != "dxped") return false;
            if (CallsignValidator == null) return true;
            foreach (var raw in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var t = raw.Trim('<', '>'); if (t.Length == 0 || t == "..." || t == "CQ" || t == "DE" || t == "QRZ" || t == "R" || t == "RRR" || t == "RR73" || t == "73" || t == "RR73;") continue;
                if (t.Length == 4 && char.IsLetter(t[0]) && char.IsLetter(t[1]) && char.IsDigit(t[2]) && char.IsDigit(t[3])) continue;                         // a grid
                if ((t[0] == '+' || t[0] == '-' || t[0] == 'R') && t.Length >= 2 && (char.IsDigit(t[^1]))) continue;                                           // a report
                if (t.Length == 3 && char.IsDigit(t[2]) && char.IsLetter(t[0]) && t[0] != 'R' ) { /* three letters: a CQ modifier such as DX, or a call: let the validator decide */ }
                if (t.Length <= 3 && t.All(char.IsLetter)) continue;                                                                                           // CQ DX, CQ JA
                var call = t.EndsWith("/R") || t.EndsWith("/P") ? t[..^2] : t;
                if (!CallsignValidator(call)) return false;
            }
            return true;
        }

        /// <summary>The words of a decoded payload; false when an LQ payload is not a message.</summary>
        private bool Describe(byte[] payload, out string kind, out string text, out IReadOnlyList<string> calls)
        {
            calls = Array.Empty<string>();
            if (!Protocol.IsLq())
            {
                kind = FtxMessage.Kind(payload);
                text = FtxMessage.Unpack(payload, Hash) ?? $"[{kind}] " + Convert.ToHexString(payload);
                return true;
            }
            LqMessage.Decoded? m;
            lock (LqCalls) m = LqMessage.Unpack(payload, LqCalls);
            kind = m?.Type.ToString() ?? ""; text = m?.Text ?? "";
            if (m == null || text.Length == 0) return false;
            calls = m.Calls;
            return true;
        }

        /// <summary>Callsigns heard by this decoder (or given to it), to write out those that LQ messages carry as a hash.</summary>
        public HashSet<string> LqCalls { get; set; } = new();

        // a message only the ordered statistics decoder found must name callsigns that can exist
        private bool PlausibleLq(IReadOnlyList<string> calls) =>
            calls.Count > 0 && (CallsignValidator == null || calls.All(c => CallsignValidator(c.EndsWith("/P") ? c[..^2] : c)));

        private Found? TryCandidate(float[] x, Waterfall wf, Candidate cand, FtxFine fine, FtxFine.Spectrum? sp)
        {
            var tq = System.Diagnostics.Stopwatch.GetTimestamp();
            var (f0, start0) = Coarse(wf, cand);
            var payload = DecodeCandidate(wf, cand); float[]? rawLlr = null;
            // baseband around the signal; the nominal first symbol sits 0.2 s after the start of the extraction
            var rate = fine.BasebandRate; var tonesCentre = (fine.Tones - 1) / 2.0 * fine.ToneSpacing; var fc = f0 + tonesCentre;
            var lead = 0.2; var startSample = (int)Math.Round((start0 - lead) * SampleRate);
            var count = (int)Math.Ceiling(((fine.Symbols + 1) * SymbolPeriod + 2 * lead) * rate);
            Complex[] y;
            if (sp != null)
            {
                startSample = (int)Math.Floor(startSample / (double)fine.Decim) * fine.Decim; fc = fine.Snap(sp, fc);       // the cut-out starts on a baseband sample and is centred on a bin of the spectrum
                y = fine.ExtractFast(sp, fc, startSample, count);
            }
            else y = fine.Extract(x, fc, startSample, count);
            var m0 = (int)Math.Round((start0 - startSample / (double)SampleRate) * rate);
            var maxShift = (int)Math.Round(Math.Min(0.08, 1.7 * SymbolPeriod) * rate);
            var replace = !Protocol.IsEight() && CoherentReplaces;
            var sc = SearchScale ? fine.ToneSpacing / 6.25 : 1.0;      // the search ranges are those of FT8 (6.25 Hz tone spacing), scaled to the mode: with a wider spacing the candidates sit further from the signal
            var s1 = replace ? fine.SearchSyncCoherent(y, m0, maxShift, 3.0 * sc, 0.5 * sc) : fine.SearchSync(y, m0, maxShift, 3.0 * sc, 0.5 * sc); var s2 = replace ? fine.SearchSyncCoherent(y, m0 + s1.Shift, 1, 0.5 * sc, 0.1 * sc, s1.DfHz) : fine.SearchSync(y, m0 + s1.Shift, 1, 0.5 * sc, 0.1 * sc, s1.DfHz);
            var shift = s1.Shift + s2.Shift; var df = s2.DfHz;
            var m = m0 + shift; var tone0 = -tonesCentre + df; var fromOsd = false;
            // the alignments to try: the one from the energies of the synchronisation symbols and, for FT8, the one from coherent correlation (a much better estimate for a weak signal; they differ when the signal is weak)
            var lastMatches = 0; var legacyM = m; var legacyTone0 = tone0;
            for (var ai = 0; ai < 2 && payload == null; ai++)
            {
            if (ai == 0) { m = legacyM; tone0 = legacyTone0; }
            else
            {
                if (!Protocol.IsEight() || !CoherentSync || lastMatches < CoherentMinSync) break;
                var k1 = fine.SearchSyncCoherent(y, legacyM, 3, 1.0, 0.25, legacyTone0 + tonesCentre); var k2 = fine.SearchSyncCoherent(y, legacyM + k1.Shift, 1, 0.25, 0.1, k1.DfHz);
                var mk = legacyM + k1.Shift + k2.Shift; var tk = -tonesCentre + k2.DfHz;
                if (mk == legacyM && Math.Abs(tk - legacyTone0) < 0.15) break;
                m = mk; tone0 = tk;
            }
            lastMatches = 0;
            var offsets = new[] { 0.0, -0.5, 0.5, -1.0, 1.0 }; var tone0Base = tone0;
            for (var attempt = 0; attempt < offsets.Length && payload == null; attempt++)
            {
                if (attempt > 0 && (!RetryOffsets || lastMatches < RetryMinSync)) break;
                tone0 = tone0Base + offsets[attempt];
                Add(1, tq); tq = System.Diagnostics.Stopwatch.GetTimestamp();
                var c = fine.Amplitudes(y, m, 0, tone0); var plain = new byte[FtxCodec.N];
                // as WSJT-X: with 6 or fewer of the 21 synchronisation symbols matching there is no signal worth the effort of decoding
                lastMatches = fine.SyncMatches(c);
                if (Protocol.IsEight() && MinSyncMatches > 0 && lastMatches < MinSyncMatches) { Trace?.Invoke(FormattableString.Invariant($"cand f {f0:0.0} t {start0:0.00} sync {lastMatches} < min: dropped")); if (ai == 1 || !CoherentSync || !Protocol.IsEight()) return null; break; }
                var variants = new List<float[]>();
                foreach (var nsym in new[] { 1, 2, 3 }) { variants.Add(fine.Llr(c, nsym)); variants.Add(fine.LlrExact(c, nsym)); }
                if (RatioVariant) { variants.Add(fine.LlrRatio(c)); if (RatioMulti) { variants.Add(fine.LlrRatio(c, 2)); variants.Add(fine.LlrRatio(c, 3)); } }
                // an interferer can make a few symbols wrong with more confidence than the good ones have: the same soft decisions with their size limited
                var basic = variants[0]; rawLlr = basic;
                foreach (var clip in new[] { 2f, 1.5f, 3f }) variants.Add(basic.Select(v => Math.Clamp(v, -clip, clip)).ToArray());
                Add(2, tq); tq = System.Diagnostics.Stopwatch.GetTimestamp();
                // the variants that hardly ever find anything the others do not (measured on 69 real recordings) are left out: they cost time on every candidate
                if (PruneVariants && !RatioMulti && variants.Count == 10) { foreach (var drop in new[] { 9, 8, 5, 3 }) variants.RemoveAt(drop); }
                var afterBp = new List<(float[] Llr, int Variant)>();
                for (var v = 0; v < variants.Count; v++)
                {
                    var saved = new[] { new float[FtxCodec.N], new float[FtxCodec.N] };
                    if (FtxCodec.BpDecode(variants[v], LdpcIterations, plain, saved) == 0) { payload = PayloadFromBits(plain); if (payload != null) { System.Threading.Interlocked.Increment(ref VariantBpHits[v]); break; } }
                    if (BpOsdInputs) foreach (var s in saved) if (s.Any(q => q != 0)) afterBp.Add((s, v));
                }
                Add(3, tq); tq = System.Diagnostics.Stopwatch.GetTimestamp();
                if (payload == null && UseOsd)
                {
                    for (var v = 0; v < variants.Count; v++)
                    {
                        var bits = FtxOsd.Decode(variants[v], OsdPairs, out _);
                        if (bits != null) { payload = PayloadFromBits(bits); if (payload != null) { fromOsd = true; System.Threading.Interlocked.Increment(ref VariantOsdHits[v]); break; } }
                    }
                    // on the soft decisions after belief propagation a wrong codeword is easier to find too: it must stay close to what was really received
                    if (payload == null)
                        foreach (var (llr, v) in afterBp)
                        {
                            var bits = FtxOsd.Decode(llr, OsdPairs, out _);
                            if (bits == null) continue;
                            var ber = 0; for (var i = 0; i < FtxCodec.N; i++) if ((bits[i] != 0) != (variants[0][i] > 0)) ber++;
                            if (ber > BpOsdMaxErrors) continue;
                            payload = PayloadFromBits(bits); if (payload != null) { fromOsd = true; System.Threading.Interlocked.Increment(ref VariantAfterBpHits[v]); break; }
                        }
                }
                Add(4, tq);
                if (payload == null && UseAp && !Protocol.IsLq() && (Protocol == FtxProtocol.Ft8 || ApForFt4))
                {
                    // a-priori decoding: the first call is CQ (or the station's own call), a type 1 message: those 32 bits are taken as known
                    foreach (var hyp in ApHypotheses())
                        foreach (var basicLlr in variants.Take(ApVariants))
                        {
                            var max = basicLlr.Max(Math.Abs); var forced = (float[])basicLlr.Clone(); var mag = 1.5f * max;
                            foreach (var (idx, bit0) in hyp) { var bit = Protocol.IsEight() ? bit0 : (byte)(bit0 ^ ((FtxCodec.Ft4Xor[idx / 8] >> (7 - idx % 8)) & 1)); forced[idx] = bit != 0 ? mag : -mag; }
                            var bits = FtxCodec.BpDecode(forced, LdpcIterations, plain) == 0 ? plain : FtxOsd.Decode(forced, OsdPairs, out _);
                            if (bits == null) continue;
                            var ber = 0; for (var i = 0; i < FtxCodec.N; i++) if ((bits[i] != 0) != (basicLlr[i] > 0)) ber++;
                            if (ber > FtxOsd.MaxHardErrors) continue;
                            payload = PayloadFromBits(bits); if (payload != null) { fromOsd = true; break; }
                        }
                }
            }
            }
            Trace?.Invoke(FormattableString.Invariant($"cand f {f0:0.0} t {start0:0.00} score {cand.Score} sync {lastMatches} shift {shift} df {df:0.00} -> {(payload == null ? "no decode" : "decoded")}"));
            if (payload == null) return null;
            var tones = FtxCodec.Tones(payload, Protocol); tq = System.Diagnostics.Stopwatch.GetTimestamp();
            if (KnownToneAlign)
            {
                // the message is known now: align on every symbol, not just the synchronisation ones (a weak signal can be decoded with an alignment that is a little off, and then it is not subtracted well)
                var k1 = fine.SearchKnown(y, tones, m, (int)Math.Round(Math.Min(0.04, SymbolPeriod) * rate), 3.0, 0.5, tone0 + tonesCentre);
                var k2 = fine.SearchKnown(y, tones, m + k1.Shift, 1, 0.5, 0.1, k1.DfHz);
                m += k1.Shift + k2.Shift; tone0 = k2.DfHz - tonesCentre;
            }
            var (t0, fz) = fine.RefineKnown(y, tones, m / rate, tone0);
            var amps = fine.Amplitudes(y, (int)Math.Round(t0 * rate), t0 - Math.Round(t0 * rate) / rate, fz);
            var snr = fine.Snr(amps, tones);
            if (fromOsd)
            {
                // below the weakest signal the mode can carry a codeword found in the noise is far more likely than a real signal
                if (snr < Protocol switch { FtxProtocol.Ft8 or FtxProtocol.Lq8 => -26, FtxProtocol.Lq16 => -29, FtxProtocol.Ft4 or FtxProtocol.Lq4 => -22, _ => -18 }) return null;
                var matches = fine.SyncMatches(amps, out var present); var need = (Protocol.IsEight() ? OsdMinSyncMatches : OsdMinSyncMatches - 4) * present / (Protocol.IsEight() ? 21.0 : 16.0);
                if (matches < Math.Floor(need) || present < 8) return null;
            }
            var startAbs = startSample / (double)SampleRate + t0; var freqAbs = fc + fz;
            if (!Describe(payload, out var kind, out var text, out var lqCalls)) return null;
            if (fromOsd && (Protocol.IsLq() ? !PlausibleLq(lqCalls) : !PlausibleFromOsd(kind, text))) return null;
            var code = FtxCodec.Encode174(FtxCodec.AddCrc(Protocol.IsEight() ? payload : payload.Select((b, i) => (byte)(b ^ FtxCodec.Ft4Xor[i])).ToArray()));
            var rawErrors = 0; if (rawLlr != null) for (var i = 0; i < FtxCodec.N; i++) if ((code[i] != 0) != (rawLlr[i] > 0)) rawErrors++;
            var hits = 0; for (var sy = 0; sy < amps.Length; sy++) { var b = 0; for (var k = 1; k < amps[sy].Length; k++) if (amps[sy][k].Magnitude > amps[sy][b].Magnitude) b = k; if (b == tones[sy]) hits++; }
            // a codeword the ordered statistics decoder found in noise rarely has its tones on the strongest bins: measured on 69 real recordings, none of the 22 messages below 0.6 was confirmed by WSJT-X
            if (fromOsd && Protocol.IsEight() && hits < OsdMinToneHits * amps.Length) return null;
            var syncMatches = fine.SyncMatches(amps);
            if (lqCalls.Count > 0) lock (LqCalls) foreach (var c in lqCalls) LqCalls.Add(c);
            Add(5, tq);
            return new Found(new FtxDecode(text, freqAbs, startAbs, snr, payload, cand.Score, kind, fromOsd, rawErrors, syncMatches, hits / (double)amps.Length), tones, freqAbs, startAbs, fromOsd);
        }
    }
}
