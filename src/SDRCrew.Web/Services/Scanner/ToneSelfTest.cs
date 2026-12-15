using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Scanner
{
    // Offline check of the CTCSS / DCS analysers on synthetic narrow-band FM: voice-like audio (300-3000 Hz noise) plus the
    // sub-audible signalling plus receiver noise, modulated at the dongle's 2.048 MS/s and fed through the same front end the
    // scanner uses. Only what the software can prove: the on-air polarity convention (1 = higher frequency) is an assumption.
    public static class ToneSelfTest
    {
        private const int Fs = 2_048_000;
        private const int MsgRate = 32_000;

        private enum Kind { Ctcss, Dcs, VoiceOnly, NoiseOnly, Carrier }
        private sealed record Case(string Name, Kind Kind, double Ctcss = 0, int Dcs = 0, bool Inverted = false, double NoiseSigma = 0.05);

        public static bool Run()
        {
            var ok = true;
            Console.WriteLine($"DCS table: {ToneTables.Dcs.Length} codes, {ToneTables.DcsLookup.Count} rotation/polarity patterns, {ToneTables.LookupAmbiguity().AmbiguousCodes} codes that are also the inverse of another code");

            var cases = new List<Case>
            {
                new("CTCSS 88.5", Kind.Ctcss, Ctcss: 88.5),
                new("CTCSS 67.0", Kind.Ctcss, Ctcss: 67.0),
                new("CTCSS 254.1", Kind.Ctcss, Ctcss: 254.1),
                new("CTCSS 71.9 (next to 69.3)", Kind.Ctcss, Ctcss: 71.9),
                new("CTCSS 88.5, weak signal", Kind.Ctcss, Ctcss: 88.5, NoiseSigma: 0.25),
                new("DCS 023 normal", Kind.Dcs, Dcs: Convert.ToInt32("023", 8)),
                new("DCS 023 inverted", Kind.Dcs, Dcs: Convert.ToInt32("023", 8), Inverted: true),
                new("DCS 754 normal", Kind.Dcs, Dcs: Convert.ToInt32("754", 8)),
                new("DCS 411 inverted", Kind.Dcs, Dcs: Convert.ToInt32("411", 8), Inverted: true),
                new("DCS 165 normal, weak signal", Kind.Dcs, Dcs: Convert.ToInt32("165", 8), NoiseSigma: 0.25),
                new("voice only", Kind.VoiceOnly),
                new("noise only", Kind.NoiseOnly),
                new("bare carrier (no modulation)", Kind.Carrier),
                new("bare carrier, weak", Kind.Carrier, NoiseSigma: 0.25),
            };

            foreach (var c in cases)
            {
                var (report, firstCtcss, firstDcs) = RunCase(c, 10);
                bool pass;
                string expected;
                switch (c.Kind)
                {
                    case Kind.Ctcss:
                        expected = $"CTCSS {c.Ctcss:0.0}";
                        pass = report.CtcssHz != null && Math.Abs(report.CtcssHz.Value - c.Ctcss) < 0.05 && report.DcsCode == null;
                        break;
                    case Kind.Dcs:
                        expected = $"DCS {ToneTables.DcsText(c.Dcs)} {(c.Inverted ? "inverted" : "normal")}";
                        pass = report.CtcssHz == null && ((report.DcsCode == c.Dcs && report.DcsInverted == c.Inverted)
                                 || (report.DcsAltCode == c.Dcs && report.DcsAltInverted == c.Inverted)); // an inverted code can equal another normal one
                        break;
                    default:
                        expected = "nothing";
                        pass = report.CtcssHz == null && report.DcsCode == null;
                        break;
                }
                ok &= pass;
                var found = $"CTCSS {(report.CtcssHz is double h ? $"{h:0.0} Hz ({report.CtcssConfidence:0}%, {report.CtcssLevelHz:0} Hz dev, after {firstCtcss:0.0} s)" : "-")}, " +
                            $"DCS {(report.DcsCode is int d ? $"{ToneTables.DcsText(d)} {(report.DcsInverted ? "inverted" : "normal")}{(report.DcsAltCode != null ? $" [= {report.DcsAltText}]" : "")} ({report.DcsConfidence:0}%, after {firstDcs:0.0} s)" : "-")}";
                Console.WriteLine($"{(pass ? "PASS" : "FAIL")}  {c.Name,-30} expected {expected,-22} got {found}");
            }
            Console.WriteLine(ok ? "tone-selftest: PASS" : "tone-selftest: FAIL");
            return ok;
        }

        private static (ToneReport Report, double FirstCtcss, double FirstDcs) RunCase(Case c, int seconds)
        {
            var rng = new Random(12345);
            var analyzer = new ToneAnalyzer();

            // sub-audible message sources at the 32 kS/s message rate
            var bits = c.Kind == Kind.Dcs ? ToneTables.DcsWord(c.Dcs) : null;
            double voiceGain = c.Kind is Kind.NoiseOnly or Kind.Carrier ? 0 : 1500;      // Hz rms of the voice-like audio
            double toneDev = 600;                                         // Hz, CTCSS and DCS deviation
            var hpNoise = new Biquad(); hpNoise.SetLowPass(3000, MsgRate);
            var lpNoise = new Biquad(); lpNoise.SetLowPass(300, MsgRate);
            var dcsShape = new Biquad(); dcsShape.SetLowPass(220, MsgRate);
            double dcsState = 0;

            var viaDemod = Environment.GetEnvironmentVariable("TONE_VIA_DEMOD") == "1";
            var demod = viaDemod ? new Demodulator() : null;
            demod?.SetMode(SDRCrew.Web.Models.DemodMode.Nfm);
            var tap = viaDemod ? new List<float>() : null;
            var pcm = viaDemod ? new List<short>() : null;
            var iq = new byte[8192];
            double phase = 0;
            double msgHz = 0;
            long sample = 0;
            var total = (long)seconds * Fs;
            double firstCtcss = -1, firstDcs = -1;
            var pos = 0;
            var noiseAmp = c.NoiseSigma;
            var signalAmp = c.Kind == Kind.NoiseOnly ? 0.0 : 0.6;

            while (sample < total)
            {
                if (sample % (Fs / MsgRate) == 0)
                {
                    var t = sample / (double)Fs;
                    var n = Gauss(rng);
                    var voice = (hpNoise.Process(n) - lpNoise.Process(n)) * voiceGain * 3.0;
                    var sub = 0.0;
                    if (c.Kind == Kind.Ctcss) sub = toneDev * Math.Sin(2 * Math.PI * c.Ctcss * t);
                    else if (c.Kind == Kind.Dcs)
                    {
                        var bit = bits![(int)(t * 134.4) % 23] ^ c.Inverted;
                        dcsState = dcsShape.Process(bit ? toneDev : -toneDev);
                        sub = dcsState;
                    }
                    msgHz = (c.Kind == Kind.VoiceOnly ? voice : (c.Kind is Kind.NoiseOnly or Kind.Carrier ? 0 : voice * 0.6)) + sub;
                }
                phase += 2 * Math.PI * msgHz / Fs;
                var i = signalAmp * Math.Cos(phase) + noiseAmp * Gauss(rng);
                var q = signalAmp * Math.Sin(phase) + noiseAmp * Gauss(rng);
                iq[2 * pos] = (byte)Math.Clamp(Math.Round(127.5 + 127.5 * i), 0, 255);
                iq[2 * pos + 1] = (byte)Math.Clamp(Math.Round(127.5 + 127.5 * q), 0, 255);
                pos++; sample++;
                if (pos == 4096)
                {
                    pos = 0;
                    if (viaDemod)
                    {
                        // the SDR tab's path: the demodulator's NFM discriminator tap into the same analyser
                        demod!.ToneTap = tap;
                        demod.Process(iq, 4096, pcm!);
                        pcm!.Clear();
                        analyzer.FeedDiscriminator(tap!);
                        tap!.Clear();
                    }
                    else analyzer.Feed(iq, 4096);
                    var secs = sample / (double)Fs;
                    if (firstCtcss < 0 && analyzer.Report.CtcssHz != null) firstCtcss = secs;
                    if (firstDcs < 0 && analyzer.Report.DcsCode != null) firstDcs = secs;
                }
            }
            return (analyzer.Report, firstCtcss, firstDcs);
        }

        private static double Gauss(Random r)
        {
            var u1 = 1.0 - r.NextDouble();
            return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * r.NextDouble());
        }
    }
}
