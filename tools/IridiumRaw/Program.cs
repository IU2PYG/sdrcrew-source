using System.Text.RegularExpressions;
using SDRCrew.Web.Services.Satellite;

// IridiumRaw file.txt   iridium-toolkit extractor 'RAW:' lines (2015 format: <access> then the bits in groups) -> IridiumNative.DecodeBits / IridiumSbd.DecodeDaBits, both bit orders per symbol
var rx = new Regex(@"^RAW: (\S+) (\d+) (\d+) A:(\w+) L:(\w+)\s+(\d+)% ([\d.]+) (\d+) <([01]+)> (.*)$");
int total = 0, ok = 0, ra = 0, daOk = 0, daAny = 0, dl = 0; var kinds = new Dictionary<string, int>(); var shown = 0;
foreach (var line in File.ReadLines(args[0]))
{
    var m = rx.Match(line); if (!m.Success) continue; total++;
    var acc = m.Groups[9].Value; var rest = m.Groups[10].Value.Replace(" ", "");
    var bits = (acc + rest).Select(c => (byte)(c - '0')).ToArray(); if (acc.Length != 24) continue; dl++;
    foreach (var swap in new[] { false, true })
    {
        var b = (byte[])bits.Clone(); if (swap) for (var i = 24; i + 1 < b.Length; i += 2) (b[i], b[i + 1]) = (b[i + 1], b[i]);
        var d = IridiumNative.DecodeBits(b, 1_448_690_087);
        var kind = d.Length == 0 ? "non classificata" : d.Split(':', ',')[0]; if (!d.StartsWith("Trama duplex") && d.Length > 0) { kinds[(swap ? "swap " : "raw ") + kind] = kinds.GetValueOrDefault((swap ? "swap " : "raw ") + kind) + 1; }
        var da = IridiumSbd.DecodeDaBits(b); if (da != null) { daAny++; if (da.CrcOk) { daOk++; if (shown++ < 12) Console.WriteLine($"  DA ({(swap ? "swap" : "raw")}) ctr {da.Ctr} cont {da.Continuation} len {da.Len} corretti {da.Corrected}: {Convert.ToHexString(da.Data, 0, da.Len)}"); } }
    }
}
Console.WriteLine($"righe RAW {total}, con accesso DL {dl}, DA decodificate {daAny}, con CRC ok {daOk}");
foreach (var kv in kinds.OrderByDescending(k => k.Value).Take(8)) Console.WriteLine($"  {kv.Key}: {kv.Value}");
