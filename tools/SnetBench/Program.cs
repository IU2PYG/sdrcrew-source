using System.Numerics;
// SmartNet OSW research: find interleaver and convolutional code from 76-bit coded frames
var frames = File.ReadAllLines(args[0]).Where(l => l.Length == 76).Select(l => l.Select(c => c - '0').ToArray()).Take(60).ToList();
Console.WriteLine($"{frames.Count} frames");
var perms = new List<(string, int[])>();
perms.Add(("identity", Enumerable.Range(0, 76).ToArray()));
foreach (var (R, C) in new[] { (19, 4), (4, 19) })
{
    var a = new int[76]; var k = 0; for (var c = 0; c < C; c++) for (var r = 0; r < R; r++) a[k++] = r * C + c; perms.Add(($"deint: write rows {R}x{C} read cols", a));
    var b = new int[76]; k = 0; for (var r = 0; r < R; r++) for (var c = 0; c < C; c++) b[k++] = c * R + r; perms.Add(($"deint: write cols {R}x{C} read rows", b));
}
var results = new List<(double, string)>();
foreach (var (name, perm) in perms)
    for (var g0 = 1; g0 < 128; g0++)
        for (var g1 = g0; g1 < 128; g1++)
        {
            double tot = 0; var fcount = 0;
            foreach (var fr in frames)
            {
                var coded = new int[76]; for (var i = 0; i < 76; i++) coded[i] = fr[perm[i]];
                tot += Viterbi(coded, g0, g1); fcount++;
            }
            results.Add((tot / fcount, $"{name} g0={g0:X2} g1={g1:X2}"));
        }
foreach (var (m, s) in results.OrderBy(r => r.Item1).Take(12)) Console.WriteLine($"{m:0.00}  {s}");

static int Viterbi(int[] coded, int g0, int g1)
{
    const int S = 64; var n = coded.Length / 2;
    var pm = new int[S]; var nw = new int[S];
    for (var i = 1; i < S; i++) pm[i] = 1000;
    for (var t = 0; t < n; t++)
    {
        Array.Fill(nw, int.MaxValue);
        for (var st = 0; st < S; st++)
            for (var u = 0; u < 2; u++)
            {
                var reg = ((st << 1) | u) & 0x7F;
                var o0 = BitOperations.PopCount((uint)(reg & g0)) & 1; var o1 = BitOperations.PopCount((uint)(reg & g1)) & 1;
                var ns = reg & 0x3F;
                var m = pm[st] + (o0 != coded[2 * t] ? 1 : 0) + (o1 != coded[2 * t + 1] ? 1 : 0);
                if (m < nw[ns]) nw[ns] = m;
            }
        (pm, nw) = (nw, pm);
    }
    return pm.Min();
}
