using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Dab;

namespace SDRCrew.Web
{
    public static class Program
    {
        public static void Main(string[] args)
        {
            // Lets DabSelfTest's checks (pure DSP/bit-level logic, no radio hardware involved)
            // run standalone via `dotnet run -- --dab-selftest` instead of only as a side effect
            // of starting the live DAB engine.
            if (Array.IndexOf(args, "--dab-selftest") >= 0)
            {
                Console.WriteLine(DabSelfTest.Run());
                Console.WriteLine(DabSelfTest.RunFftPhaseTest());
                Console.WriteLine(DabSelfTest.RunPhaseReferenceTest());
                Console.WriteLine(DabSelfTest.RunCoarseFrequencyTest());
                Console.WriteLine(DabSelfTest.RunNoiseMetricBaseline());
                Console.WriteLine(DabSelfTest.RunCarrierSetConsistencyTest());
                return;
            }

            var trIdx = Array.IndexOf(args, "--sigid-train");
            if (trIdx >= 0 && args.Length > trIdx + 1)
            {
                Console.WriteLine(SDRCrew.Web.Services.SigId.SignalTraining.Run(args[trIdx + 1], args.Length > trIdx + 2 ? int.Parse(args[trIdx + 2]) : 120));
                return;
            }
            // Downloads the SatNOGS transmitters like the HAM list does and says how many carry an uplink / an inverting flag: `--satnogs-test`
            if (Array.IndexOf(args, "--satnogs-test") >= 0)
            {
                var n = SDRCrew.Web.Services.Satellite.SatNogsDb.SyncSatNogsAsync().GetAwaiter().GetResult();
                var rows = SDRCrew.Web.Services.Satellite.SatNogsDb.Rows;
                Console.WriteLine($"{n} rows, {rows.Count(r => r.UplinkMHz > 0)} with uplink, {rows.Count(r => r.Invert)} inverting");
                foreach (var t in SDRCrew.Web.Services.Satellite.SatNogsDb.BuildTargets(new System.Collections.Generic.HashSet<int>()).Where(t => t.Hint.Contains('↑')).Take(4)) Console.WriteLine("  " + t.Name + " | " + t.Hint);
                return;
            }
            // Mutual visibility check against the satellites whose orbit is already stored: `SDRCrew.Web.exe --sat-mutual-test`
            if (Array.IndexOf(args, "--sat-mutual-test") >= 0)
            {
                var eng = new SDRCrew.Web.Services.Satellite.SatelliteEngine();
                var sat = SDRCrew.Web.Services.Satellite.SatCatalog.Targets.FirstOrDefault(t => !t.IsGeo && SDRCrew.Web.Services.Satellite.SatelliteEngine.TleAge(t) is { } a && a.TotalDays < 30);
                if (sat == null) { Console.WriteLine("no satellite with a stored orbit"); return; }
                var now = DateTime.UtcNow;
                foreach (var (name, lat, lon) in new[] { ("Milano-Roma", 41.9, 12.5), ("Milano-Sydney", -33.9, 151.2), ("Milano-Milano", 45.46, 9.19) })
                {
                    var w = eng.MutualVisibility(sat, 45.46, 9.19, lat, lon, now, 48, 5);
                    var bad = 0;
                    foreach (var x in w ?? Array.Empty<SDRCrew.Web.Services.Satellite.SatelliteEngine.MutualWindow>())
                    {
                        var mid = x.StartUtc + (x.EndUtc - x.StartUtc) / 2;
                        var pa = eng.GetPosition(sat, 45.46, 9.19, mid, 145.9); var pb = eng.GetPosition(sat, lat, lon, mid, 145.9);
                        if (pa == null || pb == null || pa.ElevationDeg < 4.9 || pb.ElevationDeg < 4.9) bad++;
                    }
                    Console.WriteLine($"{sat.Name} {name}: {w?.Count} windows in 48 h, {bad} inconsistent; first: " + (w is { Count: > 0 } ? $"{w[0].StartUtc:u} for {w[0].Duration.TotalMinutes:0} min, max el {w[0].MaxElevationA:0}/{w[0].MaxElevationB:0}" : "-"));
                }
                return;
            }
            if (Array.IndexOf(args, "--sigid-selftest") >= 0)
            {
                Console.WriteLine(SDRCrew.Web.Services.SigId.SigIdSelfTest.Run());
                return;
            }

            // Runs a stream decoder (RTTY, CW, DTMF...) over an 8 kHz mono 16-bit WAV file and prints what it decodes:
            // `dotnet run -- --modes-selftest <modeId> file.wav`
            var msIdx = Array.IndexOf(args, "--modes-selftest");
            if (msIdx >= 0 && args.Length > msIdx + 2)
            {
                var dec = SDRCrew.Web.Services.Modes.ModeCatalog.Create(args[msIdx + 1]);
                if (dec == null) { Console.WriteLine("unknown mode"); return; }
                dec.Text += t => Console.Write(t);
                dec.Info += i => Console.Error.WriteLine("[info] " + i);
                var faxLines = new System.Collections.Generic.List<byte[]>();
                if (dec is SDRCrew.Web.Services.Modes.IImageDecoder imgDec)
                {
                    imgDec.LineDecoded += l => faxLines.Add(l);
                    imgDec.ImageEnded += () =>
                    {
                        if (faxLines.Count == 0) return;
                        using var pgm = System.IO.File.Create(args[msIdx + 2] + ".pgm");
                        var head = System.Text.Encoding.ASCII.GetBytes("P5" + (char)10 + faxLines[0].Length + " " + faxLines.Count + (char)10 + "255" + (char)10);
                        pgm.Write(head, 0, head.Length);
                        foreach (var l in faxLines) pgm.Write(l, 0, l.Length);
                        Console.Error.WriteLine($"[image] {faxLines[0].Length}x{faxLines.Count} written");
                    };
                }
                var raw = System.IO.File.ReadAllBytes(args[msIdx + 2]);
                var pcm = new short[(raw.Length - 44) / 2];
                Buffer.BlockCopy(raw, 44, pcm, 0, pcm.Length * 2);
                for (var pos = 0; pos < pcm.Length; pos += 800) dec.Feed(pcm.AsSpan(pos, Math.Min(800, pcm.Length - pos)));
                System.Threading.Thread.Sleep(dec is SDRCrew.Web.Services.Modes.FldigiDecoder ? 45000 : 1500);
                if (faxLines.Count > 0 && !System.IO.File.Exists(args[msIdx + 2] + ".pgm"))
                {
                    using var pgm2 = System.IO.File.Create(args[msIdx + 2] + ".pgm");
                    var head2 = System.Text.Encoding.ASCII.GetBytes("P5" + (char)10 + faxLines[0].Length + " " + faxLines.Count + (char)10 + "255" + (char)10);
                    pgm2.Write(head2, 0, head2.Length);
                    foreach (var l in faxLines) pgm2.Write(l, 0, l.Length);
                    Console.Error.WriteLine($"[image] {faxLines[0].Length}x{faxLines.Count} written (end of file)");
                }
                dec.Dispose();
                Console.WriteLine();
                return;
            }

            // Runs a u8 IQ recording through the LoRa engine as the live path does: `dotnet run -- --lora-selftest file.u8 rate tune_hz freq_mhz sf bw_khz`
            var lrIdx = Array.IndexOf(args, "--lora-selftest");
            if (lrIdx >= 0 && args.Length > lrIdx + 6)
            {
                var lr = new SDRCrew.Web.Services.Lora.LoraEngine();
                lr.FrameReceived += f => Console.WriteLine($"{f.Kind} crc={f.CrcValid} snr={f.SnrDb} sync={f.SyncWord:x} {f.FrequencyMHz} SF{f.SpreadingFactor}/{f.BandwidthHz} {f.PayloadHex} | {f.Summary}");
                var ls = new SDRCrew.Web.Services.Lora.LoraSettings { Preset = SDRCrew.Web.Services.Lora.LoraPreset.Custom, CustomFrequenciesMHz = args[lrIdx + 4], CustomSpreadingFactors = args[lrIdx + 5], CustomBandwidthsKHz = args[lrIdx + 6] };
                lr.ReplayFileAsync(args[lrIdx + 1], ls, int.Parse(args[lrIdx + 2]), long.Parse(args[lrIdx + 3])).GetAwaiter().GetResult();
                return;
            }

            // Parses the JSON lines of a dumphfdl output file: `dotnet run -- --hfdl-parse file.json`
            var hpIdx = Array.IndexOf(args, "--hfdl-parse");
            if (hpIdx >= 0 && args.Length > hpIdx + 1)
            {
                foreach (var l in System.IO.File.ReadAllLines(args[hpIdx + 1]))
                    if (SDRCrew.Web.Services.Hfdl.HfdlEngine.Parse(l) is { } m)
                        Console.WriteLine($"{m.TimeUtc:HH:mm:ss} {m.FrequencyKHz} kHz | {m.SrcType} {m.SrcName} #{m.SrcId} -> {m.DstType} {m.DstName} | {m.Type} | {m.Summary}");
                return;
            }

            // Feeds an 8 kHz mono 16-bit WAV to the SSTV decoder and reports what it finds: `dotnet run -- --sstv-selftest file.wav`
            var ssIdx = Array.IndexOf(args, "--sstv-selftest");
            if (ssIdx >= 0 && args.Length > ssIdx + 1)
            {
                var sst = new SDRCrew.Web.Services.SstvEngine();
                var lines = 0;
                sst.ImageStarted += (md, w, h) => Console.WriteLine($"started {md} {w}x{h}");
                sst.LineDecoded += (i, row) => lines++;
                sst.StatusChanged += st => Console.WriteLine("[status] " + st);
                sst.ImageSaved += info => Console.WriteLine($"saved {info.FilePath} {info.Width}x{info.Height} {info.Mode} partial={info.Partial} lines={lines}");
                sst.Start();
                var ssRaw = System.IO.File.ReadAllBytes(args[ssIdx + 1]);
                for (var pos = 44; pos < ssRaw.Length; pos += 1600) sst.Feed(ssRaw.AsSpan(pos, Math.Min(1600, ssRaw.Length - pos)));
                { var quiet = new byte[1600]; for (var q = 0; q < 40; q++) sst.Feed(quiet); }   // silence: lets an unfinished picture be saved
                Console.WriteLine($"decoded rows: {lines}");
                System.Threading.Thread.Sleep(1500);
                return;
            }

            // Connects to a KiwiSDR / Web-888 and reports what arrives: `dotnet run -- --kiwi-selftest host:port [freq_kHz] [mode] [seconds]`
            var kwIdx = Array.IndexOf(args, "--kiwi-selftest");
            if (kwIdx >= 0 && args.Length > kwIdx + 1)
            {
                var kwFreq = args.Length > kwIdx + 2 ? double.Parse(args[kwIdx + 2], System.Globalization.CultureInfo.InvariantCulture) : 14074;
                var kwMode = args.Length > kwIdx + 3 ? args[kwIdx + 3] : "usb";
                var kwSecs = args.Length > kwIdx + 4 ? int.Parse(args[kwIdx + 4]) : 8;
                using var kc = new SDRCrew.Web.Services.Kiwi.KiwiClient();
                int kAudio = 0, kSamples = 0, kRows = 0; double kRssi = 0; byte kMin = 255, kMax = 0;
                kc.Audio += (pcm, rssi) => { kAudio++; kSamples += pcm.Length; kRssi = rssi; };
                kc.WaterfallRow += row => { kRows++; foreach (var b in row) { if (b < kMin) kMin = b; if (b > kMax) kMax = b; } };
                kc.Status += st => Console.WriteLine("[status] " + st);
                kc.Closed += why => Console.WriteLine("[closed] " + why);
                try
                {
                    kc.ConnectAsync(args[kwIdx + 1], "", kwFreq, kwMode, kwMode == "lsb" ? -2700 : kwMode == "am" ? -4900 : 300, kwMode == "lsb" ? -300 : kwMode == "am" ? 4900 : 2700, true, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                    Console.WriteLine($"connected: Kiwi v{kc.Version}, {kc.RxChannels} channels, audio {kc.AudioSampleRateHz} Hz, waterfall={kc.HasWaterfall}");
                    System.Threading.Thread.Sleep(kwSecs * 1000);
                    Console.WriteLine($"audio frames={kAudio} samples={kSamples} (~{kSamples / (double)kwSecs:F0}/s) lastRSSI={kRssi:F1} dBm; waterfall rows={kRows} bytes {kMin}..{kMax}");
                }
                catch (Exception kex) { Console.WriteLine("ERROR: " + kex.Message); }
                return;
            }

            // Records the audio of a KiwiSDR / Web-888 to a mono 16-bit WAV: `dotnet run -- --kiwi-record host:port freq_kHz mode seconds out.wav`
            var krIdx = Array.IndexOf(args, "--kiwi-record");
            if (krIdx >= 0 && args.Length > krIdx + 5)
            {
                var krFreq = double.Parse(args[krIdx + 2], System.Globalization.CultureInfo.InvariantCulture);
                var krMode = args[krIdx + 3];
                var krSecs = int.Parse(args[krIdx + 4]);
                using var krc = new SDRCrew.Web.Services.Kiwi.KiwiClient();
                var krPcm = new System.Collections.Generic.List<short>();
                krc.Audio += (pcm, rssi) => { lock (krPcm) krPcm.AddRange(pcm); };
                krc.Closed += why => Console.WriteLine("[closed] " + why);
                try
                {
                    krc.ConnectAsync(args[krIdx + 1], "", krFreq, krMode, krMode == "lsb" ? -2700 : 300, krMode == "lsb" ? -300 : 2700, false, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                    Console.WriteLine($"connected: audio {krc.AudioSampleRateHz} Hz");
                    System.Threading.Thread.Sleep(krSecs * 1000);
                    short[] all; lock (krPcm) all = krPcm.ToArray();
                    using var fs = System.IO.File.Create(args[krIdx + 5]); using var bw = new System.IO.BinaryWriter(fs);
                    var sr = krc.AudioSampleRateHz; var dataLen = all.Length * 2;
                    bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); bw.Write(36 + dataLen); bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
                    bw.Write(16); bw.Write((short)1); bw.Write((short)1); bw.Write(sr); bw.Write(sr * 2); bw.Write((short)2); bw.Write((short)16);
                    bw.Write(System.Text.Encoding.ASCII.GetBytes("data")); bw.Write(dataLen); foreach (var s in all) bw.Write(s);
                    Console.WriteLine($"saved {all.Length} samples ({all.Length / (double)sr:F1} s) to {args[krIdx + 5]}");
                }
                catch (Exception kex) { Console.WriteLine("ERROR: " + kex.Message); }
                return;
            }

            // Runs the HFDL engine on the real dongle for N seconds and prints what it decodes: `dotnet run -- --hfdl-selftest <seconds>`
            var hfIdx = Array.IndexOf(args, "--hfdl-selftest");
            if (hfIdx >= 0 && args.Length > hfIdx + 1)
            {
                var hf = new SDRCrew.Web.Services.Hfdl.HfdlEngine(); if (args.Length > hfIdx + 2) { var hs = hf.SettingsStore.Load(); hs.BandIndex = int.Parse(args[hfIdx + 2]); if (args.Length > hfIdx + 3) hs.DirectSamplingMode = int.Parse(args[hfIdx + 3]); }
                hf.MessageDecoded += m => Console.WriteLine($"{m.TimeUtc:HH:mm:ss} {m.FrequencyKHz} {m.SrcType} {m.SrcName}{m.SrcId} -> {m.DstType} {m.DstName}{m.DstId} {m.Icao} | {m.Type} | {m.Summary} | {m.AcarsText}");
                hf.LogLine += l => Console.Error.WriteLine("[dumphfdl] " + l);
                hf.StartAsync(hf.SettingsStore.Load().DeviceIndex).GetAwaiter().GetResult();
                System.Threading.Thread.Sleep(int.Parse(args[hfIdx + 1]) * 1000);
                Console.WriteLine($"frames={hf.FrameCount} err={hf.LastError} level={hf.Level:0.00}");
                hf.Stop();
                return;
            }

            // Pushes one 12 kHz mono WAV period through the digital-mode engine's decode path: `dotnet run -- --digital-selftest <DigitalMode name> file.wav`
            var dgIdx = Array.IndexOf(args, "--digital-selftest");
            if (dgIdx >= 0 && args.Length > dgIdx + 2)
            {
                var eng = new SDRCrew.Web.Services.DigitalModeEngine();
                eng.Decoded += d => Console.WriteLine($"{d.Mode} snr={d.SnrDb} dt={d.DtSeconds} f={d.AudioFreqHz} | {d.Message} | {d.Country}");
                eng.StatusChanged += st => Console.Error.WriteLine("[status] " + st);
                var dgMode = Enum.Parse<SDRCrew.Web.Models.DigitalMode>(args[dgIdx + 1], true);
                var dgRaw = System.IO.File.ReadAllBytes(args[dgIdx + 2]);
                var dgPcm = new short[(dgRaw.Length - 44) / 2];
                Buffer.BlockCopy(dgRaw, 44, dgPcm, 0, dgPcm.Length * 2);
                var m = typeof(SDRCrew.Web.Services.DigitalModeEngine).GetMethod("DecodeSnippetAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SDRCrew", "digital"));
                ((System.Threading.Tasks.Task)m.Invoke(eng, new object[] { DateTime.UtcNow.Date, dgPcm, dgMode })!).GetAwaiter().GetResult();
                return;
            }

            // Brings raw u8 IQ at 1,152,000 S/s (channel 100 kHz above the centre) down to 96,000 S/s s16 IQ, the form the sonde decoders take:
            // `dotnet run -- --sonde-selftest in.iq out.s16`
            var sdIdx = Array.IndexOf(args, "--sonde-selftest");
            if (sdIdx >= 0 && args.Length > sdIdx + 2)
            {
                var sdDown = new SDRCrew.Web.Services.Dsp.ChannelDownconverter(1_152_000, 100_000, boxcar: 6, firDecimation: 2, cutoffHz: 30_000, taps: 63);
                var sdIq = System.IO.File.ReadAllBytes(args[sdIdx + 1]);
                const int sdFrames = 16464;
                var sdBlock = new byte[sdFrames * 2];
                var sdRe = new float[sdFrames / 12 + 4]; var sdIm = new float[sdRe.Length];
                using var sdOut = System.IO.File.Create(args[sdIdx + 2]);
                var sdBytes = new byte[sdRe.Length * 4];
                for (var pos = 0; pos + sdBlock.Length <= sdIq.Length; pos += sdBlock.Length)
                {
                    Buffer.BlockCopy(sdIq, pos, sdBlock, 0, sdBlock.Length);
                    var m = sdDown.Process(sdBlock, sdFrames, sdRe, sdIm);
                    for (var i = 0; i < m; i++)
                    {
                        var vi = (short)Math.Clamp(sdRe[i] * 4096f, -32767f, 32767f); var vq = (short)Math.Clamp(sdIm[i] * 4096f, -32767f, 32767f);
                        sdBytes[4 * i] = (byte)(vi & 0xFF); sdBytes[4 * i + 1] = (byte)((vi >> 8) & 0xFF);
                        sdBytes[4 * i + 2] = (byte)(vq & 0xFF); sdBytes[4 * i + 3] = (byte)((vq >> 8) & 0xFF);
                    }
                    sdOut.Write(sdBytes, 0, m * 4);
                }
                return;
            }

            // Feeds a text file of 0/1 characters to the DSC message decoder: `dotnet run -- --dsc-bits bits.txt`
            var dbIdx = Array.IndexOf(args, "--dsc-bits");
            if (dbIdx >= 0 && args.Length > dbIdx + 1)
            {
                var gm = new TAOSW.DSC_Decoder.Core.GMDSSDecoder();
                gm.OnMessageDecoded += m => Console.WriteLine(m.ToString());
                var txt = System.IO.File.ReadAllText(args[dbIdx + 1]).Where(c => c == (char)48 || c == (char)49).Select(c => c - 48).ToArray();
                foreach (var b in txt) gm.AddBits(new[] { b });
                Console.WriteLine("bits fed: " + txt.Length);
                return;
            }

            // Runs the pager demodulator over a raw u8 IQ file at 1,058,400 S/s and writes the 22,050 Hz s16 audio:
            // `dotnet run -- --pager-selftest in.iq out.raw`
            var psIdx = Array.IndexOf(args, "--pager-selftest");
            if (psIdx >= 0 && args.Length > psIdx + 2)
            {
                var demod = new SDRCrew.Web.Services.Pager.PagerDemod();
                var iq = System.IO.File.ReadAllBytes(args[psIdx + 1]);
                var block = new byte[SDRCrew.Web.Services.Pager.PagerDemod.Frames * 2];
                var pcm = new byte[SDRCrew.Web.Services.Pager.PagerDemod.MaxPcmBytes];
                using var o = System.IO.File.Create(args[psIdx + 2]);
                for (var pos = 0; pos + block.Length <= iq.Length; pos += block.Length)
                {
                    Buffer.BlockCopy(iq, pos, block, 0, block.Length);
                    o.Write(pcm, 0, demod.Process(block, pcm, out _));
                }
                return;
            }

            // Mode S chain check (published frames + every downlink format through the demodulator): `dotnet run -- --adsb-selftest`
            if (Array.IndexOf(args, "--adsb-selftest") >= 0)
            {
                Environment.ExitCode = SDRCrew.Web.Services.ModeSSelfTest.Run() ? 0 : 1;
                return;
            }

            // Lists the decoder modes by group: `dotnet run -- --list-modes`
            if (Array.IndexOf(args, "--list-modes") >= 0)
            {
                foreach (var g in SDRCrew.Web.Services.Modes.ModeCatalog.All.GroupBy(m => m.Group)) Console.WriteLine($"{g.Key} ({g.Count()}): " + string.Join(", ", g.Select(m => m.Name)));
                return;
            }

            // Synthesises FM signals (voice-like noise + a CTCSS tone or a DCS stream, plus noise) and checks what the scanner's
            // tone analysers say: `dotnet run -- --tone-selftest`
            if (Array.IndexOf(args, "--tone-selftest") >= 0)
            {
                Environment.ExitCode = SDRCrew.Web.Services.Scanner.ToneSelfTest.Run() ? 0 : 1;
                return;
            }

            // Online aircraft lookup check: `dotnet run -- --aircraft-info <icaoHex> [callsign]`
            if (Array.IndexOf(args, "--aircraft-info") >= 0)
            {
                var i = Array.IndexOf(args, "--aircraft-info");
                var info = AircraftInfoService.GetAircraftAsync(args[i + 1]).GetAwaiter().GetResult();
                Console.WriteLine(info == null ? "not found" : System.Text.Json.JsonSerializer.Serialize(info, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                if (args.Length > i + 2)
                {
                    var route = AircraftInfoService.GetRouteAsync(args[i + 2]).GetAwaiter().GetResult();
                    Console.WriteLine(route == null ? "no route" : System.Text.Json.JsonSerializer.Serialize(route));
                }
                return;
            }

            // Live check of the sweep's power pre-scan: `dotnet run -- --dv-energy <startMHz> <endMHz> <stepKHz> [gain] [ppm]`
            if (Array.IndexOf(args, "--dv-energy") >= 0)
            {
                var i = Array.IndexOf(args, "--dv-energy");
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                var a = (long)(double.Parse(args[i + 1], ci) * 1e6);
                var b = (long)(double.Parse(args[i + 2], ci) * 1e6);
                var st = (long)(double.Parse(args[i + 3], ci) * 1e3);
                var gain = args.Length > i + 4 ? int.Parse(args[i + 4]) : 0;
                var ppm = args.Length > i + 5 ? int.Parse(args[i + 5]) : 77;
                var t0 = DateTime.UtcNow;
                var found = DvEnergyScan.ScanAsync(0, a, b, st, gain, ppm, c => Console.WriteLine($"window {c / 1e6:F3} MHz"), default).GetAwaiter().GetResult();
                Console.WriteLine($"{found.Count} carriers in {(DateTime.UtcNow - t0).TotalSeconds:F1} s");
                foreach (var c in found) Console.WriteLine($"  {c.FrequencyHz / 1e6:F4} MHz  +{c.SnrDb:F1} dB");
                return;
            }

            // Feeds a raw uint8 IQ capture (2.048 MS/s, the station at the centre) to the RDS decoder and prints its progress
            // once per second: `dotnet run -c Release -- --rds-file <path> [seconds]`
            if (Array.IndexOf(args, "--rds-file") >= 0)
            {
                var idx = Array.IndexOf(args, "--rds-file");
                var path = args[idx + 1];
                var maxSeconds = args.Length > idx + 2 ? int.Parse(args[idx + 2]) : 1000;
                var rds = new RdsDecoder();
                using var fs = File.OpenRead(path);
                var chunk = new byte[2048 * 2];
                long samples = 0;
                var nextReport = Demodulator.InputSampleRateHz;
                while (fs.Read(chunk, 0, chunk.Length) == chunk.Length && samples < (long)maxSeconds * Demodulator.InputSampleRateHz)
                {
                    rds.Process(chunk, 2048);
                    samples += 2048;
                    if (samples >= nextReport)
                    {
                        nextReport += Demodulator.InputSampleRateHz;
                        Console.WriteLine($"t={samples / Demodulator.InputSampleRateHz,3}s pilot={rds.PilotFrequencyHz:F1}Hz sync={rds.IsBitSynced} ok={rds.BlocksOk} bad={rds.BlocksFailed} PI={rds.PiCode} PS='{rds.StationName}' RT='{rds.RadioText}'");
                    }
                }
                var total = rds.BlocksOk + rds.BlocksFailed;
                Console.WriteLine($"RESULT ok={rds.BlocksOk} bad={rds.BlocksFailed} ({(total > 0 ? 100.0 * rds.BlocksOk / total : 0):F0}% good) PI={rds.PiCode} PS='{rds.StationName}' RT='{rds.RadioText}'");
                return;
            }

            // Synthesises narrow-band signals (a 1 kHz tone as NFM 3 kHz deviation / AM 80% / USB / LSB, in noise, with a
            // strong unrelated carrier elsewhere in the 2 MHz) and checks the demodulator's audio: the tone must be the
            // dominant audio line and clearly above the audio noise. `dotnet run -- --demod-selftest`
            if (Array.IndexOf(args, "--demod-selftest") >= 0)
            {
                const int fs = Demodulator.InputSampleRateHz;
                var allOk = true;
                foreach (var mode in new[] { SDRCrew.Web.Models.DemodMode.Nfm, SDRCrew.Web.Models.DemodMode.Am, SDRCrew.Web.Models.DemodMode.Usb, SDRCrew.Web.Models.DemodMode.Lsb })
                {
                    var demod = new Demodulator();
                    demod.SetMode(mode);
                    var rng = new Random(1);
                    var pcm = new System.Collections.Generic.List<short>();
                    var n = fs; // one second
                    var block = new byte[2048 * 2];
                    double phase = 0;
                    for (var start = 0; start < n; start += 2048)
                    {
                        for (var k = 0; k < 2048; k++)
                        {
                            var t = (start + k) / (double)fs;
                            double re, im;
                            var tone = Math.Sin(2 * Math.PI * 1000 * t);
                            switch (mode)
                            {
                                case SDRCrew.Web.Models.DemodMode.Nfm:
                                    phase += 2 * Math.PI * (3000 * tone) / fs;
                                    re = 0.35 * Math.Cos(phase); im = 0.35 * Math.Sin(phase); break;
                                case SDRCrew.Web.Models.DemodMode.Am:
                                    re = 0.3 * (1 + 0.8 * tone); im = 0; break;
                                case SDRCrew.Web.Models.DemodMode.Usb: // 1 kHz above the carrier
                                    re = 0.3 * Math.Cos(2 * Math.PI * 1000 * t); im = 0.3 * Math.Sin(2 * Math.PI * 1000 * t); break;
                                default: // Lsb: 1 kHz below
                                    re = 0.3 * Math.Cos(2 * Math.PI * 1000 * t); im = -0.3 * Math.Sin(2 * Math.PI * 1000 * t); break;
                            }
                            // strong interferer 600 kHz away + receiver noise
                            re += 0.25 * Math.Cos(2 * Math.PI * 600_000 * t) + 0.05 * (rng.NextDouble() - 0.5);
                            im += 0.25 * Math.Sin(2 * Math.PI * 600_000 * t) + 0.05 * (rng.NextDouble() - 0.5);
                            block[k * 2] = (byte)Math.Clamp((int)Math.Round(re * 127.5 + 127.5), 0, 255);
                            block[k * 2 + 1] = (byte)Math.Clamp((int)Math.Round(im * 127.5 + 127.5), 0, 255);
                        }
                        demod.Process(block, 2048, pcm);
                    }
                    // Goertzel-style scan of the audio (skip the first 0.25 s of settling)
                    var rate = demod.CurrentOutputSampleRateHz;
                    var x = pcm.GetRange(rate / 4, pcm.Count - rate / 4);
                    double best = 0, bestF = 0, total = 0;
                    for (var f = 100; f <= 3800; f += 25)
                    {
                        double sr = 0, si = 0;
                        for (var i2 = 0; i2 < x.Count; i2++) { var a = 2 * Math.PI * f * i2 / rate; sr += x[i2] * Math.Cos(a); si += x[i2] * Math.Sin(a); }
                        var pw = (sr * sr + si * si);
                        total += pw;
                        if (pw > best) { best = pw; bestF = f; }
                    }
                    var rms = Math.Sqrt(x.Sum(v => (double)v * v) / x.Count) / 32768.0;
                    var share = best / total;
                    var ok = Math.Abs(bestF - 1000) <= 50 && share > 0.2 && rms > 0.02;
                    allOk &= ok;
                    Console.WriteLine($"demod-selftest {mode}: strongest audio line {bestF} Hz, {share:P0} of scanned power, rms {rms:F3} -> {(ok ? "PASS" : "FAIL")}");
                }
                Console.WriteLine(allOk ? "demod-selftest: PASS" : "demod-selftest: FAIL");
                return;
            }

            // Offline check of ModeSDemodulator: builds a 2Msps IQ stream containing known-valid
            // DF17 frames (PPM-modulated behind the 8us preamble) in noise, feeds it in odd-sized
            // blocks, and expects every frame back exactly once. `dotnet run -- --adsb-selftest`
            if (Array.IndexOf(args, "--adsb-selftest") >= 0)
            {
                var frames = new[] { "8D4840D6202CC371C32CE0576098", "8D485020994409940838175B284F" };
                var rnd = new Random(1);
                var samples = new System.Collections.Generic.List<byte>();
                void Noise(int n) { for (var k = 0; k < 2 * n; k++) samples.Add((byte)(127 + rnd.Next(-3, 4))); }
                void Sample(int amp) { samples.Add((byte)(127 + amp)); samples.Add(127); }
                Noise(3000);
                foreach (var hex in frames)
                {
                    var data = Convert.FromHexString(hex);
                    var pre = new[] { 1, 0, 1, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0, 0, 0, 0 };
                    foreach (var p in pre) Sample(p * 100);
                    for (var b = 0; b < 112; b++)
                    {
                        var bit = (data[b >> 3] >> (7 - (b & 7))) & 1;
                        Sample(bit == 1 ? 100 : 0); Sample(bit == 1 ? 0 : 100);
                    }
                    Noise(2000);
                }
                var raw = samples.ToArray();
                var demod = new SDRCrew.Web.Services.ModeSDemodulator();
                var got = new System.Collections.Generic.List<string>();
                var pos = 0;
                while (pos < raw.Length)
                {
                    var n = Math.Min(raw.Length - pos, 1000 + rnd.Next(0, 4001) * 2 + 1);
                    var chunk = new byte[n];
                    Array.Copy(raw, pos, chunk, 0, n);
                    demod.Process(chunk, n, f => got.Add(Convert.ToHexString(f)));
                    pos += n;
                }
                var ok = got.Count == frames.Length && got[0] == frames[0] && got[1] == frames[1];
                Console.WriteLine($"adsb-selftest: {(ok ? "PASS" : "FAIL")} ({got.Count}/{frames.Length} frames: {string.Join(",", got)})");
                return;
            }

            // Dumps N seconds of raw 8-bit interleaved I/Q straight off rtl_tcp to a file, same
            // tuning/gain DabEngine itself uses - byte for byte what this app's own DAB decoder
            // reads, for feeding into an independent decoder (e.g. welle.io's own file source) as
            // the most direct possible test of whether the raw capture itself is the problem,
            // with this app's OFDM/FIC code entirely out of the loop. Usage:
            //   dotnet run -- --dab-capture <seconds> <outFile> [deviceIndex] [frequencyHz]
            if (Array.IndexOf(args, "--dab-capture") >= 0)
            {
                var idx = Array.IndexOf(args, "--dab-capture");
                var seconds = args.Length > idx + 1 ? double.Parse(args[idx + 1]) : 10.0;
                var outFile = args.Length > idx + 2 ? args[idx + 2] : "dab_capture.raw";
                var deviceIndex = args.Length > idx + 3 ? int.Parse(args[idx + 3]) : 0;
                var frequencyHz = args.Length > idx + 4 ? long.Parse(args[idx + 4]) : 227_360_000L;
                CaptureRawIqAsync(deviceIndex, frequencyHz, seconds, outFile).GetAwaiter().GetResult();
                return;
            }

            // Runs DabEngine's exact live sync/demod/FIC path against a raw capture file instead
            // of a live rtl_tcp stream (see DabEngine.DecodeFileAsync) - deterministic, no channel
            // variability, for debugging against data an independent decoder has already proven
            // good. Usage: dotnet run -- --dab-decode-file <path>
            if (Array.IndexOf(args, "--dab-decode-file") >= 0)
            {
                var idx = Array.IndexOf(args, "--dab-decode-file");
                var inFile = args[idx + 1];
                var usePrecise = !(args.Length > idx + 2 && args[idx + 2] == "legacy-null-search");
                var engine = new DabEngine(new EventBroadcaster());
                var result = engine.DecodeFileAsync(inFile, default, usePrecise).GetAwaiter().GetResult();
                Console.WriteLine(result);
                return;
            }

            if (Array.IndexOf(args, "--dab-test-latm") >= 0)
            {
                var idx = Array.IndexOf(args, "--dab-test-latm");
                var inFile = args[idx + 1];
                var outFile = args[idx + 2];
                var raw = File.ReadAllBytes(inFile);
                var sp = new SDRCrew.Web.Services.Dab.DabAudioStreamParams(dacRate: true, sbrFlag: false, aacChannelMode: true, psFlag: false, mpegSurround: 0);
                var latm = SDRCrew.Web.Services.Dab.DabAacFramer.BuildLatmFrame(raw.Length, sp, raw);
                File.WriteAllBytes(outFile, latm);
                Console.WriteLine($"wrote {latm.Length} bytes to {outFile}");
                return;
            }

            if (Array.IndexOf(args, "--dab-test-rs-superframe") >= 0)
            {
                var frameBytes = new byte[] {11,102,193,28,119,210,48,139,230,65,156,247,85,176,11,102,193,28,122,213,48,139,230,65,159,250,85,176,11,102,196,31,122,213,48,139,233,68,159,250,85,176,14,105,196,31,122,213,51,142,233,68,159,250,88,179,14,105,196,31,125,216,51,142,233,68,162,253,88,179,14,105,199,34,125,216,51,142,236,71,162,253,88,179,17,108,199,34,125,216,54,145,236,71,162,253,91,182,17,108,199,34,128,219,54,145,236,71,165,0,91,182,17,108,202,37,128,219,54,145,239,74,165,0,91,182,20,111,202,37,128,219,57,148,239,74,165,0,94,185,20,111,202,37,131,222,57,148,239,74,168,3,94,185,20,111,205,40,131,222,57,148,242,77,168,3,94,185,23,114,205,40,131,222,60,151,242,77,168,3,97,188,23,114,205,40,134,225,60,151,242,77,171,6,97,188,23,114,208,43,134,225,60,151,245,80,171,6,97,188,26,117,208,43,134,225,63,154,245,80,171,6,100,191,26,117,208,43,137,228,63,154,245,80,174,9,100,191,26,117,211,46,137,228,63,154,248,83,174,9,100,191,29,120,211,46,137,228,66,157,248,83,174,9,103,194,29,120,211,46,140,231,66,157,248,83,177,12,103,194,29,120,214,49,140,231,66,157,251,86,177,12,103,194,32,123,214,49,140,231,69,160,251,86,177,12,106,197,32,123,214,49,143,234,69,160,251,86,180,15,106,197,32,123,217,52,143,234,69,160,254,89,180,15,106,197,35,126,217,52,143,234,72,163,254,89,180,15,109,200,35,126,217,52,146,237,72,163,254,89,183,18,109,200,35,126,220,55,146,237,72,163,1,92,183,18,109,200,38,129,220,55,146,237,75,166,1,92,183,18,112,203,38,129,220,55,149,240,75,166,1,92,186,21,112,203,38,129,223,58,149,240,75,166,4,95,186,21,112,203,41,132,223,58,149,240,78,169,4,95,186,21,115,206,41,132,223,58,152,243,78,169,4,95,189,24,115,206,41,132,226,61,152,243,78,169,7,98,189,24,115,206,44,135,226,61,152,243,81,172,7,98,189,24,118,209,44,135,226,61,155,246,81,172,7,98,192,27,118,209,44,135,229,64,155,246,81,172,10,101,192,27,118,209,47,138,229,64,155,246,84,175,10,101,192,27,121,212,47,138,229,64,158,249,84,175,10,101,195,30,121,212,47,138,232,67,158,249,84,175,13,104,195,30,121,212,50,141,232,67,158,249,87,178,13,104,195,30,124,215,50,141,232,67,161,252,87,178,13,104,198,33,124,215,50,141,235,70,161,252,87,178,16,107,198,33,124,215,53,144,235,70,161,252,90,181,16,107,198,33,127,218,53,144,235,70,164,255,90,181,16,107,201,36,127,218,53,144,238,73,164,255,90,181,19,110,201,36,127,218,56,147,238,73,164,255,93,184,19,110,201,36,130,221,56,147,238,73,167,2,93,184,19,110,204,39,130,221,56,147,203,185,162,148,230,163,218,27,122,19,198,122,85,70,30,158,82,118,85,105,153,56,87,26,203,155,178,18,173,104,208,49,40,232,217,175,39,118,168,37,194,220,213,33,54,37,243,33,153,60,255,244,45,71,54,49,191,42,98,141};
                var rsGf = new SDRCrew.Web.Services.Dab.DabReedSolomon(8, 0x11D, 0, 1, 10);
                var rsDims = 6;
                for (var j = 0; j < rsDims; j++)
                {
                    var rsIn = new byte[120];
                    var rsOut = new byte[110];
                    for (var k = 0; k < 120; k++) rsIn[k] = frameBytes[(0 + j + k * rsDims) % (rsDims * 120)];
                    var ler = rsGf.Decode(rsIn, rsOut, 135);
                    Console.WriteLine($"codeword {j}: ler={ler}");
                }
                return;
            }

            if (Array.IndexOf(args, "--dab-test-rs") >= 0)
            {
                var corrupted = new byte[] {11,48,85,133,159,196,233,14,51,88,125,162,199,236,17,54,91,128,165,202,186,20,57,94,131,168,205,242,23,60,97,134,171,208,245,26,63,100,137,174,211,248,29,66,103,140,177,214,251,32,69,106,143,180,217,254,35,72,109,146,183,220,1,38,75,112,149,186,223,4,41,78,115,152,189,226,7,44,81,118,155,192,229,10,47,84,121,158,195,232,13,50,87,124,161,198,235,16,53,90,112,164,201,238,19,56,93,130,167,204,203,218,85,85,203,208,39,213,153,54};
                var payload = new byte[] {11,48,85,122,159,196,233,14,51,88,125,162,199,236,17,54,91,128,165,202,239,20,57,94,131,168,205,242,23,60,97,134,171,208,245,26,63,100,137,174,211,248,29,66,103,140,177,214,251,32,69,106,143,180,217,254,35,72,109,146,183,220,1,38,75,112,149,186,223,4,41,78,115,152,189,226,7,44,81,118,155,192,229,10,47,84,121,158,195,232,13,50,87,124,161,198,235,16,53,90,127,164,201,238,19,56,93,130,167,204};
                var rs = new SDRCrew.Web.Services.Dab.DabReedSolomon(8, 0x11D, 0, 1, 10);
                var decoded = new byte[110];
                var errs = rs.Decode(corrupted, decoded, 135);
                Console.WriteLine($"errs={errs}");
                var matches = true;
                for (var i = 0; i < 110; i++) if (decoded[i] != payload[i]) matches = false;
                Console.WriteLine($"decoded matches payload: {(matches ? 1 : 0)}");
                return;
            }

            if (Array.IndexOf(args, "--dab-test-eep") >= 0)
            {
                var indexTable = SDRCrew.Web.Services.Dab.DabMscProtection.BuildEepIndexTable(48, 2, out var infoBits);
                var trueCount = 0;
                foreach (var b in indexTable) if (b) trueCount++;
                Console.WriteLine($"total={indexTable.Length} infoBits={infoBits} trueCount={trueCount}");
                Console.WriteLine("first 40: " + string.Concat(indexTable[..40].Select(b => b ? "1" : "0")));
                Console.WriteLine("last 40: " + string.Concat(indexTable[^40..].Select(b => b ? "1" : "0")));
                return;
            }

            if (Array.IndexOf(args, "--dab-test-interleaver") >= 0)
            {
                var deint = new SDRCrew.Web.Services.Dab.DabTimeDeinterleaver(8);
                for (var cif = 0; cif < 20; cif++)
                {
                    var data = new sbyte[8];
                    for (var i = 0; i < 8; i++) data[i] = (sbyte)cif;
                    var output = deint.Push(data);
                    if (output == null) { Console.WriteLine($"cif={cif}: (priming, no output)"); continue; }
                    Console.WriteLine($"cif={cif}: output=[{string.Join(",", output)}]");
                }
                return;
            }

            if (Array.IndexOf(args, "--dab-test-firecode") >= 0)
            {
                var v1 = new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
                var v2 = new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };
                var v3 = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 };
                var v4 = new byte[] { 0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC, 0xDE, 0xF0, 0x11, 0x22, 0x33 };
                var v5 = new byte[] { 100, 200, 50, 25, 75, 125, 175, 225, 10, 20, 30 };
                Console.WriteLine($"v1: {(SDRCrew.Web.Services.Dab.DabFirecode.Check(v1, 0) ? 1 : 0)}");
                Console.WriteLine($"v2: {(SDRCrew.Web.Services.Dab.DabFirecode.Check(v2, 0) ? 1 : 0)}");
                Console.WriteLine($"v3: {(SDRCrew.Web.Services.Dab.DabFirecode.Check(v3, 0) ? 1 : 0)}");
                Console.WriteLine($"v4: {(SDRCrew.Web.Services.Dab.DabFirecode.Check(v4, 0) ? 1 : 0)}");
                Console.WriteLine($"v5: {(SDRCrew.Web.Services.Dab.DabFirecode.Check(v5, 0) ? 1 : 0)}");
                return;
            }

            // dotnet run -- --dab-list-services <path>
            if (Array.IndexOf(args, "--dab-list-services") >= 0)
            {
                var idx = Array.IndexOf(args, "--dab-list-services");
                var inFile = args[idx + 1];
                var engine = new DabEngine(new EventBroadcaster());
                var result = engine.DecodeFileAsync(inFile, default).GetAwaiter().GetResult();
                Console.WriteLine(result);
                Console.WriteLine(engine.DumpServicesAndSubChannels());
                return;
            }

            // dotnet run -- --dab-decode-audio <path> <SId-hex-or-dec> <outFile>
            if (Array.IndexOf(args, "--dab-decode-audio") >= 0)
            {
                var idx = Array.IndexOf(args, "--dab-decode-audio");
                var inFile = args[idx + 1];
                var sidArg = args[idx + 2];
                var sid = sidArg.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? Convert.ToUInt32(sidArg, 16)
                    : uint.Parse(sidArg);
                var outFile = args[idx + 3];
                var sampleOffsetBase = args.Length > idx + 4 ? long.Parse(args[idx + 4]) : 0L;
                var engine = new DabEngine(new EventBroadcaster());
                var result = engine.DecodeAudioAsync(inFile, sid, outFile, default, true, sampleOffsetBase).GetAwaiter().GetResult();
                Console.WriteLine(result);
                return;
            }

            // Tries all 8 combinations of the remaining bit-decision conventions (see
            // DabEngine.SweepBitConventionsAsync) against a capture file in one pass. Usage:
            //   dotnet run -- --dab-sweep-bits <path>
            if (Array.IndexOf(args, "--dab-sweep-bits") >= 0)
            {
                var idx = Array.IndexOf(args, "--dab-sweep-bits");
                var inFile = args[idx + 1];
                var restArgs = args.Skip(idx + 2).ToArray();
                var usePreciseSweep = !restArgs.Contains("legacy-null-search");
                var perCarrierSweep = restArgs.Contains("percarrier");
                var engine = new DabEngine(new EventBroadcaster());
                var result = engine.SweepBitConventionsAsync(inFile, default, usePreciseSweep, perCarrierSweep).GetAwaiter().GetResult();
                Console.WriteLine(result);
                return;
            }

            // Wide-range matched-filter-magnitude vs absCoherence scan for one frame (see
            // DabEngine.ScanWideLagCoherenceAsync) - checks whether the round-15 "comb ambiguity"
            // (period-128-sample near-ties in matched-filter magnitude) is causing the narrow
            // +-252 search to lock onto a magnitude-winning but content-wrong lag. Usage:
            //   dotnet run -- --dab-scan-wide-lag <inFile> <frameNumber>
            // Tests whether the true PRS sits a whole number of symbol periods away from the
            // currently-chosen position (see DabEngine.ScanSymbolOffsetAsync). Usage:
            //   dotnet run -- --dab-scan-symbol-offset <inFile> <frameNumber>
            // Tries REAL FIC decode (all 16 conventions) at every symbol offset within +-one frame
            // (see DabEngine.ScanSymbolOffsetDecodeAsync) - the decisive, multipath-immune version
            // of the symbol-position question. Usage:
            //   dotnet run -- --dab-scan-symbol-offset-decode <inFile> <frameNumber> [maxK]
            // Widens AcquireSyncAsync's matched-filter timing search from +-252 samples to the
            // full [0, T_u) range, matching dab-cmdline's own search width (see
            // DabEngine.ScanWideAcquireSyncAsync). Usage:
            //   dotnet run -- --dab-scan-wide-acquiresync <inFile> <frameNumber>
            // Direct real-FIC-decode test at a specific (shift, lag) candidate (see
            // DabEngine.TestSpecificLagDecodeAsync). Usage:
            //   dotnet run -- --dab-test-lag <inFile> <frameNumber> <shift> <lag>
            // Decisive isolation test: feeds a KNOWN-GOOD 2304-value codeword (dumped from
            // dab-cmdline's own fic-handler.cpp right where ITS OWN CRC passes) into this
            // project's own DabFicDecoder, completely bypassing this project's own OFDM/sync
            // front-end. If this project's Viterbi/descramble/CRC pipeline is correct, it MUST
            // also recover a valid FIB from data another real decoder already proved is correct -
            // if it doesn't, the bug is provably downstream of sync/FFT, not in it. Tries direct
            // copy and negated-sign conventions, since dab-cmdline's own polarity convention for
            // ibits[] was only inferred by reading code, never confirmed. Usage:
            //   dotnet run -- --dab-test-known-good-codeword <csvFile> <lineIndex>
            // Fine (+-40 sample) Viterbi-metric sweep around the chosen PRS position (see
            // DabEngine.ScanFineMetricAsync). Usage:
            //   dotnet run -- --dab-scan-fine-metric <inFile> <frameNumber>
            if (Array.IndexOf(args, "--dab-scan-fine-metric") >= 0)
            {
                var idxm = Array.IndexOf(args, "--dab-scan-fine-metric");
                var inFileM = args[idxm + 1];
                var frameNumberM = int.Parse(args[idxm + 2]);
                var engineM = new DabEngine(new EventBroadcaster());
                var resultM = engineM.ScanFineMetricAsync(inFileM, frameNumberM, default).GetAwaiter().GetResult();
                Console.WriteLine(resultM);
                return;
            }

            // dotnet run -- --dab-test-null-precise <inFile> <skipFrames>
            if (Array.IndexOf(args, "--dab-test-null-precise") >= 0)
            {
                var idxn = Array.IndexOf(args, "--dab-test-null-precise");
                var inFileN = args[idxn + 1];
                var skipFramesN = int.Parse(args[idxn + 2]);
                const int frameSamplesN = 196_608;
                const int bytesPerSample = 2;
                using var fsN = File.OpenRead(inFileN);
                fsN.Seek((long)skipFramesN * frameSamplesN * bytesPerSample, SeekOrigin.Begin);
                var readerN = new SDRCrew.Web.Services.Dab.DabSampleReader(fsN);
                var okN = readerN.WaitForNullSymbolPreciseAsync(default).GetAwaiter().GetResult();
                Console.WriteLine($"skipFrames={skipFramesN}: found={okN}");
                return;
            }

            if (Array.IndexOf(args, "--dab-test-known-good-codeword") >= 0)
            {
                var idxg = Array.IndexOf(args, "--dab-test-known-good-codeword");
                var csvFile = args[idxg + 1];
                var lineIndex = int.Parse(args[idxg + 2]);
                var lines2 = File.ReadAllLines(csvFile);
                var parts = lines2[lineIndex].Split(',');
                var ficnoTag = parts[0];
                var values = new int[2304];
                for (var i = 0; i < 2304; i++) values[i] = int.Parse(parts[i + 1]);
                Console.WriteLine($"Loaded codeword tag={ficnoTag}, first 10 values: {string.Join(",", values[..10])}, min={values.Min()}, max={values.Max()}");

                foreach (var negate in new[] { false, true })
                {
                    var frameBits = new sbyte[9216];
                    for (var i = 0; i < 2304; i++)
                    {
                        var v = negate ? -values[i] : values[i];
                        frameBits[i] = (sbyte)Math.Clamp(v, -127, 127);
                    }
                    var fic = new DabFicDecoder();
                    fic.ProcessFrame(frameBits);
                    Console.WriteLine($"negate={negate}: fibsOk={fic.FibsOk}, fibsFailed={fic.FibsFailed}, metrics=[{string.Join(",", fic.LastMetrics)}], ensemble='{fic.Ensemble.Label}'");
                }
                return;
            }

            if (Array.IndexOf(args, "--dab-test-lag") >= 0)
            {
                var idxl = Array.IndexOf(args, "--dab-test-lag");
                var inFileL = args[idxl + 1];
                var frameNumberL = int.Parse(args[idxl + 2]);
                var shiftL = int.Parse(args[idxl + 3]);
                var lagL = int.Parse(args[idxl + 4]);
                var engineL = new DabEngine(new EventBroadcaster());
                var resultL = engineL.TestSpecificLagDecodeAsync(inFileL, frameNumberL, shiftL, lagL, default).GetAwaiter().GetResult();
                Console.WriteLine(resultL);
                return;
            }

            if (Array.IndexOf(args, "--dab-blind-prs-scan") >= 0)
            {
                var idxb = Array.IndexOf(args, "--dab-blind-prs-scan");
                var inFileB = args[idxb + 1];
                var startSampleB = long.Parse(args[idxb + 2]);
                var rangeSamplesB = int.Parse(args[idxb + 3]);
                var engineB = new DabEngine(new EventBroadcaster());
                var resultB = engineB.BlindAbsolutePrsScanAsync(inFileB, startSampleB, rangeSamplesB, default).GetAwaiter().GetResult();
                Console.WriteLine(resultB);
                return;
            }

            if (Array.IndexOf(args, "--dab-test-absolute-position") >= 0)
            {
                var idxa = Array.IndexOf(args, "--dab-test-absolute-position");
                var inFileA = args[idxa + 1];
                var absPosA = long.Parse(args[idxa + 2]);
                var shiftKHzA = args.Length > idxa + 3 ? int.Parse(args[idxa + 3]) : 0;
                var fineHzA = args.Length > idxa + 4 ? double.Parse(args[idxa + 4]) : 0.0;
                var slopeA = args.Length > idxa + 5 ? double.Parse(args[idxa + 5]) : 0.0;
                var engineA = new DabEngine(new EventBroadcaster());
                var resultA = engineA.TestAbsolutePositionDecodeAsync(inFileA, absPosA, shiftKHzA, default, fineHzA, slopeA).GetAwaiter().GetResult();
                Console.WriteLine(resultA);
                return;
            }

            if (Array.IndexOf(args, "--dab-scan-wide-acquiresync") >= 0)
            {
                var idxw = Array.IndexOf(args, "--dab-scan-wide-acquiresync");
                var inFileW = args[idxw + 1];
                var frameNumberW = int.Parse(args[idxw + 2]);
                var engineW = new DabEngine(new EventBroadcaster());
                var resultW = engineW.ScanWideAcquireSyncAsync(inFileW, frameNumberW, default).GetAwaiter().GetResult();
                Console.WriteLine(resultW);
                return;
            }

            if (Array.IndexOf(args, "--dab-scan-symbol-offset-decode") >= 0)
            {
                var idxd = Array.IndexOf(args, "--dab-scan-symbol-offset-decode");
                var inFileD = args[idxd + 1];
                var frameNumberD = int.Parse(args[idxd + 2]);
                var maxKD = args.Length > idxd + 3 ? int.Parse(args[idxd + 3]) : 76;
                var engineD = new DabEngine(new EventBroadcaster());
                var resultD = engineD.ScanSymbolOffsetDecodeAsync(inFileD, frameNumberD, default, maxKD).GetAwaiter().GetResult();
                Console.WriteLine(resultD);
                return;
            }

            if (Array.IndexOf(args, "--dab-scan-symbol-offset") >= 0)
            {
                var idx0 = Array.IndexOf(args, "--dab-scan-symbol-offset");
                var inFile0 = args[idx0 + 1];
                var frameNumber0 = int.Parse(args[idx0 + 2]);
                var engine0 = new DabEngine(new EventBroadcaster());
                var result0 = engine0.ScanSymbolOffsetAsync(inFile0, frameNumber0, default).GetAwaiter().GetResult();
                Console.WriteLine(result0);
                return;
            }

            if (Array.IndexOf(args, "--dab-scan-wide-lag") >= 0)
            {
                var idx = Array.IndexOf(args, "--dab-scan-wide-lag");
                var inFile = args[idx + 1];
                var frameNumber = int.Parse(args[idx + 2]);
                var halfRange = args.Length > idx + 3 ? int.Parse(args[idx + 3]) : 2000;
                var step = args.Length > idx + 4 ? int.Parse(args[idx + 4]) : 4;
                var engine = new DabEngine(new EventBroadcaster());
                var result = engine.ScanWideLagCoherenceAsync(inFile, frameNumber, default, halfRange, step).GetAwaiter().GetResult();
                Console.WriteLine(result);
                return;
            }

            // Dumps every FIC symbol's quantized soft bits to a text file for cross-correlation
            // against an independent decoder's own intermediate values (see
            // DabEngine.DumpSoftBitsAsync). Usage: dotnet run -- --dab-dump-softbits <inFile> <outFile>
            if (Array.IndexOf(args, "--dab-dump-softbits") >= 0)
            {
                var idx = Array.IndexOf(args, "--dab-dump-softbits");
                var inFile = args[idx + 1];
                var outFile = args[idx + 2];
                var engine = new DabEngine(new EventBroadcaster());
                var result = engine.DumpSoftBitsAsync(inFile, outFile, default).GetAwaiter().GetResult();
                Console.WriteLine(result);
                return;
            }

            // Re-verifies which symbol is really the PRS against a capture file (see
            // DabEngine.VerifySymbolPositionAsync). Usage: dotnet run -- --dab-verify-symbol <path>
            if (Array.IndexOf(args, "--dab-verify-symbol") >= 0)
            {
                var idx = Array.IndexOf(args, "--dab-verify-symbol");
                var inFile = args[idx + 1];
                var engine = new DabEngine(new EventBroadcaster());
                var result = engine.VerifySymbolPositionAsync(inFile, default).GetAwaiter().GetResult();
                Console.WriteLine(result);
                return;
            }

            // TEMP diagnostic: fine +-15 sample sweep of the PRS extraction point, measuring the
            // resulting PRS-vs-L2 differential fold at each candidate (see DabEngine.ScanFineLagFoldAsync).
            // Usage: dotnet run -- --dab-scan-fine-lag <path>
            if (Array.IndexOf(args, "--dab-scan-fine-lag") >= 0)
            {
                var idx = Array.IndexOf(args, "--dab-scan-fine-lag");
                var inFile = args[idx + 1];
                var engine = new DabEngine(new EventBroadcaster());
                var result = engine.ScanFineLagFoldAsync(inFile, default).GetAwaiter().GetResult();
                Console.WriteLine(result);
                return;
            }

            // TEMP diagnostic: wide (+-3000 sample) timing scan at a known frequency shift, to
            // check for a bigger-than-expected bias in the null-detector's own timing anchor (see
            // DabEngine.ScanWideTimingAsync). Usage: dotnet run -- --dab-scan-timing <path> <shiftBins>
            if (Array.IndexOf(args, "--dab-scan-timing") >= 0)
            {
                var idx = Array.IndexOf(args, "--dab-scan-timing");
                var inFile = args[idx + 1];
                var shiftBins = int.Parse(args[idx + 2]);
                var engine = new DabEngine(new EventBroadcaster());
                var result = engine.ScanWideTimingAsync(inFile, shiftBins, default).GetAwaiter().GetResult();
                Console.WriteLine(result);
                return;
            }

            // Reports the raw byte-level DC bias of a capture file - checks whether the
            // (byte-127.38)/128.0 conversion constant (calibrated from Qt-DAB's own source, not
            // measured on this specific dongle) actually zeroes out the mean, or leaves a residual
            // bias. Usage: dotnet run -- --dab-check-dc <path>
            if (Array.IndexOf(args, "--dab-check-dc") >= 0)
            {
                var idx = Array.IndexOf(args, "--dab-check-dc");
                var inFile = args[idx + 1];
                using var fs = File.OpenRead(inFile);
                var buf = new byte[2_000_000];
                var read = fs.Read(buf, 0, buf.Length);
                double sumI = 0, sumQ = 0;
                var n = read / 2;
                for (var i = 0; i < n; i++) { sumI += buf[i * 2]; sumQ += buf[i * 2 + 1]; }
                var meanI = sumI / n;
                var meanQ = sumQ / n;
                Console.WriteLine($"Over {n} samples: mean raw I byte = {meanI:F4}, mean raw Q byte = {meanQ:F4} (Qt-DAB's constant assumes 127.38)");
                Console.WriteLine($"Post-conversion DC bias with 127.38: I={(meanI - 127.38) / 128.0:F5}, Q={(meanQ - 127.38) / 128.0:F5}");
                return;
            }

            // Checks for I/Q gain/phase imbalance - a real, common RTL-SDR front-end impairment
            // (unequal I/Q channel gain and/or non-90-degree phase between them) that would
            // degrade PRS coherence exactly the way measured this session without being any of
            // the conventions already ruled out. Reports E[I^2], E[Q^2] (should be equal if
            // balanced) and the I/Q correlation coefficient (should be ~0 if balanced - nonzero
            // means the two channels aren't orthogonal). Usage: dotnet run -- --dab-check-iq-balance <path>
            if (Array.IndexOf(args, "--dab-check-iq-balance") >= 0)
            {
                var idx = Array.IndexOf(args, "--dab-check-iq-balance");
                var inFile = args[idx + 1];
                using var fs = File.OpenRead(inFile);
                var buf = new byte[4_000_000];
                var read = fs.Read(buf, 0, buf.Length);
                var n = read / 2;
                double sumI = 0, sumQ = 0, sumII = 0, sumQQ = 0, sumIQ = 0;
                var iVals = new double[n];
                var qVals = new double[n];
                for (var i = 0; i < n; i++)
                {
                    var iv = (buf[i * 2] - 127.38) / 128.0;
                    var qv = (buf[i * 2 + 1] - 127.38) / 128.0;
                    iVals[i] = iv; qVals[i] = qv;
                    sumI += iv; sumQ += qv;
                }
                var meanIv = sumI / n; var meanQv = sumQ / n;
                for (var i = 0; i < n; i++)
                {
                    var iv = iVals[i] - meanIv;
                    var qv = qVals[i] - meanQv;
                    sumII += iv * iv; sumQQ += qv * qv; sumIQ += iv * qv;
                }
                var rii = sumII / n; var rqq = sumQQ / n; var riq = sumIQ / n;
                var gainRatio = Math.Sqrt(rqq / rii);
                var corrCoeff = riq / Math.Sqrt(rii * rqq);
                Console.WriteLine($"Over {n} samples: E[I^2]={rii:F6}, E[Q^2]={rqq:F6}, gain ratio Q/I={gainRatio:F4} (1.0 = balanced)");
                Console.WriteLine($"E[I*Q]={riq:F6}, correlation coefficient={corrCoeff:F4} (0.0 = balanced/orthogonal)");
                return;
            }

            // The browser UI that used to be served from here was removed: SDRCrew.Desktop is the application. This
            // project's own executable only offers the diagnostic switches above (--dab-selftest, ...).
            Console.WriteLine("SDRCrew.Web non ha più un'interfaccia: usa SDRCrew.Desktop. Opzioni diagnostiche disponibili: --dab-selftest, --tone-selftest, ...");
        }

        private static async Task CaptureRawIqAsync(int deviceIndex, long frequencyHz, double seconds, string outFile)
        {
            const int sampleRateHz = 2_048_000;
            var totalBytes = (long)(seconds * sampleRateHz * 2); // 2 bytes/sample (I+Q, 8-bit each)

            // asynchronous USB reads, as the app's helper process does: the hub's in-process server reads one block at a time and loses samples in between
            using var server = RtlDeviceServer.Open(deviceIndex, asyncMode: true);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, server.Port);

            using var stream = client.GetStream();
            var header = new byte[12];
            var headerOffset = 0;
            while (headerOffset < header.Length)
            {
                var read = await stream.ReadAsync(header.AsMemory(headerOffset));
                if (read == 0) { Console.Error.WriteLine("The dongle server closed before sending its header."); return; }
                headerOffset += read;
            }

            void SendCommand(byte cmd, long param)
            {
                var buf = new byte[5];
                buf[0] = cmd;
                var p = (uint)param;
                buf[1] = (byte)(p >> 24); buf[2] = (byte)(p >> 16); buf[3] = (byte)(p >> 8); buf[4] = (byte)p;
                stream.Write(buf, 0, buf.Length);
            }

            SendCommand(0x02, sampleRateHz);
            SendCommand(0x01, (uint)frequencyHz);
            SendCommand(0x03, 1); // manual gain - matches DabEngine
            SendCommand(0x04, 496); // 49.6dB

            Console.WriteLine($"Capturing {seconds}s ({totalBytes} bytes) at {frequencyHz / 1e6:F3}MHz to {outFile}...");

            await using var outStream = File.Create(outFile);
            var buffer = new byte[65536];
            long written = 0;
            while (written < totalBytes)
            {
                var toRead = (int)Math.Min(buffer.Length, totalBytes - written);
                var read = await stream.ReadAsync(buffer.AsMemory(0, toRead));
                if (read == 0) { Console.Error.WriteLine("Stream ended early."); break; }
                await outStream.WriteAsync(buffer.AsMemory(0, read));
                written += read;
            }

            Console.WriteLine($"Done: {written} bytes written to {outFile}.");

        }
    }
}
