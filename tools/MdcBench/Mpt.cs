using System.Numerics;
public static class MptBench
{
    const double Fs = 8000, Baud = 1200, Fc = 1500;
    public static int Rem(int[] b, int start, int len)
    {
        // remainder of the polynomial b[start..start+len) (first bit highest degree) modulo g(x) = x^15+x^14+x^13+x^11+x^4+x^2+1
        var r = 0;
        for (var i = 0; i < len; i++)
        {
            r = (r << 1) | b[start + i];
            if ((r & 0x8000) != 0) r ^= 0xE815;
        }
        return r & 0x7FFF;
    }
    public static void Run(string path)
    {
        var data = File.ReadAllBytes(path);
        var n = (data.Length - 44) / 2; var x = new double[n];
        for (var i = 0; i < n; i++) x[i] = BitConverter.ToInt16(data, 44 + 2 * i);
        var z = new Complex[n]; var ph = 0.0;
        for (var i = 0; i < n; i++) { ph += 2 * Math.PI * Fc / Fs; z[i] = x[i] * Complex.FromPolarCoordinates(1, -ph); }
        const int Taps = 41; var h = new double[Taps]; double hs = 0;
        for (var i = 0; i < Taps; i++) { var m = i - (Taps - 1) / 2.0; var sinc = Math.Abs(m) < 1e-9 ? 2 * 1000 / Fs : Math.Sin(2 * Math.PI * 1000 / Fs * m) / (Math.PI * m); h[i] = sinc * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (Taps - 1))); hs += h[i]; }
        for (var i = 0; i < Taps; i++) h[i] /= hs;
        var zl = new Complex[n]; for (var i = Taps; i < n; i++) { Complex a = 0; for (var k = 0; k < Taps; k++) a += z[i - k] * h[k]; zl[i] = a; }
        var d = new double[n]; for (var i = 1; i < n; i++) { var q = zl[i] * Complex.Conjugate(zl[i - 1]); d[i] = Math.Atan2(q.Imaginary, q.Real); }
        var spb = Fs / Baud; int hits = 0, bchOk = 0;
        for (var phase = 0; phase < 8; phase++)
        {
            var off = phase * spb / 8; var bits = new List<int>();
            for (var k = 0; off + (k + 1) * spb + 2 < n; k++)
            {
                double a = off + k * spb, b = a + spb, sum = 0;
                for (var i = (int)Math.Ceiling(a); i < b; i++) sum += d[i];
                bits.Add(sum > 0 ? 1 : 0);
            }
            foreach (var inv in new[] { false, true })
            {
                var s = bits.Select(v => v ^ (inv ? 1 : 0)).ToArray();
                for (var i = 0; i + 16 + 64 <= s.Length; i++)
                {
                    var w = 0; for (var k = 0; k < 16; k++) w = (w << 1) | s[i + k];
                    var e1 = BitOperations.PopCount((uint)(w ^ 0xC4D7)); var e2 = BitOperations.PopCount((uint)(w ^ 0x3B28));
                    if (e1 > 1 && e2 > 1) continue;
                    hits++;
                    var rem = Rem(s, i + 16, 63); var par = 0; for (var k = 0; k < 64; k++) par ^= s[i + 16 + k];
                    if (rem == 1 && par == 0) bchOk++;
                    if (rem == 1 && par == 0 && bchOk < 4) Console.WriteLine($"phase {phase} inv {inv} at {i} sync {(e1 <= 1 ? "C4D7" : "3B28")} err {Math.Min(e1, e2)} bch-rem {rem:X4} parity {par}  bits {string.Concat(s.Skip(i + 16).Take(64))}");
                }
            }
        }
        Console.WriteLine($"{Path.GetFileName(path)}: sync hits {hits}, valid BCH {bchOk}");
    }
}
