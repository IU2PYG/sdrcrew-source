using SDRCrew.Web.Services.Satellite;

// RiceBench folder   test vectors made by libaec: vN.enc (compressed), vN.raw (16-bit samples), vN.txt ("bits rsi preprocess width")
var ok = 0; var bad = 0;
foreach (var enc in Directory.GetFiles(args[0], "v*.enc").OrderBy(f => f))
{
    var b = Path.ChangeExtension(enc, null); var p = File.ReadAllText(b + ".txt").Split(' ').Select(int.Parse).ToArray();
    var raw = File.ReadAllBytes(b + ".raw"); var expect = new int[raw.Length / 2]; for (var i = 0; i < expect.Length; i++) expect[i] = raw[2 * i] | (raw[2 * i + 1] << 8);
    var d = File.ReadAllBytes(enc); var got = Rice121.Decode(d, 0, d.Length, p[0], 16, p[2] != 0, p[1], expect.Length);
    var same = got.Count >= expect.Length && Enumerable.Range(0, expect.Length).All(i => got[i] == expect[i]);
    if (same) ok++; else { bad++; var first = Enumerable.Range(0, Math.Min(expect.Length, got.Count)).FirstOrDefault(i => got[i] != expect[i], -1); Console.WriteLine($"DIVERSO {Path.GetFileName(enc)}: {p[0]} bit rsi {p[1]} larghezza {p[3]}: decodificati {got.Count}, primo errore a {first}"); }
}
Console.WriteLine($"{ok} vettori identici, {bad} diversi");

if (args.Length > 1)
{
    var b = Path.Combine(args[0], args[1]); var p = File.ReadAllText(b + ".txt").Split(' ').Select(int.Parse).ToArray();
    var raw = File.ReadAllBytes(b + ".raw"); var expect = new int[raw.Length / 2]; for (var i = 0; i < expect.Length; i++) expect[i] = raw[2 * i] | (raw[2 * i + 1] << 8);
    var d = File.ReadAllBytes(b + ".enc"); Rice121.Trace = s => { if (s.StartsWith("bloc 0 ") || s.StartsWith("bloc 15 ")) Console.WriteLine(s); };
    var got = Rice121.Decode(d, 0, d.Length, p[0], 16, p[2] != 0, p[1], expect.Length);
    Console.WriteLine("atteso   : " + string.Join(' ', expect.Skip(250).Take(24))); Console.WriteLine("ottenuto : " + string.Join(' ', got.Skip(250).Take(24)));
}
