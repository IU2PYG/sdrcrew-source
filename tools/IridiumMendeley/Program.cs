using System.Globalization;
using SDRCrew.Web.Services.Satellite;

// IridiumMendeley parsed.txt [maxBursts=2000] [rrc=1]   Mendeley "Physical layer data acquisition of IRIDIUM satellites" (CC BY 4.0): one burst per line, tab separated,
// last column = complex samples "(a+bj),..." at 250 kHz. Runs the native demodulator + frame layer on each burst.
var path = args[0]; var max = args.Length > 1 ? int.Parse(args[1]) : 2000; var rrc = args.Length >= 3 && args[2] == "1";
var kinds = new Dictionary<string, int>(); int cmpTot = 0, cmpOk = 0, satOk = 0; var ok = 0; var tot = 0; var shown = 0; var inv = CultureInfo.InvariantCulture; var sw = System.Diagnostics.Stopwatch.StartNew();
foreach (var line in File.ReadLines(path))
{
    if (tot >= max) break; var cols = line.Split('\t'); if (cols.Length < 10) continue; tot++;
    var snr = cols[4]; var freq = cols[8];
    var ms = System.Text.RegularExpressions.Regex.Matches(cols[9], @"\(([-+]?[0-9.]+(?:e[-+]?[0-9]+)?)([-+][0-9.]+(?:e[-+]?[0-9]+)?)j\)"); var iq = new float[ms.Count * 2]; if (tot <= 3) Console.WriteLine($"  riga {tot}: campioni {ms.Count}, colonne {cols.Length}, ultimo campo {cols[^1].Length} car");
    for (var i = 0; i < ms.Count; i++) { iq[2 * i] = float.Parse(ms[i].Groups[1].Value, inv); iq[2 * i + 1] = float.Parse(ms[i].Groups[2].Value, inv); }
    if (iq.Length < 200) continue;
    var norm = (float)Math.Sqrt(iq.Select(v => v * v).Average()); for (var i = 0; i < iq.Length; i++) iq[i] /= norm;
    var one = rrc ? IridiumNative.DemodSamples(iq, true).Select(t => (t.Bits, t.CfoHz, t.Ul)).ToList() : (IridiumNative.DecodeSymbolRate(iq) is { } r1 ? new List<(byte[], double, bool)> { (r1.Bits, 0.0, r1.Ul) } : new List<(byte[], double, bool)>());
    foreach (var (bits, cfo, ul) in one)
    {
        var d = IridiumNative.DecodeBits(bits, 1_599_721_333); var key = d.Length == 0 ? "non classificata" : d.Split(':', ',')[0];
        kinds[key] = kinds.GetValueOrDefault(key) + 1;
        if (d.StartsWith("Ring alert"))
        {
            var m = System.Text.RegularExpressions.Regex.Match(d, @"lat (-?[0-9,]+) lon (-?[0-9,]+) quota (-?[0-9]+) km");
            if (m.Success && double.TryParse(cols[4], inv, out var rl) && double.TryParse(cols[5], inv, out var ro) && double.TryParse(cols[6], inv, out var ra))
            {
                var lat = double.Parse(m.Groups[1].Value.Replace(',', '.'), inv); var lon = double.Parse(m.Groups[2].Value.Replace(',', '.'), inv); var alt = double.Parse(m.Groups[3].Value, inv);
                cmpTot++; if (Math.Abs(lat - rl) < 0.2 && Math.Abs(lon - ro) < 0.2 && Math.Abs(alt - ra) < 2) cmpOk++;
            }
        } if (d.Length > 0 && !d.StartsWith("Trama duplex")) { ok++; if (shown++ < 12) Console.WriteLine($"  snr {snr} f {freq} {(ul ? "UL" : "DL")}: {d}"); }
    }
}
Console.WriteLine($"burst letti {tot}, trame decodificate (RA/IBC/IMS/ITL) {ok}, tempo {sw.Elapsed.TotalSeconds:0.0}s");
Console.WriteLine($"ring alert confrontati con lat/lon/quota del dataset: {cmpOk}/{cmpTot} uguali (tolleranza 0,2 gradi e 2 km)");
foreach (var kv in kinds.OrderByDescending(k => k.Value).Take(4)) Console.WriteLine($"  {kv.Key}: {kv.Value}");
