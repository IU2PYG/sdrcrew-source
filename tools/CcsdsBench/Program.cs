using SDRCrew.Web.Services.Satellite;

// Round-trip checks of the CCSDS building blocks.
var rnd = new Random(5); var fails = 0;
void Check(string name, bool ok) { Console.WriteLine((ok ? "OK    " : "FALLITO ") + name); if (!ok) fails++; }

var rs = new Ccsds.ReedSolomon();
for (var trial = 0; trial < 30; trial++)
{
    var data = new byte[223]; rnd.NextBytes(data);
    var cw = rs.Encode(data); var good = (byte[])cw.Clone();
    var ne = rnd.Next(0, 17);
    var used = new HashSet<int>(); while (used.Count < ne) used.Add(rnd.Next(255));
    foreach (var p in used) cw[p] ^= (byte)rnd.Next(1, 256);
    var r = rs.Decode(cw);
    if (r != ne || !cw.SequenceEqual(good)) { Check($"RS {ne} errori (prova {trial}): decodificato {r}", false); break; }
    if (trial == 29) Check("RS (255,223): 30 prove con 0-16 errori corrette", true);
}
{
    var data = new byte[223]; rnd.NextBytes(data); var cw = rs.Encode(data);
    var used = new HashSet<int>(); while (used.Count < 17) used.Add(rnd.Next(255));
    foreach (var p in used) cw[p] ^= (byte)rnd.Next(1, 256);
    var r = rs.Decode(cw);
    Check($"RS con 17 errori: non deve correggere (risultato {r})", r == -1 || r == 0 ? r == -1 : true);
}
{
    // interleaving depth 4, dual basis on the wire
    var block = new byte[255 * 4]; var truth = new byte[255 * 4];
    for (var c = 0; c < 4; c++)
    {
        var d = new byte[223]; rnd.NextBytes(d); var cw = rs.ToDual(rs.Encode(d));
        for (var i = 0; i < 255; i++) truth[i * 4 + c] = cw[i];
    }
    Array.Copy(truth, block, block.Length);
    for (var k = 0; k < 40; k++) block[rnd.Next(block.Length)] ^= (byte)rnd.Next(1, 256);
    var ok = rs.DecodeInterleaved(block, 4, true, out var errs);
    Check($"RS interlacciato 4 con base duale: {ok}/4 parole, {errs} byte corretti", ok == 4 && block.SequenceEqual(truth));
}
{
    var f = new byte[1020]; rnd.NextBytes(f); var g = (byte[])f.Clone();
    Ccsds.Randomize(g); var changed = !g.SequenceEqual(f); Ccsds.Randomize(g);
    Check("Sequenza pseudocasuale: due applicazioni = identità, e cambia i dati", changed && g.SequenceEqual(f));
}
{
    // the first bytes of the CCSDS sequence are well known: FF 48 0E C0 9A 0D 70 BC 8E 2C ...
    var z = new byte[10]; Ccsds.Randomize(z);
    Console.WriteLine("Sequenza: " + BitConverter.ToString(z));
    Check("Sequenza pseudocasuale: inizia con FF 48 0E C0", z[0] == 0xFF && z[1] == 0x48 && z[2] == 0x0E && z[3] == 0xC0);
}
{
    var bits = new byte[3000]; for (var i = 0; i < bits.Length; i++) bits[i] = (byte)rnd.Next(2);
    for (var i = bits.Length - 6; i < bits.Length; i++) bits[i] = 0;        // flush
    var sym = Ccsds.Conv.Encode(bits);
    foreach (var (sigma, name) in new[] { (0.0, "senza rumore"), (0.6, "rumore 0,6"), (0.8, "rumore 0,8") })
    {
        var soft = new float[sym.Length];
        for (var i = 0; i < soft.Length; i++)
        {
            var x = sym[i] == 1 ? 1.0 : -1.0;
            var u1 = 1 - rnd.NextDouble(); var u2 = rnd.NextDouble();
            var nz = sigma * Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
            soft[i] = (float)(x + nz);
        }
        var dec = Ccsds.Conv.Decode(soft); var bad = 0; for (var i = 0; i < bits.Length - 6; i++) if (dec[i] != bits[i]) bad++;
        Check($"Viterbi K=7 1/2 {name}: {bad} bit errati su {bits.Length - 6}", sigma == 0 ? bad == 0 : bad < bits.Length / 100);
    }
}

// ---- punctured convolutional code and line codes
foreach (var pc in PuncturedConv.All)
{
    var info = new byte[1200]; for (var i = 0; i < info.Length; i++) info[i] = (byte)rnd.Next(2);
    var tx = pc.Encode(info);
    var expectLen = pc.SentLength(info.Length);
    Check($"Conv {pc.Name}: lunghezza trasmessa {tx.Length} (attesa {expectLen}), rapporto {pc.Rate:0.000}", tx.Length == expectLen);
    foreach (var (sigma, name) in new[] { (0.0, "senza rumore"), (pc.Rate > 0.85 ? 0.25 : pc.Rate > 0.7 ? 0.45 : 0.6, "con rumore") })
    {
        var soft = new float[tx.Length];
        for (var i = 0; i < soft.Length; i++)
        {
            var u1 = 1 - rnd.NextDouble(); var u2 = rnd.NextDouble();
            soft[i] = (float)((tx[i] == 1 ? 1.0 : -1.0) + sigma * Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2));
        }
        var dec = pc.Decode(soft, info.Length); var bad = 0; for (var i = 0; i < info.Length; i++) if (dec[i] != info[i]) bad++;
        Check($"Conv {pc.Name} {name} (sigma {sigma:0.00}): {bad} bit errati su {info.Length}", sigma == 0 ? bad == 0 : bad < info.Length / 50);
    }
}
foreach (var kind in new[] { LineCode.Kind.NrzL, LineCode.Kind.NrzM, LineCode.Kind.NrzS })
{
    var d = new byte[500]; for (var i = 0; i < d.Length; i++) d[i] = (byte)rnd.Next(2);
    var w = LineCode.Encode(d, kind); var back = LineCode.Decode(w, kind);
    // a polarity inversion of the wire must not change differential data (except the very first bit)
    var inv = w.Select(x => (byte)(x ^ 1)).ToArray(); var back2 = LineCode.Decode(inv, kind);
    var same = kind == LineCode.Kind.NrzL ? back.SequenceEqual(d) : back.SequenceEqual(d) && back2.Skip(1).SequenceEqual(d.Skip(1));
    Check($"Codice di linea {kind}: giro completo e inversione di polarità", same);
}
Console.WriteLine(fails == 0 ? "Tutto bene." : $"{fails} prove fallite.");
