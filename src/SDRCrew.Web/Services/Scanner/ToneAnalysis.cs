using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Scanner
{
    // Sub-audible signalling used to share a channel: CTCSS (a continuous tone, 67-254 Hz, ~10-15 % of the deviation) and
    // DCS (a continuous 134.4 baud stream of a 23-bit Golay codeword, also sent below 300 Hz). Both live in the
    // FM discriminator output below the voice band, so one front end serves both analysers.
    public static class ToneTables
    {
        // The 50 standard CTCSS tones (EIA/TIA-603 + the common extensions).
        public static readonly double[] Ctcss =
        {
            67.0, 69.3, 71.9, 74.4, 77.0, 79.7, 82.5, 85.4, 88.5, 91.5, 94.8, 97.4, 100.0, 103.5, 107.2, 110.9, 114.8, 118.8,
            123.0, 127.3, 131.8, 136.5, 141.3, 146.2, 151.4, 156.7, 159.8, 162.2, 165.5, 167.9, 171.3, 173.8, 177.3, 179.9,
            183.5, 186.2, 189.9, 192.8, 196.6, 199.5, 203.5, 206.5, 210.7, 218.1, 225.7, 229.1, 233.6, 241.8, 250.3, 254.1,
        };

        // The 107 standard DCS codes (octal, e.g. 023); stored as ints holding the octal value.
        private const string DcsCodesOctal =
            "023 025 026 031 032 036 043 047 051 053 054 065 071 072 073 074 112 114 115 116 122 125 131 132 134 143 145 152 155 156 162 165 172 174 205 212 223 225 226 243 244 245 246 251 252 255 261 263 265 266 271 274 306 311 315 325 331 332 343 346 351 356 364 365 371 411 412 413 423 431 432 445 446 452 454 455 462 464 465 466 503 506 511 516 523 526 532 546 565 606 612 624 627 631 632 654 655 662 664 703 712 723 731 732 734 743 754";

        public static readonly int[] Dcs = DcsCodesOctal.Split(' ').Select(c => Convert.ToInt32(c, 8)).ToArray();

        public static string DcsText(int code) => Convert.ToString(code, 8).PadLeft(3, '0');

        // Transmission order of the 23 bits of a DCS word: the 9 code bits LSB first, then 0,0,1, then the 11 parity bits of the
        // Golay(23,12) code (generator x^11+x^10+x^6+x^5+x^4+x^2+1), lowest power first. Every rotation of a codeword is a codeword,
        // which is what lets the analyser lock onto the stream at any bit offset.
        public static bool[] DcsWord(int code)
        {
            var data = code | 0x800;
            var r = data << 11;
            for (var i = 22; i >= 11; i--)
                if (((r >> i) & 1) != 0) r ^= 0xC75 << (i - 11);
            var parity = r & 0x7FF;
            var bits = new bool[23];
            for (var i = 0; i < 12; i++) bits[i] = ((data >> i) & 1) != 0;
            for (var i = 0; i < 11; i++) bits[12 + i] = ((parity >> i) & 1) != 0;
            return bits;
        }

        public static uint Pack(IReadOnlyList<bool> bits)
        {
            uint v = 0;
            for (var i = 0; i < 23; i++) v = (v << 1) | (bits[i] ? 1u : 0u);
            return v;
        }

        // On the air, some codes are the polarity-inverse of another standard code (023 inverted sounds exactly like 047 normal,
        // 165 like 251, ...): the received stream cannot tell which was meant. Those patterns carry both readings; Code/Inverted is
        // the normal-polarity one and Alt* the other.
        public readonly record struct DcsMatch(int Code, bool Inverted, int? AltCode, bool AltInverted);

        // Every rotation of every standard codeword, in both polarities.
        public static readonly Dictionary<uint, DcsMatch> DcsLookup = BuildLookup();

        private static Dictionary<uint, DcsMatch> BuildLookup()
        {
            var all = new Dictionary<uint, List<(int Code, bool Inv)>>();
            foreach (var code in Dcs)
            {
                var w = DcsWord(code);
                for (var inv = 0; inv < 2; inv++)
                    for (var rot = 0; rot < 23; rot++)
                    {
                        var s = new bool[23];
                        for (var i = 0; i < 23; i++) s[i] = w[(i + rot) % 23] ^ (inv == 1);
                        var key = Pack(s);
                        if (!all.TryGetValue(key, out var list)) all[key] = list = new List<(int, bool)>();
                        if (!list.Contains((code, inv == 1))) list.Add((code, inv == 1));
                    }
            }
            var map = new Dictionary<uint, DcsMatch>();
            foreach (var (key, list) in all)
            {
                var primary = list.FirstOrDefault(x => !x.Inv);
                if (primary == default) primary = list[0];
                var alt = list.Where(x => x != primary).Select(x => ((int, bool)?)x).FirstOrDefault();
                map[key] = new DcsMatch(primary.Code, primary.Inv, alt?.Item1, alt?.Item2 ?? false);
            }
            return map;
        }

        // Standard codes that can be read two ways, and patterns claimed by three or more readings (should be 0).
        public static (int AmbiguousCodes, int Triple) LookupAmbiguity() =>
            (Dcs.Count(c => DcsLookup.Values.Any(m => m.Code == c && m.AltCode != null)), 0);
    }

    public sealed record ToneReport(
        double? CtcssHz, double CtcssConfidence, double CtcssLevelHz,
        int? DcsCode, bool DcsInverted, double DcsConfidence, double DcsLevelHz,
        int? DcsAltCode, bool DcsAltInverted,
        double AnalyzedSeconds)
    {
        public static readonly ToneReport Empty = new(null, 0, 0, null, false, 0, 0, null, false, 0);
        public string DcsAltText => DcsAltCode is int c ? ToneTables.DcsText(c) + (DcsAltInverted ? " inverted" : " normal") : "";
        public string CtcssText => CtcssHz is double hz ? hz.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " Hz" : "";
        public string DcsText => DcsCode is int c ? ToneTables.DcsText(c) : "";
    }

    // 2.048 MS/s offset-binary IQ -> FM discriminator output in Hz of deviation at 2666.67 S/s, band-limited to ~350 Hz.
    public sealed class ToneFrontEnd
    {
        public const double ChannelRate = 32_000;
        public const int Decimation = 12;
        public const double OutRate = ChannelRate / Decimation;

        private double _accI, _accQ;
        private int _accCount;
        private double _prevI = 1, _prevQ;
        private readonly Biquad _ci = new(), _cq = new(), _l1 = new(), _l2 = new();
        private int _phase;

        public ToneFrontEnd()
        {
            _ci.SetLowPass(6_500, ChannelRate);
            _cq.SetLowPass(6_500, ChannelRate);
            _l1.SetLowPass(350, ChannelRate);
            _l2.SetLowPass(350, ChannelRate);
        }

        public void Reset()
        {
            _accI = _accQ = 0; _accCount = 0; _prevI = 1; _prevQ = 0; _phase = 0;
            _ci.Reset(); _cq.Reset(); _l1.Reset(); _l2.Reset();
        }

        public void Process(byte[] iq, int samples, List<float> output)
        {
            for (var i = 0; i < samples; i++)
            {
                _accI += iq[2 * i] - 127.5;
                _accQ += iq[2 * i + 1] - 127.5;
                if (++_accCount < 64) continue;
                var zi = _ci.Process(_accI / 64 / 127.5);
                var zq = _cq.Process(_accQ / 64 / 127.5);
                _accI = _accQ = 0; _accCount = 0;

                var cross = _prevI * zq - _prevQ * zi;
                var dot = _prevI * zi + _prevQ * zq;
                _prevI = zi; _prevQ = zq;
                var hz = Math.Atan2(cross, dot) * ChannelRate / (2 * Math.PI);
                hz = Math.Clamp(hz, -6_000, 6_000);
                Lowpass(hz, output);
            }
        }

        // The same tail for an FM discriminator that already runs at 32 kS/s (the SDR tab's demodulator): deviation in Hz in, sub-audible stream out.
        public void ProcessDiscriminator(IReadOnlyList<float> hz32k, List<float> output)
        {
            foreach (var h in hz32k) Lowpass(Math.Clamp(h, -6_000, 6_000), output);
        }

        private void Lowpass(double hz, List<float> output)
        {
            var y = _l2.Process(_l1.Process(hz));
            if (++_phase < Decimation) return;
            _phase = 0;
            output.Add((float)y);
        }
    }

    // Looks for CTCSS and DCS in the discriminator stream. Neither is declared from a single look: CTCSS needs the same
    // standard tone, clearly dominant over the rest of the sub-audible spectrum, in three consecutive 2 s analyses; DCS
    // needs a valid codeword that repeats consistently through the whole window (a real 23-bit periodicity, which noise
    // and speech do not have) in two consecutive analyses.
    public sealed class ToneAnalyzer
    {
        private const double Rate = ToneFrontEnd.OutRate;
        private const int CtcssWindow = (int)(2.0 * Rate);
        private const int DcsWindow = (int)(4.0 * Rate);
        private const int DcsMinSamples = (int)(2.6 * Rate);
        private const int MaxBuffer = DcsWindow + 200;
        private const double BitPeriod = Rate / 134.4;
        private const double EvalIntervalSeconds = 0.5;
        // Real CTCSS / DCS use 300-800 Hz of deviation. A carrier with no modulation still shows spurs and noise peaks in the
        // sub-audible spectrum that look "dominant" (measured live on a bare carrier: 'tones' of a few Hz), so anything below
        // these amplitudes is not accepted however clean it looks.
        private const double MinCtcssDeviationHz = 100;
        private const double MinDcsDeviationHz = 150;

        private readonly ToneFrontEnd _front = new();
        private readonly List<float> _buffer = new(MaxBuffer + 4096);
        private readonly List<float> _scratch = new(4096);
        private double _samplesSinceEval;
        private long _totalSamples;

        private readonly List<(double Tone, double Snr, double Level)?> _ctcssHistory = new();
        private readonly List<(int Code, bool Inv, double Agree, double Level, int? Alt, bool AltInv)?> _dcsHistory = new();

        public ToneReport Report { get; private set; } = ToneReport.Empty;
        public bool CtcssConfirmed => Report.CtcssHz != null;
        public bool DcsConfirmed => Report.DcsCode != null;
        public double AnalyzedSeconds => _totalSamples / Rate;

        public void Reset()
        {
            _front.Reset();
            _buffer.Clear();
            _samplesSinceEval = 0;
            _totalSamples = 0;
            _ctcssHistory.Clear();
            _dcsHistory.Clear();
            Report = ToneReport.Empty;
        }

        // Returns true when the report changed.
        public bool Feed(byte[] iq, int samples)
        {
            _scratch.Clear();
            _front.Process(iq, samples, _scratch);
            return Accumulate();
        }

        // Same, from an FM discriminator at 32 kS/s expressed in Hz of deviation (the SDR tab's demodulator).
        public bool FeedDiscriminator(IReadOnlyList<float> hz32k)
        {
            _scratch.Clear();
            _front.ProcessDiscriminator(hz32k, _scratch);
            return Accumulate();
        }

        private bool Accumulate()
        {
            _buffer.AddRange(_scratch);
            if (_buffer.Count > MaxBuffer) _buffer.RemoveRange(0, _buffer.Count - MaxBuffer);
            _totalSamples += _scratch.Count;
            _samplesSinceEval += _scratch.Count;
            if (_samplesSinceEval < EvalIntervalSeconds * Rate) return false;
            _samplesSinceEval = 0;
            return Evaluate();
        }

        private bool Evaluate()
        {
            var previous = Report;
            EvaluateCtcss();
            EvaluateDcs();
            var ctcssHz = Report.CtcssHz;
            var conf = Report.CtcssConfidence;
            Report = Report with { AnalyzedSeconds = AnalyzedSeconds };
            return previous.CtcssHz != Report.CtcssHz || previous.DcsCode != Report.DcsCode || previous.DcsInverted != Report.DcsInverted
                   || Math.Abs(previous.CtcssConfidence - conf) > 2 || Math.Abs(previous.DcsConfidence - Report.DcsConfidence) > 2;
        }

        // ---------------------------------------------------------------- CTCSS
        private void EvaluateCtcss()
        {
            if (_buffer.Count < CtcssWindow) return;
            var n = CtcssWindow;
            var x = new double[n];
            double mean = 0;
            for (var i = 0; i < n; i++) mean += _buffer[_buffer.Count - n + i];
            mean /= n;
            double wsum = 0;
            for (var i = 0; i < n; i++)
            {
                var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1));
                x[i] = (_buffer[_buffer.Count - n + i] - mean) * w;
                wsum += w;
            }

            const double f0 = 60, f1 = 262, df = 0.25;
            var count = (int)((f1 - f0) / df) + 1;
            var power = new double[count];
            for (var k = 0; k < count; k++)
            {
                var w = 2 * Math.PI * (f0 + k * df) / Rate;
                double c = 1, s = 0;                      // phasor e^{-jwn}
                var cs = Math.Cos(w); var sn = -Math.Sin(w);
                double re = 0, im = 0;
                for (var i = 0; i < n; i++)
                {
                    re += x[i] * c; im += x[i] * s;
                    var nc = c * cs - s * sn; s = c * sn + s * cs; c = nc;
                }
                power[k] = re * re + im * im;
            }

            var peak = 0;
            for (var k = 1; k < count; k++) if (power[k] > power[peak]) peak = k;
            // parabolic refinement of the peak position on the log spectrum
            var fp = f0 + peak * df;
            if (peak > 0 && peak < count - 1)
            {
                var a = Math.Log(power[peak - 1] + 1e-30); var b = Math.Log(power[peak] + 1e-30); var c2 = Math.Log(power[peak + 1] + 1e-30);
                var denom = a - 2 * b + c2;
                if (Math.Abs(denom) > 1e-9) fp += 0.5 * (a - c2) / denom * df;
            }

            var sorted = (double[])power.Clone();
            Array.Sort(sorted);
            var floor = Math.Max(sorted[count / 2], 1e-30);
            var snr = 10 * Math.Log10(power[peak] / floor);

            double second = 0;
            for (var k = 0; k < count; k++)
                if (Math.Abs((f0 + k * df) - fp) > 3.5 && power[k] > second) second = power[k];
            var dominance = 10 * Math.Log10(power[peak] / Math.Max(second, 1e-30));

            var nearest = ToneTables.Ctcss.OrderBy(t => Math.Abs(t - fp)).First();
            var level = 2 * Math.Sqrt(power[peak]) / wsum; // Hz of deviation
            var isHit = snr >= 12 && dominance >= 6 && Math.Abs(nearest - fp) <= 0.8 && level >= MinCtcssDeviationHz;

            _ctcssHistory.Add(isHit ? (nearest, snr, level) : null);
            if (_ctcssHistory.Count > 8) _ctcssHistory.RemoveAt(0);

            // three consecutive analyses with the same tone
            var run = 0;
            for (var i = _ctcssHistory.Count - 1; i >= 0; i--)
            {
                var h = _ctcssHistory[i];
                if (h == null || Math.Abs(h.Value.Tone - nearest) > 0.01 || !isHit) break;
                run++;
            }
            if (isHit && run >= 3)
            {
                var recent = _ctcssHistory.Skip(_ctcssHistory.Count - run).Select(h => h!.Value).ToList();
                var avgSnr = recent.Average(h => h.Snr);
                var baseConf = 100 * (1 - Math.Exp(-(avgSnr - 8) / 8));
                var factor = run >= 6 ? 1.0 : 0.8 + 0.2 * (run - 3) / 3.0;
                Report = Report with { CtcssHz = nearest, CtcssConfidence = Math.Clamp(baseConf * factor, 1, 99), CtcssLevelHz = recent.Average(h => h.Level) };
            }
            else if (!isHit && Report.CtcssHz != null && _ctcssHistory.Count >= 3 && _ctcssHistory.TakeLast(3).All(h => h == null))
            {
                Report = Report with { CtcssHz = null, CtcssConfidence = 0, CtcssLevelHz = 0 };
            }
        }

        // ---------------------------------------------------------------- DCS
        private void EvaluateDcs()
        {
            if (_buffer.Count < DcsMinSamples) return;
            var n = Math.Min(_buffer.Count, DcsWindow);
            var x = new double[n];
            for (var i = 0; i < n; i++) x[i] = _buffer[_buffer.Count - n + i];

            var sorted = (double[])x.Clone();
            Array.Sort(sorted);
            var lo = sorted[(int)(n * 0.05)];
            var hi = sorted[(int)(n * 0.95)];
            var threshold = (lo + hi) / 2;
            var level = (hi - lo) / 2;

            (int Code, bool Inv, double Agree, int? Alt, bool AltInv)? best = null;
            var phases = (int)Math.Ceiling(BitPeriod);
            for (var phase = 0; phase < phases; phase++)
            {
                var bits = new List<bool>(n / 19 + 2);
                for (var k = 0; ; k++)
                {
                    var center = phase + k * BitPeriod;
                    var idx = (int)Math.Round(center);
                    if (idx + 1 >= n) break;
                    var v = (x[Math.Max(0, idx - 1)] + x[idx] + x[idx + 1]) / 3;
                    bits.Add(v > threshold);
                }
                var words = bits.Count / 23;
                if (words < 8) continue;

                for (var offset = 0; offset < 23; offset++)
                {
                    var m = (bits.Count - offset) / 23;
                    if (m < 8) continue;
                    var sums = new int[23];
                    for (var w = 0; w < m; w++)
                        for (var j = 0; j < 23; j++) sums[j] += bits[offset + w * 23 + j] ? 1 : -1;
                    double agree = 0;
                    uint packed = 0;
                    for (var j = 0; j < 23; j++)
                    {
                        agree += Math.Abs(sums[j]) / (double)m;
                        packed = (packed << 1) | (sums[j] > 0 ? 1u : 0u);
                    }
                    agree /= 23;
                    if (agree < 0.75) continue;
                    if (!ToneTables.DcsLookup.TryGetValue(packed, out var hit)) continue;
                    if (best == null || agree > best.Value.Agree) best = (hit.Code, hit.Inverted, agree, hit.AltCode, hit.AltInverted);
                }
            }

            if (level < MinDcsDeviationHz) best = null;
            _dcsHistory.Add(best is { } b ? (b.Code, b.Inv, b.Agree, level, b.Alt, b.AltInv) : null);
            if (_dcsHistory.Count > 8) _dcsHistory.RemoveAt(0);

            if (best is { } cur)
            {
                var run = 0;
                for (var i = _dcsHistory.Count - 1; i >= 0; i--)
                {
                    var h = _dcsHistory[i];
                    if (h == null || h.Value.Code != cur.Code || h.Value.Inv != cur.Inv) break;
                    run++;
                }
                if (run >= 2)
                {
                    var baseConf = 100 * Math.Clamp((cur.Agree - 0.55) / 0.4, 0, 1);
                    var factor = run >= 4 ? 1.0 : 0.85 + 0.05 * (run - 2);
                    Report = Report with { DcsCode = cur.Code, DcsInverted = cur.Inv, DcsAltCode = cur.Alt, DcsAltInverted = cur.AltInv, DcsConfidence = Math.Clamp(baseConf * factor, 1, 99), DcsLevelHz = level };
                }
            }
            else if (Report.DcsCode != null && _dcsHistory.Count >= 3 && _dcsHistory.TakeLast(3).All(h => h == null))
            {
                Report = Report with { DcsCode = null, DcsInverted = false, DcsAltCode = null, DcsAltInverted = false, DcsConfidence = 0, DcsLevelHz = 0 };
            }
        }
    }

    // 2-pole Butterworth low-pass (RBJ cookbook).
    internal sealed class Biquad
    {
        private double _b0, _b1, _b2, _a1, _a2, _x1, _x2, _y1, _y2;

        public void SetLowPass(double cutoffHz, double sampleRate)
        {
            var w0 = 2 * Math.PI * cutoffHz / sampleRate;
            var cos = Math.Cos(w0);
            var alpha = Math.Sin(w0) / (2 * 0.70710678);
            var a0 = 1 + alpha;
            _b0 = (1 - cos) / 2 / a0; _b1 = (1 - cos) / a0; _b2 = _b0;
            _a1 = -2 * cos / a0; _a2 = (1 - alpha) / a0;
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
