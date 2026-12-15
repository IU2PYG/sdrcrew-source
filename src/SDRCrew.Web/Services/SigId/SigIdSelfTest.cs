using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.SigId
{
    /// <summary>`SDRCrew.Web.exe --sigid-selftest`: runs the signal measurement over synthetic signals with a known answer and prints a table.</summary>
    public static class SigIdSelfTest
    {
        private const double Fs = 2_048_000;

        public static string Run()
        {
            var sb = new StringBuilder();
            var fails = 0;
            void Case(string name, Func<double, int, double> phaseOrAmp, string expectKey, double expectBaud, double expectPeriod, double snrDb = 25, Func<double, double>? amp = null)
            {
                var m = Measure(phaseOrAmp, snrDb, false, amp);
                var t = m?.Traits;
                var ok = t != null && t.ModulationKey == expectKey
                    && (expectBaud < 0 ? true : expectBaud == 0 ? t.BaudHz == 0 : Math.Abs(t.BaudHz - expectBaud) / expectBaud < 0.05)
                    && (expectPeriod == 0 ? t.PeriodSec == 0 : Math.Abs(t.PeriodSec - expectPeriod) / expectPeriod < 0.1);
                if (!ok) fails++;
                sb.AppendLine($"{(ok ? "OK  " : "FAIL")} {name,-34} -> {(t == null ? "no traits" : $"{t.ModulationKey} baud={t.BaudHz.ToString("0.#", CultureInfo.InvariantCulture)} period={t.PeriodSec.ToString("0.00", CultureInfo.InvariantCulture)} duty={t.DutyCycle:0.00} cv={t.EnvelopeCv:0.00} class={(m != null && SignalClassifier.Shared?.Classify(m) is { Length: > 0 } cg ? cg[0].Key + " " + cg[0].Probability.ToString("0.00", CultureInfo.InvariantCulture) : "-")}")}  bw99={m?.Bandwidth99Hz:0} snr={m?.SnrDb:0}");
            }

            var rng = new Random(7);
            bool[] Bits(int n) { var b = new bool[n]; for (var i = 0; i < n; i++) b[i] = rng.Next(2) == 1; return b; }
            var b45 = Bits(400); var b1200 = Bits(6000); var b200 = Bits(1500);

            // FSK: instantaneous frequency +-shift/2 around +5 kHz
            Func<double, int, double> Fsk(bool[] bits, double baud, double shift) =>
                (t, _) => { var idx = (int)(t * baud) % bits.Length; return 2 * Math.PI * (5000 + (bits[idx] ? shift / 2 : -shift / 2)); };

            Case("FSK 170 Hz 45.45 baud", Fsk(b45, 45.45, 170), "fsk", 45.45, 0);
            Case("FSK 170 Hz 200 baud", Fsk(b200, 200, 170), "fsk", 200, 0);
            Case("FSK 1000 Hz 1200 baud", Fsk(b1200, 1200, 1000), "fsk", 1200, 0);
            Case("steady carrier", (t, _) => 2 * Math.PI * 5000, "carrier", 0, 0);
            var b75 = Bits(500); var b100 = Bits(700);
            Case("FSK 85 Hz 75 baud", Fsk(b75, 75, 85), "fsk", 75, 0);
            Case("FSK 425 Hz 100 baud, SNR 25 dB", Fsk(b100, 100, 425), "fsk", 100, 0, 25);
            Case("keyed carrier 0.5 s on / 0.5 s off", (t, _) => 2 * Math.PI * 5000, "ook", 0, 1.0, 25, t => (t % 1.0) < 0.5 ? 1.0 : 0.0);
            Case("AM 1 kHz tone, 80 %", (t, _) => 2 * Math.PI * 5000, "am", -1, 0, 25, t => 1 + 0.8 * Math.Sin(2 * Math.PI * 1000 * t));
            // noise-like multicarrier: 40 carriers 100 Hz apart with random phases (an OFDM-looking envelope)
            var ph = new double[40]; for (var i = 0; i < 40; i++) ph[i] = rng.NextDouble() * 2 * Math.PI;
            Case("multicarrier 40 x 100 Hz", (t, _) => 2 * Math.PI * 5000, "ofdm", -1, 0, 25, t => { double re = 0, im = 0; for (var i = 0; i < 40; i++) { re += Math.Cos(2 * Math.PI * (i - 20) * 100 * t + ph[i]); im += Math.Sin(2 * Math.PI * (i - 20) * 100 * t + ph[i]); } return Math.Sqrt(re * re + im * im) / 6; });
            fails += ScoreTest(sb);
            fails += DecoderMapTest(sb);
            fails += ClassifierTest(sb);
            fails += CommandTest(sb);
            DatabaseReport(sb);
            fails += SampleStoreTest(sb);
            return sb.ToString() + (fails == 0 ? "all cases passed" : fails + " case(s) FAILED");
        }

        /// <summary>A search on a fake database: the signal whose wiki text says "1200 baud" and FSK must rise above the same-frequency one that does not.</summary>
        private static int ScoreTest(StringBuilder sb)
        {
            SigIdSignal Make(int id, string name, string desc, string mod)
            {
                var s = new SigIdSignal { Id = id, Name = name, Description = desc };
                s.Frequencies.Add(new(145_000_000, "")); s.Bandwidths.Add(new(2400, "")); s.Modulations.Add(mod);
                return s;
            }
            var db = SigIdDatabase.FromSignals(new[]
            {
                Make(1, "Voice thing", "Speech on 145 MHz.", "SSB"),
                Make(2, "Packet radio", "AFSK data at 1200 baud used for packet.", "FSK"),
                Make(3, "Slow data", "FSK at 45.45 baud.", "FSK"),
            });
            var q = new SigIdQuery { FrequencyHz = 145_000_000, FrequencyToleranceHz = 5000, BandwidthHz = 2400, Traits = new SignalTraits(1200, "FSK", "fsk", 0, 1) };
            var hits = SigIdSearch.Run(db, q);
            var ok = hits.Count == 3 && hits[0].Signal.Id == 2 && hits[1].Signal.Id == 3 && hits[2].Signal.Id == 1 && hits[0].Why.Contains("1200 baud");
            sb.AppendLine($"{(ok ? "OK  " : "FAIL")} search scoring with baud/modulation -> {string.Join(", ", hits.ConvertAll(h => h.Signal.Name + " " + h.Score.ToString("0")))}");
            return ok ? 0 : 1;
        }

        /// <summary>Record, save and read back a labelled sample: the stored file measures the same as the live signal.</summary>
        private static int SampleStoreTest(StringBuilder sb)
        {
            var dir = Path.Combine(Path.GetTempPath(), "sdrcrew-sigid-test-" + Guid.NewGuid().ToString("N"));
            SignalSampleStore.FolderOverride = dir;
            try
            {
                var rng = new Random(3); var bits = new bool[1500]; for (var i = 0; i < bits.Length; i++) bits[i] = rng.Next(2) == 1;
                var rec = new SignalSampleStore.Recorder(3.2);
                var live = new SignalMeasurer(5000);
                var r2 = new Random(5); double phase = 0; var n0 = 0; var total = (int)(Fs * 3.2); var buf = new byte[8192 * 2];
                while (n0 < total)
                {
                    var cnt = Math.Min(8192, total - n0);
                    for (var i = 0; i < cnt; i++)
                    {
                        var t = (n0 + i) / Fs; phase += 2 * Math.PI * (5000 + (bits[(int)(t * 200) % bits.Length] ? 85 : -85)) / Fs;
                        buf[i * 2] = Clamp(127.5 + 36 * Math.Cos(phase) + Gauss(r2) * 8); buf[i * 2 + 1] = Clamp(127.5 + 36 * Math.Sin(phase) + Gauss(r2) * 8);
                    }
                    rec.Add(buf, cnt); live.Add(buf, cnt); n0 += cnt;
                }
                var name = SignalSampleStore.Save("FSK test", 100_005_000, 100_000_000, rec.Bytes(), live.Result());
                var iq = File.ReadAllBytes(Path.Combine(dir, name + ".cu8"));
                var back = new SignalMeasurer(5000);
                for (var p = 0; p + 16384 <= iq.Length; p += 16384) back.Add(iq.AsSpan(p, 16384).ToArray(), 8192);
                var t2 = back.Result()?.Traits;
                var json = File.ReadAllText(Path.Combine(dir, name + ".json"));
                var ok = t2 != null && t2.ModulationKey == "fsk" && Math.Abs(t2.BaudHz - 200) < 10 && json.Contains("FSK test") && SignalSampleStore.Names().Count == 1;
                sb.AppendLine($"{(ok ? "OK  " : "FAIL")} sample store: save, reload, measure again -> {t2?.ModulationKey} {t2?.BaudHz} baud, {iq.Length} bytes");

                // the file handed in: label, frequency, measurements and a coarse spectrogram only - small, no IQ, no sound
                var zip = Path.Combine(dir, "contrib.zip");
                var packed = SigIdPrefs.ExportContribution(zip, "test");
                using var z = System.IO.Compression.ZipFile.OpenRead(zip);
                var e = z.Entries.Single(); using var rd = new StreamReader(e.Open()); var text = rd.ReadToEnd();
                using var doc = System.Text.Json.JsonDocument.Parse(text);
                var sp = doc.RootElement.GetProperty("spectrogram");
                var data = Convert.FromBase64String(sp.GetProperty("dataBase64").GetString()!);
                var spread = data.Max() - data.Min();
                var ok2 = packed == 1 && new FileInfo(zip).Length < 20_000 && data.Length == sp.GetProperty("rows").GetInt32() * sp.GetProperty("cols").GetInt32()
                          && spread > 60 && doc.RootElement.GetProperty("label").GetString() == "FSK test" && doc.RootElement.GetProperty("frequencyHz").GetInt64() == 100_005_000
                          && !text.Contains("cu8") && !text.Contains("callsign");
                sb.AppendLine($"{(ok2 ? "OK  " : "FAIL")} contribution file: {new FileInfo(zip).Length} bytes for {packed} sample (IQ was {iq.Length}), spectrogram {data.Length} values, contrast {spread}");
                return ok && ok2 ? 0 : 1;
            }
            finally { SignalSampleStore.FolderOverride = null; try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>The shipped model loads from the program's resources and recognises fresh simulated signals (seeds the training never used).</summary>
        private static int ClassifierTest(StringBuilder sb)
        {
            var clf = SignalClassifier.Shared;
            if (clf == null) { sb.AppendLine("FAIL classifier model not found in the resources"); return 1; }
            var ok = 0; var total = 0; var bad = new List<string>();
            foreach (var key in new[] { "am", "nfm", "ssb", "carrier", "morse", "fsk_slow", "fsk_fast", "psk", "multicarrier" })
                for (var s = 0; s < 3; s++)
                {
                    var m = SignalTraining.MeasureSimulated(key, 900_000 + s * 31 + key.Length);
                    var g = m == null ? null : clf.Classify(m);
                    total++;
                    if (g != null && g.Length > 0 && g[0].Key == key) ok++; else bad.Add($"{key}->{(g == null || g.Length == 0 ? "none" : g[0].Key + " " + g[0].Probability.ToString("0.00", CultureInfo.InvariantCulture))}");
                }
            var pass = ok >= total * 0.9;
            sb.AppendLine($"{(pass ? "OK  " : "FAIL")} classifier on fresh simulated signals: {ok}/{total}{(bad.Count > 0 ? "  misses: " + string.Join(", ", bad) : "")}");
            return pass ? 0 : 1;
        }

        /// <summary>With the real database installed (or SDRCREW_DATA_DIR pointing at one): shows what the search proposes for simulated signals. Information only.</summary>
        private static void DatabaseReport(StringBuilder sb)
        {
            var db = SigIdService.Database;
            if (db == null) { sb.AppendLine("--   no signal database installed: search against the real database not checked"); return; }
            sb.AppendLine($"--   database v{db.Version}: {db.Signals.Count} signals, {db.ModulationNames.Count} modulation names: {string.Join(", ", db.ModulationNames.Take(40))}");
            sb.AppendLine($"--   categories: {string.Join(", ", db.Categories)}");
            var sw = System.Diagnostics.Stopwatch.StartNew(); var prof = new List<(SigIdSignal S, SpectrumProfile P)>();
            foreach (var sg in db.Signals) { var ip = db.ImagePath(sg); if (ip != null && SpectrumImage.Profile(ip) is { } pr) prof.Add((sg, pr)); }
            bool Has(SigIdSignal sg, params string[] w) => sg.Modulations.Any(m => w.Any(x => m.Equals(x, StringComparison.OrdinalIgnoreCase)));
            string Stat(string name, Func<SigIdSignal, bool> f) { var g = prof.Where(t => f(t.S)).ToList(); return g.Count == 0 ? name + ": -" : $"{name} n={g.Count} timeVar={g.Average(t => t.P.TimeVariation):0.00} lines={g.Average(t => t.P.Lines):0.0} fill={g.Average(t => t.P.Fill):0.00}"; }
            sb.AppendLine($"--   images profiled: {prof.Count} of {db.Signals.Count} in {sw.Elapsed.TotalSeconds:0.0} s");
            sb.AppendLine("--   " + Stat("OOK/CW", t => Has(t, "OOK", "CW")) + " | " + Stat("FSK", t => Has(t, "FSK") && !Has(t, "OOK", "CW")) + " | " + Stat("PSK", t => Has(t, "PSK", "BPSK") && !Has(t, "OOK", "CW", "FSK")) + " | " + Stat("OFDM", t => Has(t, "OFDM")) + " | " + Stat("AM/FM/SSB", t => Has(t, "AM", "FM", "USB", "LSB") && !Has(t, "OOK", "CW", "FSK", "OFDM")));
            foreach (var (key, mhz) in new[] { ("fsk_slow", 14.0800), ("fsk_fast", 144.8000), ("psk", 14.0700), ("morse", 7.0300), ("nfm", 145.5000), ("am", 120.5000) })
            {
                var m = SignalTraining.MeasureSimulated(key, 777);
                if (m == null) continue;
                var hits = SigIdService.Identify((long)(mhz * 1e6), m, 4);
                sb.AppendLine($"--   simulated {key} at {mhz} MHz (bw {m.Bandwidth99Hz:0} Hz): {(hits.Count == 0 ? "no candidate" : string.Join(" | ", hits.Select(h => h.Signal.Name + " [" + h.Why + "]")))}");
            }
        }

        private static int CommandTest(StringBuilder sb)
        {
            var cases = new (string Text, Assistant.CommandKind Kind, long Hz, SDRCrew.Web.Models.DemodMode? Mode)[]
            {
                ("ascolta 118.1 am", Assistant.CommandKind.Tune, 118_100_000, SDRCrew.Web.Models.DemodMode.Am),
                ("sintonizza 145,500 fm", Assistant.CommandKind.Tune, 145_500_000, SDRCrew.Web.Models.DemodMode.Nfm),
                ("tune 7.074 usb", Assistant.CommandKind.Tune, 7_074_000, SDRCrew.Web.Models.DemodMode.Usb),
                ("vai su 7074 khz", Assistant.CommandKind.Tune, 7_074_000, SDRCrew.Web.Models.DemodMode.Lsb),
                ("100.3", Assistant.CommandKind.Tune, 100_300_000, SDRCrew.Web.Models.DemodMode.Wfm),
                ("cerca segnali sui 2 metri", Assistant.CommandKind.Tune, 145_000_000, SDRCrew.Web.Models.DemodMode.Nfm),
                ("avvia", Assistant.CommandKind.Start, 0, null),
                ("ferma tutto", Assistant.CommandKind.Stop, 0, null),
                ("identifica", Assistant.CommandKind.Identify, 0, null),
                ("avvisami se parla qualcuno", Assistant.CommandKind.Watch, 0, null),
                ("avvisami su 145.500", Assistant.CommandKind.Watch, 145_500_000, null),
                ("non avvisarmi", Assistant.CommandKind.Unwatch, 0, null),
                ("che tempo fa", Assistant.CommandKind.None, 0, null),
            };
            var bad = cases.Where(c => { var r = Assistant.CommandParser.Parse(c.Text); return r.Kind != c.Kind || r.FrequencyHz != c.Hz || (c.Mode != null && r.Mode != c.Mode); }).Select(c => { var r = Assistant.CommandParser.Parse(c.Text); return c.Text + " -> " + r.Kind + " " + r.FrequencyHz; }).ToList();
            sb.AppendLine($"{(bad.Count == 0 ? "OK  " : "FAIL")} command parser {(bad.Count == 0 ? cases.Length + " phrases" : "wrong for: " + string.Join(" | ", bad))}");
            return bad.Count == 0 ? 0 : 1;
        }

        private static int DecoderMapTest(StringBuilder sb)
        {
            SigIdSignal Sig(string name, string mod = "") { var s = new SigIdSignal { Id = 1, Name = name }; if (mod.Length > 0) s.Modulations.Add(mod); return s; }
            var cases = new (SigIdSignal S, string? Tab)[]
            {
                (Sig("FT8"), "spectrum"), (Sig("APRS 1200 baud"), "aprs"), (Sig("POCSAG"), "pager"), (Sig("TETRA Downlink"), "tetra"),
                (Sig("Digital Mobile Radio (DMR)"), "dv"), (Sig("Radiosonde RS41"), "sonde"), (Sig("Numbers station"), null), (Sig("Skyline radar", "FSK"), null),
            };
            var bad = cases.Where(c => SigIdDecoders.For(c.S)?.TabKey != c.Tab).Select(c => c.S.Name).ToList();
            sb.AppendLine($"{(bad.Count == 0 ? "OK  " : "FAIL")} signal -> decoder tab map {(bad.Count == 0 ? "" : "wrong for: " + string.Join(", ", bad))}");
            return bad.Count == 0 ? 0 : 1;
        }

        /// <summary>Synthesizes 3.2 s of unsigned 8-bit IQ with the given frequency law (rad/s) and feeds it to a SignalMeasurer centred at 0 Hz.</summary>
        private static SignalMeasurement? Measure(Func<double, int, double> omega, double snrDb, bool am, Func<double, double>? amp = null)
        {
            var m = new SignalMeasurer(5000);
            var rng = new Random(11);
            var total = (int)(Fs * 3.2); var block = 8192;
            var buf = new byte[block * 2];
            double phase = 0; var n0 = 0;
            // signal amplitude relative to noise sigma, for an SNR in a ~100 Hz bin; the measurer only needs a clear line
            var sigma = 8.0; var a = sigma * Math.Pow(10, snrDb / 20) / 4;
            while (n0 < total)
            {
                var cnt = Math.Min(block, total - n0);
                for (var i = 0; i < cnt; i++)
                {
                    var t = (n0 + i) / Fs;
                    phase += omega(t, n0 + i) / Fs;
                    var g = amp != null ? amp(t) : 1.0;
                    double gi = Gauss(rng) * sigma, gq = Gauss(rng) * sigma;
                    buf[i * 2] = Clamp(127.5 + a * g * Math.Cos(phase) + gi);
                    buf[i * 2 + 1] = Clamp(127.5 + a * g * Math.Sin(phase) + gq);
                }
                m.Add(buf, cnt);
                n0 += cnt;
            }
            return m.Result();
        }

        private static byte Clamp(double v) => (byte)Math.Max(0, Math.Min(255, Math.Round(v)));
        private static double Gauss(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());
    }
}
