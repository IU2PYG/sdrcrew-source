using System.Text.RegularExpressions;
using SDRCrew.Web.Services.Ftx;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native FT8 / FT4. Real recordings (research_notes/samples/ft8, from the MIT-licensed ft8_lib test set, with the WSJT-X decodes next to them) and signals built by our own encoder.
public class FtxNativeTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public FtxNativeTests(Xunit.Abstractions.ITestOutputHelper o) { _out = o; }

    // the long measurements (sweeps, diagnostics, every recording) run only with FTX_HEAVY=1; the normal run uses every fourth recording
    private static bool Heavy => Environment.GetEnvironmentVariable("FTX_HEAVY") == "1";

    private static string? SampleDir()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir))
        { var p = Path.Combine(dir, "research_notes", "samples", "ft8"); if (Directory.Exists(p)) return p; }
        return null;
    }

    private static float[] Wav(string path)
    {
        var b = File.ReadAllBytes(path); var pos = 12; int dataAt = -1, dataLen = 0;
        while (pos + 8 <= b.Length) { var id = System.Text.Encoding.ASCII.GetString(b, pos, 4); var len = BitConverter.ToInt32(b, pos + 4); if (id == "data") { dataAt = pos + 8; dataLen = Math.Min(len, b.Length - dataAt); break; } pos += 8 + len + (len & 1); }
        var n = dataLen / 2; var f = new float[n]; for (var i = 0; i < n; i++) f[i] = BitConverter.ToInt16(b, dataAt + 2 * i) / 32768f; return f;
    }

    // WSJT-X line: "HHMMSS snr dt freq ~  message   (country)"
    private static List<(int Snr, double Dt, int Freq, string Text)> Expected(string txt)
    {
        var list = new List<(int, double, int, string)>();
        foreach (var line in File.ReadAllLines(txt))
        {
            var m = Regex.Match(line, @"^\d{6}\s+(-?\d+)\s+(-?[\d.]+)\s+(\d+)\s+~\s+(.*?)\s*$"); if (!m.Success) continue;
            var text = Regex.Replace(m.Groups[4].Value, @"\s{2,}.*$", "").Trim();       // the country name follows after a wide gap
            list.Add((int.Parse(m.Groups[1].Value), double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture), int.Parse(m.Groups[3].Value), text));
        }
        return list;
    }

    // a slot of audio with several signals in white noise; snrDb is in 2500 Hz as WSJT-X reports it
    private static float[] Slot(FtxProtocol proto, (byte[] Payload, double Freq, double Start, double SnrDb)[] signals, double slotSeconds, int seed, double sigma = 0.05)
    {
        const int Fs = 12000; var rng = new Random(seed); var n = (int)(slotSeconds * Fs); var x = new float[n]; var fine = new FtxFine(proto, Fs);
        double Gauss() { double u1 = 1 - rng.NextDouble(), u2 = rng.NextDouble(); return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2); }
        for (var i = 0; i < n; i++) x[i] = (float)(sigma * Gauss());
        var n0 = 2 * sigma * sigma / Fs;
        foreach (var (payload, freq, start, snr) in signals)
        {
            var tones = FtxCodec.Tones(payload, proto); var amp = Math.Sqrt(2 * Math.Pow(10, snr / 10) * n0 * 2500);
            var first = (int)Math.Max(0, Math.Floor(start * Fs)); var last = (int)Math.Min(n - 1, Math.Ceiling((start + (tones.Length + 1) * fine.SymbolPeriod) * Fs));
            var ph = fine.Phase(tones, freq, first / (double)Fs - start, Fs, last - first + 1);
            // ramp the first and last symbols (a raised cosine over an eighth of a symbol), as the real transmitters do
            for (var i = first; i <= last; i++) { var t = i / (double)Fs - start; var env = 1.0; var ramp = fine.SymbolPeriod / 8; var end = tones.Length * fine.SymbolPeriod; if (t < 0 || t > end) env = 0; else if (t < ramp) env = 0.5 - 0.5 * Math.Cos(Math.PI * t / ramp); else if (t > end - ramp) env = 0.5 - 0.5 * Math.Cos(Math.PI * (end - t) / ramp); x[i] += (float)(amp * env * Math.Cos(ph[i - first])); }
        }
        return x;
    }

    private static string WriteWav(string path, float[] x)
    {
        using var w = new BinaryWriter(File.Create(path)); var bytes = x.Length * 2;
        w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(12000); w.Write(24000); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(bytes);
        foreach (var v in x) w.Write((short)Math.Clamp(v * 32768, -32768, 32767));
        return path;
    }

    private static readonly (string To, string De, string Extra)[] Msgs =
    {
        ("CQ", "IU2PYG", "JN45"), ("IU2PYG", "K1ABC", "-12"), ("K1ABC", "IU2PYG", "R-09"), ("CQ", "JA1XYZ", "PM95"), ("W9XYZ", "G4ABC", "RR73"), ("DL1ABC", "OH2XYZ", "73"),
    };

    [Theory]
    [InlineData(FtxProtocol.Ft8, 15.0)]
    [InlineData(FtxProtocol.Ft4, 7.5)]
    [InlineData(FtxProtocol.Ft2, 3.75)]
    public void Our_own_signals_are_decoded_and_written_for_jt9(FtxProtocol proto, double slot)
    {
        var sigs = Msgs.Select((m, i) => (FtxMessage.PackStandard(m.To, m.De, m.Extra), 600.0 + i * 410 + (i % 3) * 1.7, (proto == FtxProtocol.Ft8 ? 0.5 : 0.3) + (i % 3) * (proto == FtxProtocol.Ft2 ? 0.02 : 0.05), -4.0 - i * 3)).ToArray();
        var x = Slot(proto, sigs, slot, 11);
        var dir = Path.Combine(Path.GetTempPath(), "ftx_synth"); Directory.CreateDirectory(dir);
        WriteWav(Path.Combine(dir, $"{proto.ToString().ToLower()}_231118_120000.wav"), x);
        var got = new FtxDecoder(proto).Decode(x); var h = new FtxCallsignHash();
        foreach (var g in got) _out.WriteLine($"  {g.SnrDb,5:0.0} dB {g.TimeSeconds - 0.5,5:0.00} s {g.FrequencyHz,7:0.0} Hz  {g.Text}");
        foreach (var (m, i) in Msgs.Select((m, i) => (m, i)).Where(t => t.i < 4))
            Assert.Contains(got, g => g.Text == $"{m.To} {m.De} {m.Extra}");
        _out.WriteLine("written to " + dir);
    }

    [Theory]
    [InlineData(FtxProtocol.Ft8, 15.0)]
    [InlineData(FtxProtocol.Ft4, 7.5)]
    [InlineData(FtxProtocol.Ft2, 3.75)]
    public void Sensitivity_of_a_single_signal(FtxProtocol proto, double slot)
    {
        var payload = FtxMessage.PackStandard("CQ", "IU2PYG", "JN45"); var text = "CQ IU2PYG JN45";
        var dir = Path.Combine(Path.GetTempPath(), "ftx_sens"); Directory.CreateDirectory(dir);
        foreach (var snr in proto == FtxProtocol.Ft2 ? (Heavy ? new[] { -8.0, -10.0, -12.0, -13.0, -14.0, -16.0 } : new[] { -8.0, -10.0 }) : proto == FtxProtocol.Ft8 ? (Heavy ? new[] { -18.0, -20.0, -21.0, -22.0, -23.0, -24.0 } : new[] { -18.0, -20.0 }) : (Heavy ? new[] { -14.0, -16.0, -17.0, -18.0, -19.0, -20.0 } : new[] { -14.0, -16.0 }))
        {
            var ok = 0; const int Runs = 12; var okSeeds = "";
            for (var seed = 0; seed < Runs; seed++)
            {
                var x = Slot(proto, new[] { (payload, 1500.0 + seed * 3.3, 0.5 + (seed % 5) * 0.03, snr) }, slot, 100 + seed);
                if (seed < 4 || Environment.GetEnvironmentVariable("FTX_WRITEALL") == "1") WriteWav(Path.Combine(dir, $"{proto.ToString().ToLower()}_snr{(int)-snr}_s{seed:00}_231118_12{seed:00}00.wav"), x);
                if (new FtxDecoder(proto).Decode(x).Any(g => g.Text == text)) { ok++; okSeeds += " " + seed; }
            }
            _out.WriteLine($"{proto} {snr} dB: {ok}/{Runs}  ok seeds:{okSeeds}");
            if (snr == (proto == FtxProtocol.Ft8 ? -18.0 : proto == FtxProtocol.Ft2 ? -8.0 : -14.0)) Assert.Equal(Runs, ok);
            if (snr == (proto == FtxProtocol.Ft8 ? -20.0 : proto == FtxProtocol.Ft2 ? -10.0 : -16.0)) Assert.True(ok >= 5);
        }
    }

    /// <summary>Synthetic single CQ signals at one SNR (FTX_SNR, default -22), seeds as in the sensitivity test: with the exact alignment, which of BP / OSD / a-priori decoding reads each one, and how many hard-decision bit errors the best soft-decision set has.</summary>
    [Fact]
    public void Debug_weak_synthetic_perfect_sync()
    {
        var env = Environment.GetEnvironmentVariable("FTX_SNR"); if (env == null) return;
        var snr = double.Parse(env, System.Globalization.CultureInfo.InvariantCulture);
        var payload = FtxMessage.PackStandard("CQ", "IU2PYG", "JN45"); var tones = FtxCodec.Tones(payload, FtxProtocol.Ft8);
        var truth = FtxCodec.Encode174(FtxCodec.AddCrc(payload)); var fine = new FtxFine(FtxProtocol.Ft8, 12000);
        var apBits = new List<(int, byte)>(); { var n28 = FtxMessage.Pack28Call("CQ"); for (var i = 0; i < 28; i++) apBits.Add((i, (byte)((n28 >> (27 - i)) & 1))); apBits.Add((28, 0)); apBits.Add((74, 0)); apBits.Add((75, 0)); apBits.Add((76, 1)); }
        for (var seed = 0; seed < 12; seed++)
        {
            var f0 = 1500.0 + seed * 3.3; var start = 0.5 + (seed % 5) * 0.03;
            var x = Slot(FtxProtocol.Ft8, new[] { (payload, f0, start, snr) }, 15.0, 100 + seed);
            var centre = f0 + 3.5 * 6.25; var startSample = (int)Math.Round((start - 0.2) * 12000);
            var y = fine.Extract(x, centre, startSample, (int)Math.Ceiling((80 * 0.16 + 0.4) * 200));
            var eps = (start - 0.2) - startSample / 12000.0; var c = fine.Amplitudes(y, 40, eps, -3.5 * 6.25);
            var names = new List<string>(); var sets = new List<float[]>();
            foreach (var nsym in new[] { 1, 2, 3 }) { sets.Add(fine.Llr(c, nsym)); names.Add("L" + nsym); sets.Add(fine.LlrExact(c, nsym)); names.Add("E" + nsym); }
            sets.Add(fine.LlrRatio(c)); names.Add("R1"); sets.Add(fine.LlrRatio(c, 2)); names.Add("R2"); sets.Add(fine.LlrRatio(c, 3)); names.Add("R3");
            var plain = new byte[174]; string bp = "", osd = "", ap = ""; var bestErr = 999; var bestName = "";
            for (var v = 0; v < sets.Count; v++)
            {
                var err = 0; for (var i = 0; i < 174; i++) if ((truth[i] != 0) != (sets[v][i] > 0)) err++; if (err < bestErr) { bestErr = err; bestName = names[v]; }
                if (FtxCodec.BpDecode(sets[v], 25, plain) == 0) bp += names[v] + " ";
                var b = FtxOsd.Decode(sets[v], 91, out _); if (b != null && b.SequenceEqual(truth)) osd += names[v] + " ";
                var max = sets[v].Max(Math.Abs); var forced = (float[])sets[v].Clone(); foreach (var (idx, bit) in apBits) forced[idx] = bit != 0 ? 1.5f * max : -1.5f * max;
                var ab = FtxCodec.BpDecode(forced, 25, plain) == 0 ? (byte[])plain.Clone() : FtxOsd.Decode(forced, 91, out _);
                if (ab != null && ab.Take(77).SequenceEqual(truth.Take(77))) ap += names[v] + " ";
            }
            string cinfo; { var dec = new FtxDecoder(FtxProtocol.Ft8); var wf = dec.BuildWaterfall(x); var cs = dec.FindCandidates(wf); var rank = cs.Select((cd, i) => (cd, i)).Where(t => Math.Abs((wf.MinBin + t.cd.FreqOffset + (double)t.cd.FreqSub / wf.FreqOsr) / 0.16 - f0) < 3).Take(3).ToList();
                cinfo = rank.Count == 0 ? "NO CANDIDATE" : string.Join(",", rank.Select(t => $"#{t.i}/{cs.Count} sc{t.cd.Score}")); }
            var sm = fine.SyncMatches(c); var s1 = fine.SearchSync(y, 40, 16, 3.0, 0.5); var s2 = fine.SearchSync(y, 40 + s1.Shift, 1, 0.5, 0.1, s1.DfHz); var ce = fine.Amplitudes(y, 40 + s1.Shift + s2.Shift, 0, -3.5 * 6.25 + s2.DfHz);
            FtxDecoder.Trace = Environment.GetEnvironmentVariable("FTX_TRACE") == "1" ? (m => { var fv = double.Parse(m.Split(' ')[2], System.Globalization.CultureInfo.InvariantCulture); if (Math.Abs(fv - f0) < 4) _out.WriteLine("    " + m); }) : null;
            var k1 = fine.SearchSyncCoherent(y, 40, 16, 3.0, 0.5); var k2 = fine.SearchSyncCoherent(y, 40 + k1.Shift, 1, 0.5, 0.1, k1.DfHz); var b1 = (Shift: k1.Shift + k2.Shift - (s1.Shift + s2.Shift), DfHz: k2.DfHz); var cb = fine.Amplitudes(y, 40 + s1.Shift + s2.Shift + b1.Shift, 0, -3.5 * 6.25 + b1.DfHz);
            string blindRes; { var sets3 = new List<float[]>(); foreach (var nsym in new[] { 1, 2, 3 }) { sets3.Add(fine.Llr(cb, nsym)); sets3.Add(fine.LlrExact(cb, nsym)); } sets3.Add(fine.LlrRatio(cb)); sets3.Add(fine.LlrRatio(cb, 2)); sets3.Add(fine.LlrRatio(cb, 3));
                int nb = 0, no = 0, na = 0; var pl = new byte[174]; var minErr = 999;
                foreach (var l in sets3) { var er = 0; for (var i = 0; i < 174; i++) if ((truth[i] != 0) != (l[i] > 0)) er++; minErr = Math.Min(minErr, er); if (FtxCodec.BpDecode(l, 25, pl) == 0) nb++; var b2 = FtxOsd.Decode(l, 91, out _); if (b2 != null && b2.SequenceEqual(truth)) no++;
                    var mx = l.Max(Math.Abs); var fo = (float[])l.Clone(); foreach (var (idx, bit) in apBits) fo[idx] = bit != 0 ? 1.5f * mx : -1.5f * mx; var ab2 = FtxCodec.BpDecode(fo, 25, pl) == 0 ? (byte[])pl.Clone() : FtxOsd.Decode(fo, 91, out _); if (ab2 != null && ab2.Take(77).SequenceEqual(truth.Take(77))) na++; }
                blindRes = $"coherent: minerr {minErr} BP {nb} OSD {no} AP {na} (shift {b1.Shift} df {b1.DfHz:0.0})"; }
            string estRes; { var sets2 = new List<float[]>(); foreach (var nsym in new[] { 1, 2, 3 }) { sets2.Add(fine.Llr(ce, nsym)); sets2.Add(fine.LlrExact(ce, nsym)); } sets2.Add(fine.LlrRatio(ce)); sets2.Add(fine.LlrRatio(ce, 2)); sets2.Add(fine.LlrRatio(ce, 3));
                int nb = 0, no = 0, na = 0; var pl = new byte[174]; var minErr = 999;
                foreach (var l in sets2) { var er = 0; for (var i = 0; i < 174; i++) if ((truth[i] != 0) != (l[i] > 0)) er++; minErr = Math.Min(minErr, er); if (FtxCodec.BpDecode(l, 25, pl) == 0) nb++; var b2 = FtxOsd.Decode(l, 91, out _); if (b2 != null && b2.SequenceEqual(truth)) no++;
                    var mx = l.Max(Math.Abs); var fo = (float[])l.Clone(); foreach (var (idx, bit) in apBits) fo[idx] = bit != 0 ? 1.5f * mx : -1.5f * mx; var ab2 = FtxCodec.BpDecode(fo, 25, pl) == 0 ? (byte[])pl.Clone() : FtxOsd.Decode(fo, 91, out _); if (ab2 != null && ab2.Take(77).SequenceEqual(truth.Take(77))) na++; }
                estRes = $"est-sync: minerr {minErr} BP {nb} OSD {no} AP {na}"; }
            var detected = new FtxDecoder(FtxProtocol.Ft8).Decode(x).Any(g => g.Text == "CQ IU2PYG JN45"); FtxDecoder.Trace = null;
            _out.WriteLine($"seed {seed:00}: min bit errors {bestErr} ({bestName}) | BP: {bp,-18}| OSD: {osd,-18}| AP: {ap,-18}| full {(detected ? "OK" : "-")} | cand {cinfo} | {estRes} | {blindRes} | sync true {sm}/21 est {fine.SyncMatches(ce)}/21 shift {s1.Shift + s2.Shift} df {s2.DfHz:0.0}");
        }
    }

    [Fact]
    public void Debug_trace_file()
    {
        var f = Environment.GetEnvironmentVariable("FTX_TRACEFILE"); if (f == null) return;
        var proto = Enum.Parse<FtxProtocol>(Environment.GetEnvironmentVariable("FTX_PROTO") ?? "Ft8", true);
        FtxDecoder.Trace = m => _out.WriteLine("  " + m);
        foreach (var g in new FtxDecoder(proto).Decode(Wav(f))) _out.WriteLine($"DECODED {g.SnrDb:0.0} dB {g.FrequencyHz:0.0} Hz {g.Text}");
        FtxDecoder.Trace = null;
    }

    [Fact]
    public void Diagnose_weak_signal_with_perfect_sync()
    {
        if (!Heavy) return;
        var payload = FtxMessage.PackStandard("CQ", "IU2PYG", "JN45"); var tones = FtxCodec.Tones(payload, FtxProtocol.Ft8);
        var fine = new FtxFine(FtxProtocol.Ft8, 12000);
        foreach (var snr in new[] { -20.0, -22.0, -23.0, -24.0 })
        {
            int bp = 0, osd = 0, coarse = 0, full = 0, bpEx2 = 0, osdEx2 = 0; const int Runs = 16;
            for (var seed = 0; seed < Runs; seed++)
            {
                var f0 = 1500.0 + seed * 3.3; var start = 0.5 + (seed % 5) * 0.03;
                var x = Slot(FtxProtocol.Ft8, new[] { (payload, f0, start, snr) }, 15.0, 100 + seed);
                var centre = f0 + 3.5 * 6.25; var startSample = (int)Math.Round((start - 0.2) * 12000);
                var y = fine.Extract(x, centre, startSample, (int)Math.Ceiling((80 * 0.16 + 0.4) * 200));
                // the exact start sits 0.2 s + (start - round) after the extraction start
                var m0 = 40; var eps = (start - 0.2) - startSample / 12000.0;
                var c = fine.Amplitudes(y, m0, eps, -3.5 * 6.25); var plain = new byte[174]; var okBp = false; var okOsd = false; var bpEx = false; var osdEx = false;
                foreach (var nsym in new[] { 1, 2, 3 })
                {
                    var llr = fine.Llr(c, nsym);
                    if (FtxCodec.BpDecode(llr, 25, plain) == 0) okBp = true;
                    if (FtxOsd.Decode(llr, 30, out _) != null) okOsd = true;
                    var ex = fine.LlrExact(c, nsym);
                    if (FtxCodec.BpDecode(ex, 25, plain) == 0) bpEx = true;
                    var sc = ex.Select(v => v * 0.5f).ToArray(); if (FtxCodec.BpDecode(sc, 25, plain) == 0) bpEx = true;
                    if (FtxOsd.Decode(ex, 30, out _) != null) osdEx = true;
                }
                if (bpEx) bpEx2++; if (bpEx || osdEx) osdEx2++;
                if (okBp) bp++; if (okOsd || okBp) osd++;
                if (new FtxDecoder(FtxProtocol.Ft8).Decode(x).Any(g => g.Text == "CQ IU2PYG JN45")) full++;
                if (new FtxDecoder(FtxProtocol.Ft8) { UseOsd = false, Passes = 1 }.DecodeCoarse(x).Any(g => g.Text == "CQ IU2PYG JN45")) coarse++;
            }
            _out.WriteLine($"{snr} dB  perfect sync: BP {bp}/{Runs}  BP+OSD {osd}/{Runs}   our full decoder {full}/{Runs}   plain waterfall decoder {coarse}/{Runs}   | exact LLR: BP {bpEx2}/{Runs}  BP+OSD {osdEx2}/{Runs}");
        }
    }

    [Fact]
    public void Compare_with_jt9_outputs()
    {
        var dir = SampleDir(); var jdir = Environment.GetEnvironmentVariable("FTX_JT9_DIR"); if (dir == null || jdir == null) { _out.WriteLine("needs FTX_JT9_DIR (jt9 outputs, one file per recording): skipped"); return; }
        var cpu0 = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime; var wall0 = System.Diagnostics.Stopwatch.StartNew(); var slots = 0; var apKeys = new HashSet<string>(); var apOnly = 0; int both = 0, onlyJ = 0, onlyUs = 0; var jOnly = new List<(int Snr, string Text)>(); var usOnly = new List<(double Snr, string Text)>();
        foreach (var wav in Directory.GetFiles(dir, "*.wav", SearchOption.AllDirectories).OrderBy(x => x))
        {
            var jf = Path.Combine(jdir, Path.GetFileName(Path.GetDirectoryName(wav)) + "_" + Path.GetFileNameWithoutExtension(wav) + ".txt"); if (!File.Exists(jf)) continue;
            slots++; var only = Environment.GetEnvironmentVariable("FTX_ONLY"); if (only != null && !wav.Contains(only)) continue;
            var j = new Dictionary<string, int>(); var jfreq = new Dictionary<string, int>();
            foreach (var line in File.ReadAllLines(jf)) { var m = Regex.Match(line, @"^\d{6}\s+(-?\d+)\s+(-?[\d.]+)\s+(\d+)\s+~\s+(.*?)\s*$"); if (m.Success) { var tagM = Regex.Match(m.Groups[4].Value, @"\s{2,}(a\d)\s*$"); if (tagM.Success) apKeys.Add(Path.GetFileNameWithoutExtension(wav) + ":" + Regex.Replace(Regex.Replace(m.Groups[4].Value, @"\s{2,}.*$", "").Trim(), "<[^>]*>", "<...>")); var key = Regex.Replace(Regex.Replace(m.Groups[4].Value, @"\s{2,}.*$", "").Trim(), "<[^>]*>", "<...>"); j[key] = int.Parse(m.Groups[1].Value); jfreq[key] = int.Parse(m.Groups[3].Value); } }
            var traceLines = new List<string>(); if (Environment.GetEnvironmentVariable("FTX_MISSTRACE") == "1") FtxDecoder.Trace = m => { lock (traceLines) traceLines.Add(m); };
            var us = new FtxDecoder(FtxProtocol.Ft8) { MaxCandidates = int.Parse(Environment.GetEnvironmentVariable("FTX_MAXC") ?? "140"), MinScore = int.Parse(Environment.GetEnvironmentVariable("FTX_MINS") ?? "10"), SubtractWindows = int.Parse(Environment.GetEnvironmentVariable("FTX_SUBW") ?? "1"), CallsignValidator = c => SDRCrew.Web.Services.CallsignCountry.Lookup(c) != null }.Decode(Wav(wav)).GroupBy(g => g.Text).Select(g => g.First()).ToList();
            var featFile = Environment.GetEnvironmentVariable("FTX_FEATURES");
            if (featFile != null) File.AppendAllLines(featFile, us.Select(d => string.Join(";", j.ContainsKey(d.Text) ? 1 : 0, d.FromOsd ? 1 : 0, d.RawErrors, d.SyncMatches, d.ToneHits.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture), d.SnrDb.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture), d.Kind, d.Text)));
            var usDict = us.GroupBy(d => Regex.Replace(d.Text, "<[^>]*>", "<...>")).ToDictionary(g => g.Key, g => g.First().SnrDb);
            FtxDecoder.Trace = null;
            foreach (var k in j.Keys.Where(k => !usDict.ContainsKey(k)))
                if (Environment.GetEnvironmentVariable("FTX_MISSTRACE") == "1")
                {
                    var near = traceLines.Where(l => { var p = l.Split(' '); return p.Length > 3 && double.TryParse(p[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var fv) && Math.Abs(fv - jfreq[k]) < 4; }).ToList();
                    _out.WriteLine($"MISS {Path.GetFileNameWithoutExtension(wav)} {jfreq[k]} Hz snr {j[k]} {k}: " + (near.Count == 0 ? "NO CANDIDATE" : string.Join(" || ", near.Select(l => l.Replace("cand ", ""))))); 
                }
            foreach (var k in j.Keys) if (usDict.ContainsKey(k)) both++; else { onlyJ++; if (apKeys.Contains(Path.GetFileNameWithoutExtension(wav) + ":" + k)) apOnly++; jOnly.Add((j[k], Path.GetFileNameWithoutExtension(wav) + ":" + jfreq[k] + "  " + k)); }
            foreach (var k in usDict.Keys) if (!j.ContainsKey(k)) { onlyUs++; usOnly.Add((usDict[k], k)); }
        }
        _out.WriteLine($"cpu {(System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalSeconds / Math.Max(slots, 1):0.00} s per slot, wall {wall0.Elapsed.TotalSeconds / Math.Max(slots, 1):0.00} s per slot ({slots} slots)"); _out.WriteLine("stage seconds per slot (0 waterfall+candidates, 1 extract+sync search, 2 soft decisions, 3 belief propagation, 4 OSD, 5 refine, 6 subtract): " + string.Join("  ", FtxDecoder.StageTicks.Take(7).Select((v, i) => $"{i}:{v / (double)System.Diagnostics.Stopwatch.Frequency / Math.Max(slots, 1):0.00}")));
        _out.WriteLine("variant hits  BP: " + string.Join(",", FtxDecoder.VariantBpHits) + "  OSD: " + string.Join(",", FtxDecoder.VariantOsdHits) + "  afterBP: " + string.Join(",", FtxDecoder.VariantAfterBpHits));
        _out.WriteLine($"both {both}   jt9 only {onlyJ}   ours only {onlyUs}");
        _out.WriteLine("jt9-only by its SNR: " + string.Join(", ", jOnly.GroupBy(x => x.Snr / 3 * 3).OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Count()}")));
        _out.WriteLine("ours-only by our SNR: " + string.Join(", ", usOnly.GroupBy(x => (int)Math.Floor(x.Snr / 3) * 3).OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Count()}")));
        foreach (var x in usOnly.OrderBy(q => q.Snr)) _out.WriteLine($"   OURS {x.Snr,6:F1}  {x.Text}");
        _out.WriteLine($"jt9-only decodes that jt9 itself made with a priori help (tag a1): {apOnly} of {onlyJ}; tagged in total: {apKeys.Count}");
        foreach (var x in jOnly.OrderByDescending(q => q.Snr)) _out.WriteLine($"   jt9 only {x.Snr,4}  {x.Text}");
    }

    [Fact]
    public void Debug_one_signal()
    {
        var dir = SampleDir(); var spec = Environment.GetEnvironmentVariable("FTX_DEBUG"); if (dir == null || spec == null) return;   // "file:freq"
        var parts = spec.Split(':'); var wav = Directory.GetFiles(dir, parts[0] + ".wav", SearchOption.AllDirectories).First(); var freq = double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
        var x = Wav(wav); var dec = new FtxDecoder(FtxProtocol.Ft8) { MaxCandidates = 3000, MinScore = -50 };
        var wf = dec.BuildWaterfall(x); var cands = dec.FindCandidates(wf);
        foreach (var c in cands.Where(c => Math.Abs((wf.MinBin + c.FreqOffset + (double)c.FreqSub / wf.FreqOsr) / dec.SymbolPeriod - freq) < 12))
        {
            var f = (wf.MinBin + c.FreqOffset + (double)c.FreqSub / wf.FreqOsr) / dec.SymbolPeriod; var t = (c.TimeOffset + (double)c.TimeSub / wf.TimeOsr) * dec.SymbolPeriod - dec.SymbolPeriod;
            var pl = dec.DecodeCandidate(wf, c);
            _out.WriteLine($"cand f {f:0.0} t {t:0.00} score {c.Score} rank {cands.IndexOf(c)} coarse decode: {(pl == null ? "-" : FtxMessage.Unpack(pl, new FtxCallsignHash()))}");
        }
        _out.WriteLine("total candidates " + cands.Count);
        var all = dec.Decode(x); foreach (var g in all.Where(g => Math.Abs(g.FrequencyHz - freq) < 40)) _out.WriteLine($"full decode: {g.FrequencyHz:0.0} {g.TimeSeconds:0.00} {g.Text}");
    }

    private static byte[] PayloadOf(byte[] bits) { var p = new byte[10]; for (var i = 0; i < 77; i++) if (bits[i] != 0) p[i / 8] |= (byte)(0x80 >> (i % 8)); return p; }

    [Fact]
    public void Debug_known_message()
    {
        var dir = SampleDir(); var spec = Environment.GetEnvironmentVariable("FTX_DEBUG2"); if (dir == null || spec == null) return;   // "file:freq:start:to:de:extra"
        var q = spec.Split(':'); var wav = Directory.GetFiles(dir, "*.wav", SearchOption.AllDirectories).First(p => p.Replace('\\', '/').EndsWith(q[0].Replace("20m_busy_", "20m_busy/") + ".wav")); var f0 = double.Parse(q[1], System.Globalization.CultureInfo.InvariantCulture); var start0 = double.Parse(q[2], System.Globalization.CultureInfo.InvariantCulture);
        var x = Wav(wav); var fine = new FtxFine(FtxProtocol.Ft8, 12000); var tones = FtxCodec.Tones(FtxMessage.PackStandard(q[3], q[4], q[5]), FtxProtocol.Ft8);
        if (Environment.GetEnvironmentVariable("FTX_DEBUG2SUB") == "1") foreach (var r in new FtxDecoder(FtxProtocol.Ft8) { Passes = 1 }.Decode(x).ToList()) { var t = FtxCodec.Tones(r.Payload, FtxProtocol.Ft8); fine.Subtract(x, t, r.FrequencyHz, r.TimeSeconds); }
        var fc = f0 + 21.875; var lead = 0.2; var startSample = (int)Math.Round((start0 - lead) * 12000); var y = fine.Extract(x, fc, startSample, (int)Math.Ceiling(((80) * 0.16 + 0.4) * 200));
        { // the spectrogram's own view: strongest tone per symbol around the candidate, for a few alignments
            var dec = new FtxDecoder(FtxProtocol.Ft8); var wf = dec.BuildWaterfall(x); var cs = dec.FindCandidates(wf);
            foreach (var cd in cs.Where(cd => Math.Abs((wf.MinBin + cd.FreqOffset + (double)cd.FreqSub / wf.FreqOsr) / 0.16 - f0) < 4).Take(4))
            {
                var o = ((cd.TimeOffset * wf.TimeOsr + cd.TimeSub) * wf.FreqOsr + cd.FreqSub) * wf.NumBins + cd.FreqOffset; var hit = 0;
                for (var sy = 0; sy < 79; sy++) { var blk = cd.TimeOffset + sy; if (blk < 0 || blk >= wf.NumBlocks) continue; var p0 = o + sy * wf.BlockStride; var b = 0; for (var k = 1; k < 8; k++) if (wf.Mag[p0 + k] > wf.Mag[p0 + b]) b = k; if (b == tones[sy]) hit++; }
                _out.WriteLine($"waterfall candidate score {cd.Score} fo {cd.FreqOffset} fs {cd.FreqSub} to {cd.TimeOffset} ts {cd.TimeSub}: expected tone is the strongest in {hit}/79 symbols");
            }
        }
        var m0 = 40; var wide = fine.SearchSync(y, m0, 60, 10.0, 0.5); _out.WriteLine($"wide search: shift {wide.Shift} ({wide.Shift * 5} ms), df {wide.DfHz:0.0} Hz, score {wide.Score:0.0000}");
        var s1 = fine.SearchSync(y, m0, 16, 3.0, 0.5); var s2 = fine.SearchSync(y, m0 + s1.Shift, 1, 0.5, 0.1, s1.DfHz);
        var shift = s1.Shift + s2.Shift; var df = s2.DfHz; _out.WriteLine($"sync search: shift {shift} samples ({shift * 5} ms), df {df:0.00} Hz");
        var c = fine.Amplitudes(y, m0 + shift, 0, -21.875 + df); var marks = new System.Text.StringBuilder(); var bad = 0;
        for (var sy = 0; sy < 79; sy++) { var best = 0; for (var k = 1; k < 8; k++) if (c[sy][k].Magnitude > c[sy][best].Magnitude) best = k; if (best == tones[sy]) marks.Append('.'); else { marks.Append('X'); bad++; } }
        _out.WriteLine("symbols: " + marks + $"  wrong {bad}/79  sync matches {fine.SyncMatches(c)}/21");
        if (Environment.GetEnvironmentVariable("FTX_SCAN") == "1")
        {
            var scan = new List<(int Wrong, int Sh, double Df)>();
            for (var sh = -120; sh <= 120; sh += 2) for (var dfs = -9.0; dfs <= 9.0; dfs += 0.5)
            {
                var cc = fine.Amplitudes(y, m0 + sh, 0, -21.875 + dfs); var w = 0;
                for (var sy = 0; sy < 79; sy++) { var bi = 0; for (var k = 1; k < 8; k++) if (cc[sy][k].Magnitude > cc[sy][bi].Magnitude) bi = k; if (bi != tones[sy]) w++; }
                scan.Add((w, sh, dfs));
            }
            foreach (var t in scan.OrderBy(t => t.Wrong).Take(6)) _out.WriteLine($"scan: wrong {t.Wrong}/79 at shift {t.Sh} ({t.Sh * 5} ms) df {t.Df:0.00} Hz");
            // drift: the best frequency for each third of the message, with the time free
            for (var part = 0; part < 3; part++)
            {
                var bestW = 99; var bestSh = 0; var bestDf = 0.0; var lo = part * 26; var hi = lo + 26;
                for (var sh = -40; sh <= 40; sh++) for (var dfs = -9.0; dfs <= 9.0; dfs += 0.25)
                {
                    var cc = fine.Amplitudes(y, m0 + sh, 0, -21.875 + dfs); var w = 0;
                    for (var sy = lo; sy < Math.Min(hi, 79); sy++) { var bi = 0; for (var k = 1; k < 8; k++) if (cc[sy][k].Magnitude > cc[sy][bi].Magnitude) bi = k; if (bi != tones[sy]) w++; }
                    if (w < bestW) { bestW = w; bestSh = sh; bestDf = dfs; }
                }
                _out.WriteLine($"third {part}: best wrong {bestW}/26 at shift {bestSh} df {bestDf:0.00} Hz");
            }
        }
        var snr = fine.Snr(c, tones); _out.WriteLine($"snr (raw ratio) {snr:0.0}");
        var med = Enumerable.Range(0, 79).Select(sy => c[sy][tones[sy]].Magnitude).OrderBy(v => v).ElementAt(39);
        for (var sy = 0; sy < 79; sy++) { var best = 0; for (var k = 1; k < 8; k++) if (c[sy][k].Magnitude > c[sy][best].Magnitude) best = k; if (best != tones[sy]) _out.WriteLine($"  symbol {sy}: sent tone {tones[sy]} amp {c[sy][tones[sy]].Magnitude / med:0.00}, winner tone {best} amp {c[sy][best].Magnitude / med:0.00}  (median signal amplitude = 1)"); }
        var plain = new byte[174];
        foreach (var clip in new[] { 1.5f, 2f, 3f, 4f, 6f }) foreach (var nsym in new[] { 1, 2 }) { var l1 = fine.Llr(c, nsym).Select(v => Math.Clamp(v, -clip, clip)).ToArray(); var l2 = fine.LlrExact(c, nsym).Select(v => Math.Clamp(v, -clip, clip)).ToArray(); _out.WriteLine($"clip {clip} nsym {nsym}: BP max-log {FtxCodec.BpDecode(l1, 25, plain)}  exact {FtxCodec.BpDecode(l2, 25, plain)}  OSD {(FtxOsd.Decode(l1, 30, out var he) != null ? "ok" : "fail")}"); }
        foreach (var nsym in new[] { 1, 2, 3 }) foreach (var scale in new[] { 1.0f, 1.3f, 1.6f, 2.0f, 2.5f, 3.0f, 4.0f, 6.0f }) foreach (var iters in new[] { 25 })
        {
            var l1 = fine.Llr(c, nsym).Select(v => v * scale).ToArray(); var pl = new byte[174];
            _out.WriteLine($"scale nsym {nsym} x{scale} iters {iters}: BP errors {FtxCodec.BpDecode(l1, iters, pl)}");
        }
        { // a-priori decoding of a CQ: the first 28 bits (the word CQ), the /R flag and the message type bits forced
            var n28 = FtxMessage.Pack28Call("CQ"); var truth2 = FtxCodec.Encode174(FtxCodec.AddCrc(FtxMessage.PackStandard(q[3], q[4], q[5])));
            foreach (var (name, basic) in new[] { ("plain nsym 1", fine.Llr(c, 1)), ("plain nsym 2", fine.Llr(c, 2)), ("ratio nsym 1", fine.LlrRatio(c)) })
                foreach (var magf in new[] { 1.0f, 1.5f, 3f, 10f })
                {
                    var forced = (float[])basic.Clone(); var mag = magf * basic.Max(Math.Abs);
                    for (var i = 0; i < 28; i++) forced[i] = ((n28 >> (27 - i)) & 1) != 0 ? mag : -mag;
                    forced[28] = -mag; forced[74] = -mag; forced[75] = -mag; forced[76] = mag;
                    var pb = new byte[174]; var bpErr = FtxCodec.BpDecode(forced, 25, pb);
                    var o = FtxOsd.Decode(forced, 91, out var he);
                    var right = o != null && FtxMessage.Unpack(PayloadOf(o), new FtxCallsignHash()) == q[3] + " " + q[4] + " " + q[5];
                    var wrongBits = Enumerable.Range(0, 174).Count(i => (forced[i] > 0) != (truth2[i] != 0));
                    _out.WriteLine($"AP {name} mag x{magf}: BP errors {bpErr}, OSD {(o == null ? "fail" : right ? "RIGHT" : "other")} hard {he}, bits wrong against truth after forcing {wrongBits}");
                }
        }
        { // how many of the most reliable bits are right: the ordered statistics decoder can only work when few of them are wrong
            var truth = FtxCodec.Encode174(FtxCodec.AddCrc(FtxMessage.PackStandard(q[3], q[4], q[5])));
            foreach (var (name, l) in new[] { ("plain nsym 1", fine.Llr(c, 1)), ("plain nsym 2", fine.Llr(c, 2)), ("ratio nsym 1", fine.LlrRatio(c)), ("exact nsym 1", fine.LlrExact(c, 1)) })
            {
                var ord = Enumerable.Range(0, 174).OrderByDescending(i => Math.Abs(l[i])).ToArray(); var wrongAll = ord.Count(i => (l[i] > 0) != (truth[i] != 0));
                string Top(int k) => ord.Take(k).Count(i => (l[i] > 0) != (truth[i] != 0)).ToString();
                _out.WriteLine($"bits {name}: wrong in top 60/91/110/130: {Top(60)}/{Top(91)}/{Top(110)}/{Top(130)}, wrong in all 174: {wrongAll}");
            }
        }
        { // the ordered statistics decoder under the options that matter
            var saveTheta = FtxOsd.Theta; var saveCrc = FtxOsd.CrcDuringSearch;
            foreach (var nsym in new[] { 1, 2, 9 }) foreach (var theta in new[] { 10, 0 }) foreach (var crc in new[] { false })
            {
                FtxOsd.Theta = theta; FtxOsd.CrcDuringSearch = crc; var l1 = nsym == 9 ? fine.LlrRatio(c) : fine.Llr(c, nsym); var pb = new byte[174]; var bpErr = FtxCodec.BpDecode(l1, 25, pb); var found = FtxOsd.Decode(l1, 91, out var he);
                var right = found != null && FtxMessage.Unpack(PayloadOf(found), new FtxCallsignHash()) == "ES1KK SP9LKP -13";
                _out.WriteLine($"OSD nsym {nsym} theta {theta} crcInSearch {crc}: {(found == null ? "fail" : right ? "RIGHT message" : "other message")} hard errors {he}   (nsym 9 = ratio set; BP errors {bpErr})");
            }
            FtxOsd.Theta = saveTheta; FtxOsd.CrcDuringSearch = saveCrc;
        }
        foreach (var nsym in new[] { 1, 2, 3 }) { var l1 = fine.Llr(c, nsym); var l2 = fine.LlrExact(c, nsym); _out.WriteLine($"nsym {nsym}: BP errors max-log {FtxCodec.BpDecode(l1, 25, plain)}  exact {FtxCodec.BpDecode(l2, 25, plain)}  OSD {(FtxOsd.Decode(l1, 30, out var he) != null ? "ok" : "fail")} hard errors {he}"); }
    }

    [Fact]
    public void Fast_extract_matches_filter()
    {
        var fine = new FtxFine(FtxProtocol.Ft8, 12000); var x = new float[180000]; var rnd = new Random(5);
        foreach (var (f, a) in new[] { (1005.0, 1.0), (1000.0 - 30.0, 1.0), (1000.0 + 30.0, 1.0), (1000.0 + 20.0, 1.0) })
            for (var i = 0; i < x.Length; i++) x[i] += (float)(a * Math.Cos(2 * Math.PI * f * i / 12000.0 + f));
        var sp = fine.Analyse(x); var fc = fine.Snap(sp, 1000.3); var start = 60 * 100; var count = 2000;
        var y1 = fine.Extract(x, fc, start, count); var y2 = fine.ExtractFast(sp, fc, start, count);
        double e1 = 0, e2 = 0, ed = 0; for (var i = 300; i < 1700; i++) { e1 += y1[i].Magnitude * y1[i].Magnitude; e2 += y2[i].Magnitude * y2[i].Magnitude; ed += (y1[i] - y2[i]).Magnitude * (y1[i] - y2[i]).Magnitude; }
        _out.WriteLine($"power slow {e1 / 1400:0.0000} fast {e2 / 1400:0.0000} difference {ed / 1400:0.0000}   y1[1000]={y1[1000]} y2[1000]={y2[1000]}");
        // single tones: response of both extractions at several offsets from the centre
        foreach (var off in new[] { -36.0, -34.0, -30.0, -22.0, -10.0, 0.0, 10.0, 22.0, 30.0, 34.0, 36.0, 38.0 })
        {
            var xt = new float[180000]; for (var i = 0; i < xt.Length; i++) xt[i] = (float)Math.Cos(2 * Math.PI * (fc + off) * i / 12000.0);
            var s2 = fine.Analyse(xt); var a1 = fine.Extract(xt, fc, start, count); var a2 = fine.ExtractFast(s2, fc, start, count);
            _out.WriteLine($"offset {off,6:0.0} Hz  slow {a1[1000].Magnitude:0.000}  fast {a2[1000].Magnitude:0.000}");
        }
    }

    [Fact]
    public void Debug_list_decodes()
    {
        var dir = SampleDir(); var name = Environment.GetEnvironmentVariable("FTX_DEBUG4"); if (dir == null || name == null) return;
        foreach (var n in name.Split(','))
        {
            var wav = Directory.GetFiles(dir, "*.wav", SearchOption.AllDirectories).First(p => p.Replace('\\', '/').EndsWith(n.Replace("20m_busy_", "20m_busy/") + ".wav")); _out.WriteLine("== " + n);
            foreach (var d in new FtxDecoder(FtxProtocol.Ft8) { CallsignValidator = c => SDRCrew.Web.Services.CallsignCountry.Lookup(c) != null }.Decode(Wav(wav)))
                _out.WriteLine($"{d.FrequencyHz,7:0.0} Hz  t {d.TimeSeconds,6:0.00}  snr {d.SnrDb,6:0.0}  osd {(d.FromOsd ? 1 : 0)} err {d.RawErrors,3} sync {d.SyncMatches,2} hits {d.ToneHits:0.00}  {d.Text}");
        }
    }

    [Fact]
    public void Debug_cancellation_depth()
    {
        var dir = SampleDir(); var name = Environment.GetEnvironmentVariable("FTX_DEBUG3"); if (dir == null || name == null) return;
        var wav = Directory.GetFiles(dir, "*.wav", SearchOption.AllDirectories).First(p => p.Replace('\\', '/').EndsWith(name.Replace("20m_busy_", "20m_busy/") + ".wav")); var x = Wav(wav); var fine = new FtxFine(FtxProtocol.Ft8, 12000);
        var res = new FtxDecoder(FtxProtocol.Ft8) { Passes = 1 }.Decode(x);
        foreach (var r in res)
        {
            var tones = FtxCodec.Tones(r.Payload, FtxProtocol.Ft8); var start = r.TimeSeconds; var f0 = r.FrequencyHz;
            var copy = (float[])x.Clone(); fine.SmoothSide = double.Parse(Environment.GetEnvironmentVariable("FTX_SMOOTH") ?? "0", System.Globalization.CultureInfo.InvariantCulture); fine.SubWindows = int.Parse(Environment.GetEnvironmentVariable("FTX_SUBW") ?? "1"); fine.Subtract(copy, tones, f0, start);
            var fc = f0 + 21.875; var ss = (int)Math.Round((start - 0.2) * 12000); var count = (int)Math.Ceiling((80 * 0.16 + 0.4) * 200);
            double Energy(float[] a) { var y = fine.Extract(a, fc, ss, count); return y.Sum(v => v.Real * v.Real + v.Imaginary * v.Imaginary); }
            double Wide(float[] a) { var y = fine.Extract(a, fc + 0, ss, count); return y.Sum(v => v.Real * v.Real + v.Imaginary * v.Imaginary); }
            { // amplitude of the signal's own tones before and after: how much of it is really gone
                double Own(float[] a) { var y = fine.Extract(a, fc, ss, count); var m0 = (int)Math.Round((start - (ss / 12000.0)) * 200); var eps = (start - ss / 12000.0) - m0 / 200.0; var c = fine.Amplitudes(y, m0, eps, -21.875); double e = 0; for (var sy = 0; sy < 79; sy++) e += c[sy][tones[sy]].Real * c[sy][tones[sy]].Real + c[sy][tones[sy]].Imaginary * c[sy][tones[sy]].Imaginary; return e / 79; }
                _out.WriteLine($"   own tone power before {10 * Math.Log10(Own(x)):0.0} dB after {10 * Math.Log10(Own(copy)):0.0} dB -> removed {10 * Math.Log10(Own(x) / Own(copy)):0.0} dB");
            }
            _out.WriteLine($"{r.FrequencyHz,7:0.0} Hz {r.TimeSeconds,5:0.00} s snr {r.SnrDb,5:0.0}  band energy before {10 * Math.Log10(Energy(x)):0.0} dB, after {10 * Math.Log10(Energy(copy)):0.0} dB  -> cancelled {10 * Math.Log10(Energy(x) / Energy(copy)):0.0} dB   {r.Text}");
        }
    }

    [Fact]
    public void Callsign_table_is_available_in_tests()
    {
        _out.WriteLine("IU2PYG -> " + (SDRCrew.Web.Services.CallsignCountry.Lookup("IU2PYG") ?? "null"));
    }

    [Fact]
    public void Crc_and_ldpc_round_trip()
    {
        var rng = new Random(1);
        for (var t = 0; t < 50; t++)
        {
            var payload = new byte[10]; rng.NextBytes(payload); payload[9] &= 0xF8;
            var a91 = FtxCodec.AddCrc(payload);
            var cw = FtxCodec.Encode174(a91);
            Assert.Equal(0, FtxCodec.Check(cw));
            var llr = cw.Select(b => b == 1 ? 8f : -8f).ToArray(); var plain = new byte[174];
            Assert.Equal(0, FtxCodec.BpDecode(llr, 25, plain)); Assert.Equal(cw, plain);
        }
    }

    [Fact]
    public void Messages_pack_and_unpack()
    {
        var h = new FtxCallsignHash();
        Assert.Equal("CQ K1ABC FN42", FtxMessage.Unpack(FtxMessage.PackStandard("CQ", "K1ABC", "FN42"), h));
        Assert.Equal("W9XYZ K1ABC -12", FtxMessage.Unpack(FtxMessage.PackStandard("W9XYZ", "K1ABC", "-12"), h));
        Assert.Equal("W9XYZ K1ABC R+05", FtxMessage.Unpack(FtxMessage.PackStandard("W9XYZ", "K1ABC", "+05", true), h));
        Assert.Equal("IU2PYG JA1ABC RR73", FtxMessage.Unpack(FtxMessage.PackStandard("IU2PYG", "JA1ABC", "RR73"), h));
        Assert.Equal("TNX BOB 73 GL", FtxMessage.Unpack(FtxMessage.PackFreeText("TNX BOB 73 GL"), h));
    }

    [Fact]
    public void Mixed_fft_matches_a_direct_transform()
    {
        foreach (var n in new[] { 12, 60, 1152, 3840 })
        {
            var rng = new Random(n); var x = new System.Numerics.Complex[n]; for (var i = 0; i < n; i++) x[i] = new(rng.NextDouble() - 0.5, rng.NextDouble() - 0.5);
            var y = new System.Numerics.Complex[n]; new MixedFft(n).Forward(x, y);
            foreach (var k in new[] { 0, 1, n / 3, n - 1 })
            {
                System.Numerics.Complex acc = 0; for (var i = 0; i < n; i++) acc += x[i] * System.Numerics.Complex.FromPolarCoordinates(1, -2 * Math.PI * ((long)k * i % n) / n);
                Assert.True((acc - y[k]).Magnitude < 1e-8, $"n={n} k={k}");
            }
        }
    }

    [Fact]
    public void Time_and_frequency_agree_with_wsjtx()
    {
        var dir = SampleDir(); if (dir == null) { _out.WriteLine("samples missing: skipped"); return; }
        var dts = new List<double>(); var dfs = new List<double>(); var dsn = new List<double>();
        foreach (var wav in Directory.GetFiles(dir, "test_0*.wav", SearchOption.AllDirectories).OrderBy(x => x).Take(Heavy ? 5 : 2))
        {
            var want = Expected(Path.ChangeExtension(wav, ".txt")); var got = new FtxDecoder(FtxProtocol.Ft8).Decode(Wav(wav));
            foreach (var g in got) { var w = want.FirstOrDefault(x => x.Text == g.Text); if (w.Text == null) continue; dts.Add(g.TimeSeconds - 0.5 - w.Dt); dfs.Add(g.FrequencyHz - w.Freq); dsn.Add(g.SnrDb - w.Snr); if (dsn.Count <= 40) _out.WriteLine($"  wsjt-x {w.Snr,4}  ours {g.SnrDb,6:0.0}  {g.Text}"); }
        }
        _out.WriteLine($"time offset (ours - wsjt-x dt): mean {dts.Average():0.000}  min {dts.Min():0.000}  max {dts.Max():0.000}");
        _out.WriteLine($"frequency offset: mean {dfs.Average():0.00}  min {dfs.Min():0.00}  max {dfs.Max():0.00}");
        _out.WriteLine($"snr offset: mean {dsn.Average():0.0}  min {dsn.Min():0.0}  max {dsn.Max():0.0}  median {dsn.OrderBy(v => v).ElementAt(dsn.Count / 2):0.0}  within 3 dB of the median {dsn.Count(v => Math.Abs(v - dsn.OrderBy(q => q).ElementAt(dsn.Count / 2)) <= 3)}/{dsn.Count}");
    }

    [Fact]
    public void Tuning_sweep()
    {
        if (!Heavy) return;
        var dir = SampleDir(); if (dir == null) { _out.WriteLine("samples missing: skipped"); return; }
        var files = Directory.GetFiles(dir, "*.wav", SearchOption.AllDirectories).Where(f => File.Exists(Path.ChangeExtension(f, ".txt"))).OrderBy(x => x).Where((f, i) => i % 4 == 0).ToList();
        var configs = new (string Name, Action<FtxDecoder> Set)[]
        {
            ("default", d => { d.CallsignValidator = c => SDRCrew.Web.Services.CallsignCountry.Lookup(c) != null; }),
            ("no AP", d => { d.UseAp = false; d.CallsignValidator = c => SDRCrew.Web.Services.CallsignCountry.Lookup(c) != null; }),
            ("no AP, no OSD", d => { d.UseAp = false; d.UseOsd = false; d.CallsignValidator = c => SDRCrew.Web.Services.CallsignCountry.Lookup(c) != null; }),
            ("4 threads", d => { d.MaxThreads = 4; d.CallsignValidator = c => SDRCrew.Web.Services.CallsignCountry.Lookup(c) != null; }),
        };
        foreach (var (name, set) in configs)
        {
            int exp = 0, found = 0, extra = 0; var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var wav in files)
            {
                var want = Expected(Path.ChangeExtension(wav, ".txt")).Select(w => w.Text).ToHashSet(); var dec = new FtxDecoder(FtxProtocol.Ft8); set(dec);
                var got = dec.Decode(Wav(wav)).Select(g => g.Text).ToHashSet();
                exp += want.Count; found += want.Count(got.Contains); extra += got.Count(g => !want.Contains(g));
            }
            _out.WriteLine($"{name,-40} wsjt-x {exp}  found {found} ({100.0 * found / exp:0.0}%)  extra {extra}  {sw.ElapsedMilliseconds / files.Count} ms/slot");
        }
    }

    [Fact]
    public void Real_ft8_recordings_against_wsjtx()
    {
        var dir = SampleDir(); if (dir == null) { _out.WriteLine("samples missing: skipped"); return; }
        int exp = 0, found = 0, extra = 0;
        foreach (var wav in Directory.GetFiles(dir, "*.wav", SearchOption.AllDirectories).OrderBy(x => x).Where((f, i) => Heavy || i % 4 == 0))
        {
            var txt = Path.ChangeExtension(wav, ".txt"); if (!File.Exists(txt)) continue;
            var want = Expected(txt); var dec = new FtxDecoder(FtxProtocol.Ft8) { CallsignValidator = c => SDRCrew.Web.Services.CallsignCountry.Lookup(c) != null };
            var sw = System.Diagnostics.Stopwatch.StartNew(); var got = dec.Decode(Wav(wav)); sw.Stop();
            var wantSet = want.Select(w => w.Text).ToHashSet(); var gotSet = got.Select(g => g.Text).ToHashSet();
            var f = wantSet.Count(gotSet.Contains); var e = gotSet.Count(g => !wantSet.Contains(g));
            exp += wantSet.Count; found += f; extra += e;
            _out.WriteLine($"{Path.GetFileName(wav),-26} wsjt-x {wantSet.Count,2}  ours {gotSet.Count,2}  same {f,2}  extra {e,2}  {sw.ElapsedMilliseconds} ms");
            foreach (var m in wantSet.Where(w => !gotSet.Contains(w))) _out.WriteLine("    missing: " + m);
            foreach (var m in gotSet.Where(g => !wantSet.Contains(g))) _out.WriteLine("    extra:   " + m);
        }
        _out.WriteLine($"TOTAL wsjt-x {exp}, found {found} ({100.0 * found / Math.Max(1, exp):0}%), extra {extra}");
        Assert.True(found >= 0.88 * exp, $"found only {found} of {exp}");
    }

    /// <summary>A reply that starts with the user's own call ("IU2PYG K1ABC -12") at a level where the plain decoder fails: with MyCall set the a-priori pass reads more of them (FTX_MYCALL_SNR, default -21).</summary>
    [Fact]
    public void MyCall_a_priori_helps_on_weak_replies()
    {
        if (Environment.GetEnvironmentVariable("FTX_HEAVY") != "1") return;
        var snr = double.Parse(Environment.GetEnvironmentVariable("FTX_MYCALL_SNR") ?? "-21", System.Globalization.CultureInfo.InvariantCulture);
        var payload = FtxMessage.PackStandard("IU2PYG", "K1ABC", "-12"); var text = FtxMessage.Unpack(payload, new FtxCallsignHash())!;
        int without = 0, with = 0; const int Runs = 12;
        for (var seed = 0; seed < Runs; seed++)
        {
            var x = Slot(FtxProtocol.Ft8, new[] { (payload, 1500.0 + seed * 3.3, 0.5 + (seed % 5) * 0.03, snr) }, 15.0, 300 + seed);
            if (new FtxDecoder(FtxProtocol.Ft8).Decode(x).Any(g => g.Text == text)) without++;
            if (new FtxDecoder(FtxProtocol.Ft8) { MyCall = "IU2PYG" }.Decode(x).Any(g => g.Text == text)) with++;
        }
        _out.WriteLine($"FT8 {snr} dB, reply to my call: without MyCall {without}/{Runs}, with MyCall {with}/{Runs}");
        Assert.True(with >= without);
    }
}
