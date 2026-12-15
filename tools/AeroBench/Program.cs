using SDRCrew.Web.Services.Satellite;

// AeroBench file.wav   Inmarsat Aero 10.5k (OQPSK 10500 baud) baseband, 48 kHz stereo 16 bit
var path = args[0];
if (path.EndsWith(".cu8")) { var rr = AeroPReceiver.DecodeCu8(path, 48000, args[1], Console.WriteLine); Console.WriteLine($"cu8: trame {rr.Frames}, messaggi {rr.Messages.Count}"); return; }
var b = File.ReadAllBytes(path); var pos = 12; int rate = 48000, ch = 2; int dataStart = 0, dataLen = 0;
while (pos + 8 <= b.Length)
{
    var id = System.Text.Encoding.ASCII.GetString(b, pos, 4); var len = BitConverter.ToInt32(b, pos + 4);
    if (id == "fmt ") { ch = BitConverter.ToInt16(b, pos + 10); rate = BitConverter.ToInt32(b, pos + 12); }
    if (id == "data") { dataStart = pos + 8; dataLen = Math.Min(len, b.Length - dataStart); break; }
    pos += 8 + len + (len & 1);
}
var n = dataLen / 2 / ch; var iq = new float[2 * n];
for (var k = 0; k < 2 * n; k++) iq[k] = BitConverter.ToInt16(b, dataStart + 2 * k) / 32768f;
var rollArg = args.Length > 1 ? double.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 0.6; var demod = new LrptDemod(rate, 5250, rollArg, args.Length > 2 ? double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 0.0007); var soft = new List<float>();
demod.Push(iq, soft);
Console.WriteLine($"{rate} Hz, {n / (double)rate:0.0} s, {soft.Count} valori (mezzi simboli), qualità {demod.LockQuality:0.00}, portante {demod.CarrierHz:0.0} Hz");
File.WriteAllBytes(Path.Combine(Path.GetTempPath(), "aero_soft.f32"), soft.SelectMany(BitConverter.GetBytes).ToArray());
// does a convolutional code fit? scan windows and the 16 pairing/polarity cases
const int Win = 6000;
for (var start = 0; start + Win < soft.Count; start += soft.Count / 12)
{
    var best = (fit: 0.0, c: -1);
    for (var c = 0; c < 16; c++)
    {
        var off = c & 1; var swap = (c & 2) != 0; var fa = (c & 4) != 0; var fb = (c & 8) != 0;
        var v = new float[Win];
        for (var i = 0; i < Win; i += 2) { float a = soft[start + off + i], bb = soft[start + off + i + 1]; if (swap) (a, bb) = (bb, a); if (fa) a = -a; if (fb) bb = -bb; v[i] = a; v[i + 1] = bb; }
        Ccsds.Conv.Decode(v); var fitv = Ccsds.Conv.LastFit;
        if (fitv < best.fit) best = (fitv, c);
    }
    Console.WriteLine($"  da {start}: miglior adattamento {best.fit:0.000} (caso {best.c})");
}

// ---- frame search: the unique word 0xE15AE893 on each rail, 2625 bits per rail per frame
Console.WriteLine("--- sincronismo e trama");
var x0 = new List<float>(); var x1 = new List<float>();
for (var i = 0; i + 1 < soft.Count; i += 2) { x0.Add(soft[i]); x1.Add(soft[i + 1]); }
const uint UW = 0xE15AE893;
double Corr(List<float> x, int p) { double c = 0; for (var k = 0; k < 32; k++) c += (((UW >> (31 - k)) & 1) != 0 ? 1 : -1) * Math.Sign(x[p + k]); return c; }
var hits = new List<(int p, double c0, double c1)>();
for (var p = 0; p + 32 < x0.Count; p++)
{
    var a = Corr(x0, p); if (Math.Abs(a) < 20) continue;
    var bestB = 0.0; for (var d = -2; d <= 2; d++) if (p + d >= 0 && p + d + 32 < x1.Count) { var bb = Corr(x1, p + d); if (Math.Abs(bb) > Math.Abs(bestB)) bestB = bb; }
    hits.Add((p, a, bestB));
}
Console.WriteLine($"{hits.Count} posizioni con UW sul binario 0; con UW anche sul binario 1: {hits.Count(h => Math.Abs(h.c1) >= 26)}");
foreach (var h in hits.Take(12)) Console.WriteLine($"   p={h.p} c0={h.c0} c1={h.c1}");

// ---- decode attempts on the frames found
byte[] Scr(int n) { var o = new byte[n]; var st = new[] { 1, 1, 0, 1, 0, 0, 1, 0, 1, 0, 1, 1, 0, 0, 1 }; for (var i = 0; i < n; i++) { var fb = st[0] ^ st[14]; o[i] = (byte)fb; for (var k = 14; k > 0; k--) st[k] = st[k - 1]; st[0] = fb; } return o; }
int Crc16(byte[] bytes, int off, int len) { var c = 0xFFFF; for (var i = 0; i < len; i++) { c ^= bytes[off + i]; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0x8408 : c >> 1; } return c ^ 0xFFFF; }
var scr = Scr(5000);
Console.WriteLine("--- tentativi di decodifica");
var good = new Dictionary<string, int>();
var totalOk = 0; var totalFrames = 0; var okFrames = 0;
foreach (var h in hits.Where(h => Math.Abs(h.c1) >= 20))
{
    var s0 = Math.Sign(h.c0); var s1 = Math.Sign(h.c1); var p = h.p;
    for (var order = 0; order < 2; order++)
    {
        var vals = new List<float>();
        for (var k = 0; k < 2593; k++)
        {
            var a = x0[p + 32 + k] * s0; var bb = x1[p + 32 + k] * s1;
            if (order == 0) { vals.Add(a); vals.Add(bb); } else { vals.Add(bb); vals.Add(a); }
        }
        var coded = vals.Skip(16 + 178).Take(4992).ToArray();
        for (var il = 0; il < 3; il++)
        {
            var d = new float[4992];
            for (var c = 0; c < 78; c++) for (var i = 0; i < 64; i++)
            {
                var row = (27 * i) % 64;
                switch (il)
                {
                    case 0: d[c * 64 + i] = coded[row * 78 + c]; break;                  // output column by column, rows permuted
                    case 1: d[i * 78 + c] = coded[(row) * 78 + c]; break;                // rows permuted, kept row-major
                    default: d[c * 64 + row] = coded[i * 78 + c]; break;
                }
            }
            for (var swap = 0; swap < 2; swap++) for (var off = 0; off < 2; off++)
            {
                var v = new float[4992]; var n2 = 4990;
                for (var i = 0; i + 1 < 4992 - off; i += 2)
                {
                    float a = d[off + i], bb = d[off + i + 1]; if (swap == 1) (a, bb) = (bb, a);
                    v[i] = a; v[i + 1] = -bb;       // the shared decoder inverts its second branch: undo it, this code does not invert
                }
                var bits = Ccsds.Conv.Decode(v); var fit = Ccsds.Conv.LastFit;
                if (il != 0 || swap != 0 || off != 0 || order != 0) continue;
                var info = new byte[Math.Min(bits.Length, 2496)];
                for (var i = 0; i < info.Length; i++) info[i] = (byte)(bits[i] ^ scr[i]);
                var bytes = new byte[info.Length / 8]; for (var i = 0; i < bytes.Length; i++) { var x = 0; for (var k = 0; k < 8; k++) x |= info[i * 8 + k] << k; bytes[i] = (byte)x; }
                var ok = 0; for (var s = 0; s + 12 <= bytes.Length; s += 12) if (Crc16(bytes, s, 10) == (bytes[s + 10] | (bytes[s + 11] << 8))) ok++;
                totalFrames++; if (ok > 0) { okFrames++; totalOk += ok; } Console.WriteLine($"  p={p} UW {h.c0}/{h.c1} adattamento {fit:0.000}, SU con CRC {ok}/{bytes.Length / 12}"); if (ok > 0 && false) for (var s2 = 0; s2 + 12 <= bytes.Length && s2 < 12 * 26; s2 += 12) if (bytes[s2] != 0x01) Console.WriteLine("      SU " + Convert.ToHexString(bytes.AsSpan(s2, 12)));
            }
        }
    }
}

Console.WriteLine($"trame provate {totalFrames}, con almeno una SU valida {okFrames}, SU valide in tutto {totalOk}");

Console.WriteLine("--- intestazioni (16 bit dopo il sincronismo)");
foreach (var h in hits.Where(h => Math.Abs(h.c1) >= 20).Take(22))
{
    var s0 = Math.Sign(h.c0); var s1 = Math.Sign(h.c1); var p = h.p; var bitsH = "";
    for (var k = 0; k < 8; k++) { bitsH += (x0[p + 32 + k] * s0 > 0 ? '1' : '0'); bitsH += (x1[p + 32 + k] * s1 > 0 ? '1' : '0'); }
    Console.WriteLine($"  p={p}: {bitsH} ({Convert.ToInt32(bitsH, 2):X4})");
}

Console.WriteLine("--- ampiezza media nella parte codificata e andamento dell'errore");
foreach (var h in hits.Where(h => Math.Abs(h.c1) >= 26).Take(14))
{
    var p = h.p; double m0 = 0, m1 = 0;
    for (var k = 200; k < 2593; k++) { m0 += Math.Abs(x0[p + 32 + k]); m1 += Math.Abs(x1[p + 32 + k]); }
    // consistency of the soft values with the strong ones: fraction of values below 0.3
    var weak = 0; for (var k = 200; k < 2593; k++) { if (Math.Abs(x0[p + 32 + k]) < 0.3) weak++; if (Math.Abs(x1[p + 32 + k]) < 0.3) weak++; }
    Console.WriteLine($"  p={p}: |x0| {m0 / 2393:0.00} |x1| {m1 / 2393:0.00} deboli {weak / (2.0 * 2393):0.00}");
}

Console.WriteLine("--- AeroP (classe della libreria)");
var found = AeroP.FindFrames(x0, x1, 6); var fOk = 0; var suOk = 0;
foreach (var (pp, a, bq) in found) { var fr = AeroP.Decode(x0, x1, pp, a, bq); if (fr != null && fr.ValidUnits > 0) { fOk++; suOk += fr.ValidUnits; Console.WriteLine($"  trama a {pp}: intestazione {fr.Header:X4}, {fr.ValidUnits} unità valide"); } }
Console.WriteLine($"{found.Count} trame trovate dal sincronismo, {fOk} decodificate, {suOk} unità con CRC valido");

Console.WriteLine("--- scansione di offset sulle trame che non si decodificano");
foreach (var (pp, a, bq) in found.Take(14))
{
    var fr0 = AeroP.Decode(x0, x1, pp, a, bq); if (fr0 != null && fr0.ValidUnits > 0) continue;
    var bestFit = 0.0; var bestCfg = "";
    foreach (var (s0, s1, tag) in new[] { (a, bq, "uw"), (-a, bq, "-a"), (a, -bq, "-b"), (-a, -bq, "-ab") })
    for (var order = 0; order < 2; order++)
    {
        var vals = new float[5400];
        for (var k = 0; k < 2700 && pp + 32 + k < x0.Count && pp + 32 + k < x1.Count; k++) { var u = x0[pp + 32 + k] * s0; var w = x1[pp + 32 + k] * s1; vals[2 * k] = order == 0 ? u : w; vals[2 * k + 1] = order == 0 ? w : u; }
        for (var start = 150; start <= 240; start += 1)
        {
            var coded = new float[4992]; Array.Copy(vals, start, coded, 0, 4992);
            for (var il = 0; il < 2; il++)
            {
                var d = new float[4992];
                for (var c = 0; c < 78; c++) for (var i = 0; i < 64; i++) { var row = (27 * i) % 64; if (il == 0) d[c * 64 + i] = coded[row * 78 + c]; else d[c * 64 + row] = coded[i * 78 + c]; }
                var v = new float[4992]; for (var i = 0; i + 1 < 4992; i += 2) { v[i] = d[i]; v[i + 1] = -d[i + 1]; }
                Ccsds.Conv.Decode(v); var fit = Ccsds.Conv.LastFit;
                if (fit < bestFit) { bestFit = fit; bestCfg = $"{tag} ordine {order} inizio {start} il {il}"; }
            }
        }
    }
    Console.WriteLine($"  p={pp}: miglior adattamento {bestFit:0.000} ({bestCfg})");
}

Console.WriteLine("--- correlazione fra le parti codificate delle trame (stessa polarità del sincronismo)");
var fvals = new List<(int p, float[] v)>();
foreach (var (pp, a, bq) in found.Take(14))
{
    if (pp + 32 + 2593 > x0.Count) continue; var v = new float[5186];
    for (var k = 0; k < 2593; k++) { v[2 * k] = Math.Sign(x0[pp + 32 + k]) * a; v[2 * k + 1] = Math.Sign(x1[pp + 32 + k]) * bq; }
    fvals.Add((pp, v));
}
for (var i = 0; i < fvals.Count; i++)
{
    var row = "";
    for (var j = 0; j < fvals.Count; j++) { double c = 0; for (var k = 194; k < 5186; k++) c += fvals[i].v[k] * fvals[j].v[k]; row += $"{c / 4992,6:0.00}"; }
    Console.WriteLine($"  {fvals[i].p,6}: {row}");
}

Console.WriteLine("--- effetto del limite sui valori soft");
foreach (var clip in new[] { 0.5f, 0.8f, 1.0f, 1.3f, 100f })
{
    var y0 = x0.Select(v => Math.Clamp(v, -clip, clip)).ToList(); var y1 = x1.Select(v => Math.Clamp(v, -clip, clip)).ToList();
    var fOk2 = 0; var su2 = 0;
    foreach (var (pp, a, bq) in AeroP.FindFrames(x0, x1, 8)) { var fr = AeroP.Decode(y0, y1, pp, a, bq); if (fr != null && fr.ValidUnits > 0) { fOk2++; su2 += fr.ValidUnits; } }
    Console.WriteLine($"  limite {clip}: trame decodificate {fOk2}, unità valide {su2}");
}

Console.WriteLine("--- accordo di 23173 e 33669 con 7426 per finestre di 250 valori");
float[]? refV = fvals.FirstOrDefault(f => f.p == 7426).v;
foreach (var pp in new[] { 23173, 33669, 10051 })
{
    var f = fvals.FirstOrDefault(q => q.p == pp).v; if (f == null || refV == null) continue;
    var line = "";
    for (var s = 0; s + 250 <= 5186; s += 250) { double c = 0; for (var k = s; k < s + 250; k++) c += f[k] * refV[k]; line += $"{c / 250,5:0.0}"; }
    Console.WriteLine($"  {pp}: {line}");
}

Console.WriteLine("--- contenuto delle unità di segnale valide (tipo del primo byte)");
var typeCount = new SortedDictionary<int, int>(); var samples = new Dictionary<int, string>();
foreach (var (pp, a, bq) in AeroP.FindFrames(x0, x1, 8)) { var fr = AeroP.Decode(x0, x1, pp, a, bq); if (fr == null) continue; foreach (var u in fr.Units) { typeCount[u[0]] = typeCount.GetValueOrDefault(u[0]) + 1; if (!samples.ContainsKey(u[0])) samples[u[0]] = Convert.ToHexString(u); } }
foreach (var kv in typeCount) Console.WriteLine($"  tipo {kv.Key:X2}: {kv.Value} unità, esempio {samples[kv.Key]}");

Console.WriteLine("--- ricevitore a più larghezze d'anello e messaggi");
var rec = AeroPReceiver.Decode(iq, rate, Console.WriteLine);
Console.WriteLine($"trame uniche decodificate {rec.Frames.Count} (max trovate {rec.FramesFound}), unità {rec.Frames.Sum(f => f.ValidUnits)}, messaggi {rec.Messages.Count}");
foreach (var mm in rec.Messages) Console.WriteLine($"  AES {mm.Aes} GES {mm.Ges}: {(mm.Acars ? $"ACARS {mm.Registration} modo {mm.Mode} etichetta {mm.Label} blocco {mm.BlockId} testo «{mm.Text}»" : "dati " + mm.Hex)}");
