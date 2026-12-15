using System.Numerics;
if (args[0] == "--mpt") { MptBench.Run(args[1]); return; }
if (args[0] == "--fec") { MdcFec.Run(); return; }
if (args[0] == "--show") { MdcFec.Show(); return; }
// MDC-1200 research bench: bit streams, sync search
var data = File.ReadAllBytes(args[0]);
var n = (data.Length - 44) / 2; var x = new double[n];
for (var i = 0; i < n; i++) x[i] = BitConverter.ToInt16(data, 44 + 2 * i);
const double Fs = 8000, Baud = 1200, Fc = 1500;
// complex baseband at 1500 Hz, light low-pass (boxcar 4), discriminator at 8 kHz
var z = new Complex[n]; var ph = 0.0;
for (var i = 0; i < n; i++) { ph += 2 * Math.PI * Fc / Fs; z[i] = x[i] * Complex.FromPolarCoordinates(1, -ph); }
const int Taps = 41; var h = new double[Taps]; double hs = 0;
for (var i = 0; i < Taps; i++) { var m = i - (Taps - 1) / 2.0; var sinc = Math.Abs(m) < 1e-9 ? 2 * 1000 / Fs : Math.Sin(2 * Math.PI * 1000 / Fs * m) / (Math.PI * m); h[i] = sinc * (0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (Taps - 1))); hs += h[i]; }
for (var i = 0; i < Taps; i++) h[i] /= hs;
var zl = new Complex[n]; for (var i = Taps; i < n; i++) { Complex a = 0; for (var k = 0; k < Taps; k++) a += z[i - k] * h[k]; zl[i] = a; }
var d = new double[n]; for (var i = 1; i < n; i++) { var q = zl[i] * Complex.Conjugate(zl[i - 1]); d[i] = Math.Atan2(q.Imaginary, q.Real); }
var spb = Fs / Baud;
ulong Sync = 0x07092A446F;
var found = 0;
if (args.Length > 1 && args[1] == "h") { var sb = new System.Text.StringBuilder(); for (var k = 0; (k + 1) * spb / 2 + 2 < n; k++) { double a = k * spb / 2, b = a + spb / 2, sum = 0; for (var i = (int)Math.Ceiling(a); i < b; i++) sum += d[i]; sb.Append(sum > 0.05 ? '1' : sum < -0.05 ? '0' : '-'); } Console.WriteLine(sb); }
if (args.Length > 1) { for (var phase = 0; phase < 8; phase += 2) { var off = phase * spb / 8; var sb = new System.Text.StringBuilder(); for (var k = 0; off + (k + 1) * spb + 2 < n; k++) { double a = off + k * spb, b = a + spb, sum = 0; for (var i = (int)Math.Ceiling(a); i < b; i++) sum += d[i]; sb.Append(sum > 0 ? '1' : '0'); } Console.WriteLine($"phase {phase}: {sb}"); } }
for (var phase = 0; phase < 8; phase++)
{
    var off = phase * spb / 8;
    var bits = new List<int>();
    for (var k = 0; off + (k + 1) * spb + 2 < n; k++)
    {
        double a = off + k * spb, b = a + spb, sum = 0;
        for (var i = (int)Math.Ceiling(a); i < b; i++) sum += d[i];
        bits.Add(sum > 0 ? 1 : 0);
    }
    foreach (var diff in new[] { false, true })
    foreach (var inv in new[] { false, true })
    {
        var s = new int[bits.Count]; var acc = 0;
        for (var i = 0; i < s.Length; i++) { if (diff) { acc ^= bits[i] ^ (inv ? 1 : 0); s[i] = acc; } else s[i] = bits[i] ^ (inv ? 1 : 0); }
        for (var i = 0; i + 40 + 112 <= s.Length; i++)
        {
            ulong w = 0; for (var k = 0; k < 40; k++) w = (w << 1) | (uint)s[i + k];
            var err = BitOperations.PopCount(w ^ Sync);
            if (err <= 4)
            {
                found++;
                Console.WriteLine($"phase {phase} diff {diff} inv {inv} at bit {i} sync errors {err}: " + string.Concat(s.Skip(i + 40).Take(112)));
            }
        }
    }
}
Console.WriteLine($"hits {found}");
