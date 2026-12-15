// Native TETRA decoder test bench (ROADMAP_TETRA_NATIVO.md). Reads a WAV with I/Q (16-bit stereo) and runs the native stages.
//   dotnet run -c Release --project tools/TetraBench -- <file.wav> [timingSign]
using SDRCrew.Web.Services.Tetra.Native;

var path = args[0];
var raw = File.ReadAllBytes(path);
int rate; int n; float[] ii, qq;
if (path.EndsWith(".cs16"))
{
    // raw 16-bit I/Q pairs (GopherTrunk recordings): rate=<Hz> and shift=<Hz> (where the carrier sits, e.g. -1400) are given on the command line
    rate = int.Parse(args.First(a => a.StartsWith("rate="))[5..]); var shiftHz = double.Parse(args.FirstOrDefault(a => a.StartsWith("shift="))?[6..] ?? "0");
    n = raw.Length / 4; ii = new float[n]; qq = new float[n];
    for (var k = 0; k < n; k++)
    {
        float a = BitConverter.ToInt16(raw, 4 * k) / 32768f, b = BitConverter.ToInt16(raw, 4 * k + 2) / 32768f;
        var w = -2 * Math.PI * shiftHz * k / rate; var c = (float)Math.Cos(w); var sn = (float)Math.Sin(w);
        ii[k] = a * c - b * sn; qq[k] = a * sn + b * c;
    }
    Console.WriteLine($"{Path.GetFileName(path)}: {rate} Hz, {n / (double)rate:0.0} s, carrier at {shiftHz} Hz");
}
else
{
    rate = BitConverter.ToInt32(raw, 24); int ch = BitConverter.ToInt16(raw, 22); int bps = BitConverter.ToInt16(raw, 34);
    Console.WriteLine($"{Path.GetFileName(path)}: {rate} Hz, {ch} ch, {bps} bit, {(raw.Length - 44) / (double)(rate * ch * bps / 8):0.0} s");
    n = (raw.Length - 44) / 4; ii = new float[n]; qq = new float[n];
    for (var k = 0; k < n; k++) { ii[k] = BitConverter.ToInt16(raw, 44 + 4 * k) / 32768f; qq[k] = BitConverter.ToInt16(raw, 46 + 4 * k) / 32768f; }
}

var swap = args.Contains("swap"); if (swap) (ii, qq) = (qq, ii);   // swapped I/Q = mirrored spectrum
var demod = new TetraDemodulator(rate) { TimingSign = args.Contains("pos") ? 1 : -1 };
var bits = new List<byte>();
for (var k = 0; k < n; k += 4800) { var c = Math.Min(4800, n - k); demod.Process(ii.AsSpan(k, c), qq.AsSpan(k, c), bits); if ((k / 4800) % 100 == 0) Console.WriteLine($"  t={k / (double)rate:0.0}s phaseErr={demod.PhaseError:0.00} off={demod.FrequencyOffsetHz:0}"); }
Console.WriteLine($"symbols {demod.Symbols}, phase error {demod.PhaseError:0.000} rad, offset {demod.FrequencyOffsetHz:0.0} Hz");

// the synchronization training sequence y1..y38 (EN 300 392-2 clause 9.4.4.3.4, equation 9.11)
int[] y = { 1,1,0,0,0,0,0,1,1,0,0,1,1,1,0,0,1,1,1,0,1,0,0,1,1,1,0,0,0,0,0,1,1,0,0,1,1,1 };
var hits = new List<(int pos, int err)>();
var inv = args.Contains("inv");
for (var k = 0; k + 38 <= bits.Count; k++)
{
    var e = 0; for (var j = 0; j < 38 && e <= 4; j++) if ((bits[k + j] ^ (inv ? 1 : 0)) != y[j]) e++;
    if (e <= 4) hits.Add((k, e));
}
Console.WriteLine($"sync training sequence hits (<=4 wrong bits of 38): {hits.Count}");
foreach (var h in hits.Take(40)) Console.WriteLine($"  bit {h.pos} ({h.pos / 2} sym, {h.pos / 36000.0:0.000} s) errors {h.err}");

// ---- BSCH: the 120 scrambled bits before the training sequence -> SYNC PDU
var ok = 0; var shown = 0; var seen = new Dictionary<string, int>();
foreach (var h in hits)
{
    if (h.pos < 120) continue;
    var sb = bits.GetRange(h.pos - 120, 120).ToArray();
    var pdu = TetraChannelCoding.BschDecode(sb, out var err);
    if (pdu == null) { if (shown++ < 5) Console.WriteLine($"  bit {h.pos}: BSCH check failed (corrected {err})"); continue; }
    ok++;
    var t = TetraSyncPdu.Parse(pdu).ToString(); seen[t] = seen.GetValueOrDefault(t) + 1;
    if (ok <= 6) Console.WriteLine($"  bit {h.pos}: BSCH ok (corrected {err}) {t}");
}
Console.WriteLine($"BSCH decoded: {ok} of {hits.Count}");
foreach (var kv in seen.OrderByDescending(x => x.Value).Take(8)) Console.WriteLine($"  {kv.Value}x {kv.Key}");

// ---- block 2 (SCH/HD) and the AACH, scrambled with the extended colour code of the cell
var cellPdu = hits.Where(h => h.pos >= 120).Select(h => TetraChannelCoding.BschDecode(bits.GetRange(h.pos - 120, 120).ToArray(), out _)).FirstOrDefault(x => x != null);
if (cellPdu != null)
{
    var sp = TetraSyncPdu.Parse(cellPdu); var e = TetraChannelCoding.ExtendedColourCode(sp.Mcc, sp.Mnc, sp.ColourCode);
    int hd = 0, aach = 0, tot = 0, shown2 = 0; var aachVals = new Dictionary<int, int>(); var sysinfos = new Dictionary<string, int>(); var sysinfoCount = 0;
    foreach (var h in hits)
    {
        if (h.pos < 120 || h.pos + 38 + 30 + 216 > bits.Count) continue;
        tot++;
        var bb = bits.GetRange(h.pos + 38, 30).ToArray(); var blk2 = bits.GetRange(h.pos + 68, 216).ToArray();
        var a = TetraChannelCoding.AachDecode(bb, e, out var dist); if (dist <= 3) { aach++; aachVals[a] = aachVals.GetValueOrDefault(a) + 1; }
        var m = TetraChannelCoding.SchHdDecode(blk2, e, out var err);
        if (m != null)
        {
            hd++;
            var si = TetraSysinfo.Parse(m);
            if (si != null) { sysinfoCount++; var t = si.ToString(); sysinfos[t] = sysinfos.GetValueOrDefault(t) + 1; }
            else if (shown2++ < 6) Console.WriteLine($"  bit {h.pos}: block 2 ok, not SYSINFO: {string.Concat(m.Take(48))}...");
        }
    }
    Console.WriteLine($"AACH decoded (<=3 bits corrected): {aach} of {tot}; block 2 as SCH/HD with CRC ok: {hd} of {tot}");
    Console.WriteLine($"SYSINFO in block 2: {sysinfoCount}");
    foreach (var kv in sysinfos.OrderByDescending(x => x.Value).Take(4)) Console.WriteLine($"  {kv.Value}x {kv.Key}");
    foreach (var kv in aachVals.OrderByDescending(x => x.Value).Take(6)) Console.WriteLine($"  AACH {Convert.ToString(kv.Key, 2).PadLeft(14, '0')}: {kv.Value}x");
}

// ---- the whole stream through the burst decoder (sync grid + classification)
{
    var bd = new TetraBurstDecoder(); var kinds = new Dictionary<TetraBurstKind, int>(); byte[]? ecc = null; var lockedNote = "";
    int fullOk = 0, fullTot = 0, halfOk = 0, halfTot = 0, aachOk = 0, aachTot = 0;
    var aachHist = new Dictionary<int, int>();
    bd.Burst += br =>
    {
        kinds[br.Kind] = kinds.GetValueOrDefault(br.Kind) + 1;
        if (br.Kind == TetraBurstKind.Sync && ecc == null)
        {
            var pdu = TetraChannelCoding.BschDecode(br.Block1, out _);
            if (pdu != null) { var sp = TetraSyncPdu.Parse(pdu); ecc = TetraChannelCoding.ExtendedColourCode(sp.Mcc, sp.Mnc, sp.ColourCode); }
        }
        if (ecc == null) return;
        aachTot++; var a = TetraChannelCoding.AachDecode(br.Aach, ecc, out var d); if (d <= 3) { aachOk++; aachHist[a] = aachHist.GetValueOrDefault(a) + 1; }
        if (br.Kind == TetraBurstKind.NormalFull) { fullTot++; var all = br.Block1.Concat(br.Block2).ToArray(); if (TetraChannelCoding.SchFDecode(all, ecc, out _) != null) fullOk++; }
        if (br.Kind == TetraBurstKind.NormalHalf) { halfTot++; if (TetraChannelCoding.SchHdDecode(br.Block1, ecc, out _) != null) halfOk++; if (TetraChannelCoding.SchHdDecode(br.Block2, ecc, out _) != null) halfOk++; }
    };
    for (var k = 0; k < bits.Count; k += 100000) bd.Feed(bits.Skip(k).Take(100000).ToArray());
    Console.WriteLine($"burst decoder: {string.Join(", ", kinds.Select(kv => kv.Key + " " + kv.Value))}; AACH ok {aachOk}/{aachTot}; full bursts as SCH/F with CRC {fullOk}/{fullTot}; half-burst blocks as SCH/HD with CRC {halfOk}/{halfTot * 2}");
    foreach (var kv in aachHist.OrderByDescending(x => x.Value).Take(8)) Console.WriteLine($"  AACH {Convert.ToString(kv.Key, 2).PadLeft(14, '0')}: {kv.Value}x");
}

// ---- the whole receive chain from a 1,8 Msps 8-bit dongle-like capture made out of the recording (resampled, shifted 500 kHz, quantised)
if (args.Contains("rf"))
{
    var up = 1_800_000.0 / rate; var m = (int)(n * up); var iq = new byte[2 * m];
    var offArg = args.FirstOrDefault(a => a.StartsWith("off=")); var extra = offArg == null ? 0 : int.Parse(offArg[4..]);
    var rnd = new Random(1); var ph = 0.0; var dph = 2 * Math.PI * (500_000 + extra) / 1_800_000;
    for (var k = 0; k < m; k++)
    {
        var x = k / up; var i0 = (int)x; if (i0 < 1) i0 = 1; if (i0 > n - 3) i0 = n - 3; var mu = x - i0;
        double Cr(float p0, float p1, float p2, float p3) => 0.5 * ((2 * p1) + (-p0 + p2) * mu + (2 * p0 - 5 * p1 + 4 * p2 - p3) * mu * mu + (-p0 + 3 * p1 - 3 * p2 + p3) * mu * mu * mu);
        var ci = Cr(ii[i0 - 1], ii[i0], ii[i0 + 1], ii[i0 + 2]); var cq = Cr(qq[i0 - 1], qq[i0], qq[i0 + 1], qq[i0 + 2]);
        var c = Math.Cos(ph); var s = Math.Sin(ph); ph += dph; if (ph > Math.PI) ph -= 2 * Math.PI;
        var ri = (ci * c - cq * s) * 4 + (rnd.NextDouble() - 0.5) * 0.02; var rq = (ci * s + cq * c) * 4 + (rnd.NextDouble() - 0.5) * 0.02;
        iq[2 * k] = (byte)Math.Clamp(Math.Round(ri * 127.5 + 127.5), 0, 255); iq[2 * k + 1] = (byte)Math.Clamp(Math.Round(rq * 127.5 + 127.5), 0, 255);
    }
    var fe = new TetraFrontEnd(); var rx = new TetraReceiver(); var ssis = new Dictionary<long, int>(); var types = new Dictionary<string, int>(); var sw = System.Diagnostics.Stopwatch.StartNew();
    rx.MacPduReceived += (pdu, kind) => { types[pdu.Type.ToString()] = types.GetValueOrDefault(pdu.Type.ToString()) + 1; if (pdu.Type == TetraMacType.Resource && pdu.AddressType is 1 or 3 or 4 or 5 or 6 or 7) ssis[pdu.Ssi] = ssis.GetValueOrDefault(pdu.Ssi) + 1; };
    var nbSeen = new Dictionary<string, int>();
    rx.NetworkBroadcastReceived += nb => { foreach (var c2 in nb.Neighbours) { var t = $"cell {c2.CellId} {c2.FrequencyHz / 1e6:0.0000} MHz LA {c2.LocationArea} synced {c2.Synchronised} (reselect 0x{nb.CellReselectParameters:X4}, own load {nb.CellLoad}, time {nb.NetworkTimeUtc:u} offset {nb.LocalOffsetMinutes} min)"; nbSeen[t] = nbSeen.GetValueOrDefault(t) + 1; } };
    for (var k = 0; k < iq.Length; k += 2 * 90000) { var c = Math.Min(2 * 90000, iq.Length - k); var (bi, bq) = fe.Process(iq.AsSpan(k, c)); rx.Process(bi, bq); }
    Console.WriteLine($"RF chain: {sw.Elapsed.TotalSeconds:0.0} s for {n / (double)rate:0.0} s of signal; locked {rx.Locked}, mirrored {rx.Mirrored}; sync blocks {rx.SyncBlocks}, AACH {rx.AachBlocks}, signalling blocks {rx.SignallingBlocks}, CRC failed {rx.CrcFailedBlocks}, full bursts {rx.FullBursts}");
    Console.WriteLine($"  network: {rx.Sync}"); Console.WriteLine($"  cell: {rx.Sysinfo}");
    Console.WriteLine($"  MAC PDUs: {string.Join(", ", types.Select(kv => kv.Key + " " + kv.Value))}; distinct SSIs {ssis.Count}: {string.Join(" ", ssis.OrderByDescending(kv => kv.Value).Take(8).Select(kv => kv.Key + "x" + kv.Value))}");
    foreach (var kv in nbSeen.OrderByDescending(x => x.Value).Take(4)) Console.WriteLine($"  neighbour {kv.Value}x {kv.Key}");
    var (abi, abq) = TetraAcquire.ToBaseband(iq.AsSpan(0, 2 * 2_700_000));    // the first 1,5 s
    var found = TetraAcquire.FindShift(abi, abq, out var asy, out var ablocks);
    Console.WriteLine($"  acquisition on the first 1,5 s: carrier shifted by {extra} Hz -> shift found {(found?.ToString() ?? "none")} Hz, sync blocks {ablocks}, network {asy}");
}

// ---- oracle: the demodulated bits (one byte per bit) go into the old tetra-rx program, which must report the same network
if (args.Contains("oracle"))
{
    var rxExe = "F:/Source/tetra-work/tetra-rx.exe";   // the old program, kept outside the repository only as a yardstick
    if (File.Exists(rxExe))
    {
        var psi = new System.Diagnostics.ProcessStartInfo(rxExe, "-r -s -") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        psi.Environment["PATH"] = @"C:\msys64\mingw64\bin;" + Environment.GetEnvironmentVariable("PATH");
        using var p = System.Diagnostics.Process.Start(psi)!;
        var lines = new List<string>(); var reader = Task.Run(() => { string? l; while ((l = p.StandardOutput.ReadLine()) != null) lock (lines) lines.Add(l); });
        _ = Task.Run(() => { while (p.StandardError.ReadLine() != null) { } });
        var all = bits.ToArray();
        for (var k = 0; k < all.Length; k += 65536) { p.StandardInput.BaseStream.Write(all, k, Math.Min(65536, all.Length - k)); }
        p.StandardInput.Close(); reader.Wait(60000);
        Console.WriteLine($"tetra-rx lines: {lines.Count}; BURST {lines.Count(l => l.StartsWith("BURST"))}; CRC OK {lines.Count(l => l.Contains("CRC COMP: 0x1d0f OK"))}");
        foreach (var l in lines.Where(l => l.Contains("SDS") || l.Contains("CalledSSI") || l.Contains("D-SETUP") || l.Contains("D-CONNECT") || l.Contains("D-TX") || l.Contains("D-RELEASE")).Take(14)) Console.WriteLine("  " + l[..Math.Min(260, l.Length)]);
    }
    else Console.WriteLine("tetra-rx.exe not found");
}

// ---- acquisition and automatic frequency control on a capture whose carrier is off by a known amount (off=<Hz>)
if (args.Contains("rf") && args.Any(a => a.StartsWith("off=")))
{
    Console.WriteLine("(acquisition test: see the shift found below)");
}

// ---- dump of the blocks addressed to the broadcast SSI (neighbour cells, time...)
if (args.Contains("dump"))
{
    var bd2 = new TetraBurstDecoder(); byte[]? e2 = null; var shownB = 0;
    bd2.Burst += br =>
    {
        if (br.Kind == TetraBurstKind.Sync && e2 == null) { var pdu = TetraChannelCoding.BschDecode(br.Block1, out _); if (pdu != null) { var sp = TetraSyncPdu.Parse(pdu); e2 = TetraChannelCoding.ExtendedColourCode(sp.Mcc, sp.Mnc, sp.ColourCode); } }
        if (e2 == null) return;
        var blocks = new List<byte[]>();
        if (br.Kind == TetraBurstKind.NormalFull) { var f = TetraChannelCoding.SchFDecode(br.Block1.Concat(br.Block2).ToArray(), e2, out _); if (f != null) blocks.Add(f); }
        else { if (br.Kind == TetraBurstKind.NormalHalf) { var a = TetraChannelCoding.SchHdDecode(br.Block1, e2, out _); if (a != null) blocks.Add(a); } var b = TetraChannelCoding.SchHdDecode(br.Block2, e2, out _); if (b != null) blocks.Add(b); }
        foreach (var m in blocks)
        {
            var pdu = TetraMacPdu.Parse(m);
            if (pdu is { Type: TetraMacType.Resource } && pdu.Ssi == 16777215 && shownB++ < 6)
                Console.WriteLine($"  parse: {TetraMle.ParseNetworkBroadcast(m, pdu, null)?.Neighbours.Count.ToString() ?? "null"} sdu {TetraMle.SduStart(m, pdu)} llc {(TetraMle.SduStart(m, pdu) is { } ss ? TetraMle.LlcSdu(m, ss) : null)}");
            if (pdu is { Type: TetraMacType.Resource } && pdu.Ssi == 16777215 && shownB < 7)
                Console.WriteLine($"  [{br.Kind}] len {pdu.LengthBits} enc {pdu.EncryptionMode} addrType {pdu.AddressType} sduStart {pdu.SduStartBit}: {string.Concat(m.Select(x => (char)('0' + x)))}");
        }
    };
    for (var k = 0; k < bits.Count; k += 100000) bd2.Feed(bits.Skip(k).Take(100000).ToArray());
}

// ---- traffic channel: full bursts whose SCH/F check fails are tried as speech (TCH/S)
if (args.Contains("tch"))
{
    var bd3 = new TetraBurstDecoder(); byte[]? e3 = null; int full = 0, schf = 0, speechOk = 0, speechBad = 0; var errHist = new Dictionary<int, int>();
    bd3.Burst += br =>
    {
        if (br.Kind == TetraBurstKind.Sync && e3 == null) { var pdu = TetraChannelCoding.BschDecode(br.Block1, out _); if (pdu != null) { var sp = TetraSyncPdu.Parse(pdu); e3 = TetraChannelCoding.ExtendedColourCode(sp.Mcc, sp.Mnc, sp.ColourCode); } }
        if (e3 == null || br.Kind != TetraBurstKind.NormalFull) return;
        full++; var all = br.Block1.Concat(br.Block2).ToArray();
        if (TetraChannelCoding.SchFDecode(all, e3, out _) != null) { schf++; return; }
        var (a, b, ok, err) = TetraSpeechChannel.Decode(all, e3);
        if (ok) { speechOk++; errHist[err] = errHist.GetValueOrDefault(err) + 1; } else speechBad++;
    };
    for (var k = 0; k < bits.Count; k += 100000) bd3.Feed(bits.Skip(k).Take(100000).ToArray());
    Console.WriteLine($"TCH: full bursts {full}: SCH/F ok {schf}; speech CRC ok {speechOk}, speech CRC failed {speechBad}; corrected bits histogram: {string.Join(" ", errHist.OrderBy(x => x.Key).Take(10).Select(kv => kv.Key + ":" + kv.Value))}");
}

// ---- speech: the decoded frames through the ETSI reference speech decoder (sdecoder.exe), as a check that the frames really are speech; output as a WAV file
if (args.Contains("wav"))
{
    var outPath = args.FirstOrDefault(a => a.StartsWith("out="))?[4..] ?? "tetra_voice.wav";
    var bd4 = new TetraBurstDecoder(); byte[]? e4 = null; var frames = new List<byte[]>();
    bd4.Burst += br =>
    {
        if (br.Kind == TetraBurstKind.Sync && e4 == null) { var pdu = TetraChannelCoding.BschDecode(br.Block1, out _); if (pdu != null) { var sp = TetraSyncPdu.Parse(pdu); e4 = TetraChannelCoding.ExtendedColourCode(sp.Mcc, sp.Mnc, sp.ColourCode); } }
        if (e4 == null || br.Kind != TetraBurstKind.NormalFull) return;
        var all = br.Block1.Concat(br.Block2).ToArray();
        if (TetraChannelCoding.SchFDecode(all, e4, out _) != null) return;
        var (a, b, ok, _) = TetraSpeechChannel.Decode(all, e4);
        if (ok) { frames.Add(a); frames.Add(b); }
    };
    for (var k = 0; k < bits.Count; k += 100000) bd4.Feed(bits.Skip(k).Take(100000).ToArray());
    var sdec = "F:/Source/tetra-work/sdecoder.exe";   // the standard's reference decoder, only used here as the yardstick
    var input = new byte[frames.Count * 138 * 2];
    for (var f = 0; f < frames.Count; f++) for (var i = 0; i < 137; i++) input[(f * 138 + 1 + i) * 2] = frames[f][i];      // word 0 = BFI = 0; one 16-bit word per bit
    var psi = new System.Diagnostics.ProcessStartInfo(sdec, "- -") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
    psi.Environment["PATH"] = @"C:\msys64\mingw64in;" + Environment.GetEnvironmentVariable("PATH");
    byte[] pcm;
    using (var p = System.Diagnostics.Process.Start(psi)!)
    {
        _ = Task.Run(() => p.StandardError.ReadToEnd());
        var ms = new MemoryStream(); var rd = Task.Run(() => p.StandardOutput.BaseStream.CopyTo(ms));
        p.StandardInput.BaseStream.Write(input, 0, input.Length); p.StandardInput.Close();
        rd.Wait(30000); if (!p.HasExited) p.Kill(); pcm = ms.ToArray();
    }
    using (var w = new BinaryWriter(File.Create(outPath)))
    {
        w.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + pcm.Length); w.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt ")); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(8000); w.Write(16000); w.Write((short)2); w.Write((short)16);
        w.Write(System.Text.Encoding.ASCII.GetBytes("data")); w.Write(pcm.Length); w.Write(pcm);
    }
    Console.WriteLine($"speech frames {frames.Count} -> {pcm.Length / 2} samples ({pcm.Length / 16000.0:0.0} s) in {outPath}");
    // our own decoder against the reference one, sample by sample
    var native = new TetraSpeechDecoder(); long same = 0, diff = 0; var firstDiff = -1; var maxDiff = 0;
    for (var f = 0; f < frames.Count; f++)
    {
        var yn = native.Decode(frames[f]);
        for (var i = 0; i < 240; i++)
        {
            var refv = BitConverter.ToInt16(pcm, (f * 240 + i) * 2);
            if (refv == yn[i]) same++; else { diff++; if (firstDiff < 0) firstDiff = f * 240 + i; maxDiff = Math.Max(maxDiff, Math.Abs(refv - yn[i])); }
        }
    }
    { var native2 = new TetraSpeechDecoder(); using var ms2 = new MemoryStream(); foreach (var fr in frames) foreach (var v in native2.Decode(fr)) { ms2.WriteByte((byte)v); ms2.WriteByte((byte)(v >> 8)); } Console.WriteLine("native PCM sha256 " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(ms2.ToArray()))); }
    Console.WriteLine($"native ACELP decoder vs reference sdecoder: {same} samples identical, {diff} different (first difference at sample {firstDiff}, largest {maxDiff})");
}

// ---- the engine's own voice path (OnSpeechSlot -> sdecoder -> Audio event) fed with the real speech slots of the recording
if (args.Contains("enginevoice"))
{
    var eng = new SDRCrew.Web.Services.Tetra.TetraEngine(); var cts = new CancellationTokenSource();
    typeof(SDRCrew.Web.Services.Tetra.TetraEngine).GetField("_cts", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(eng, cts);
    var pcmTotal = 0; eng.Audio += (b, c) => { lock (eng) pcmTotal += c; };
    var recv = new TetraReceiver(); recv.SpeechSlotReceived += (a, b) => typeof(SDRCrew.Web.Services.Tetra.TetraEngine).GetMethod("OnSpeechSlot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(eng, new object[] { a, b });
    for (var k = 0; k < bits.Count; k += 100000) recv.ProcessBits(bits.Skip(k).Take(100000).ToArray());
    await Task.Delay(3000);
    Console.WriteLine($"engine voice path: speech slots {recv.SpeechSlots}, PCM bytes {pcmTotal} (expected {recv.SpeechSlots * 960}), voice active {eng.VoiceActive}, encrypted flag {eng.VoiceEncrypted}");
    cts.Cancel(); eng.Dispose();
}

// ---- what the whole receiver (fed with the demodulated bits) makes of the recording
if (args.Contains("rx"))
{
    var rxx = new TetraReceiver(); var nbs = new Dictionary<string, int>(); var ssi2 = new Dictionary<long, int>();
    rxx.NetworkBroadcastReceived += nb => { foreach (var c in nb.Neighbours) { var t = $"cell {c.CellId} carrier {c.MainCarrier} {c.FrequencyHz / 1e6:0.0000} MHz LA {c.LocationArea}"; nbs[t] = nbs.GetValueOrDefault(t) + 1; } };
    rxx.MacPduReceived += (p, k) => { if (p.Type == TetraMacType.Resource && p.AddressType is 1 or 3 or 4 or 5 or 6 or 7) ssi2[p.Ssi] = ssi2.GetValueOrDefault(p.Ssi) + 1; };
    rxx.ProcessBits(bits.ToArray());
    Console.WriteLine($"RX: sync {rxx.SyncBlocks}, AACH {rxx.AachBlocks}, signalling {rxx.SignallingBlocks}, CRC failed {rxx.CrcFailedBlocks}, traffic {rxx.TrafficBursts}, speech {rxx.SpeechSlots}");
    Console.WriteLine($"RX: network {rxx.Sync}"); Console.WriteLine($"RX: cell {rxx.Sysinfo}");
    foreach (var kv in nbs) Console.WriteLine($"RX: neighbour {kv.Value}x {kv.Key}");
    Console.WriteLine($"RX: SSIs {string.Join(" ", ssi2.OrderByDescending(x => x.Value).Take(8).Select(x => x.Key + "x" + x.Value))}");
}
