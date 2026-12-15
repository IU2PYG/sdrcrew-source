using System.Numerics;
using SDRCrew.Web.Services.Pager;

// usage: PagerBench flex <audio.wav>  |  PagerBench flexiq <iq.wav> <carrierHz>
// prints only headers (cycle.frame, phase, capcode, type, text length), never the text of real pages
var mode = args[0]; var path = args[1];
var b = File.ReadAllBytes(path); var ch = BitConverter.ToInt16(b, 22); var fs = BitConverter.ToInt32(b, 24); var bits = BitConverter.ToInt16(b, 34); var fmt = BitConverter.ToInt16(b, 20);
var at = 12; while (at + 8 < b.Length && System.Text.Encoding.ASCII.GetString(b, at, 4) != "data") at += 8 + BitConverter.ToInt32(b, at + 4);
at += 8; var bytes = bits / 8; var n = (b.Length - at) / (bytes * ch);
float Samp(int i, int c) { var o = at + (i * ch + c) * bytes; return bits == 8 ? (b[o] - 127.5f) / 127.5f : bits == 16 ? BitConverter.ToInt16(b, o) / 32768f : fmt == 3 ? BitConverter.ToSingle(b, o) : BitConverter.ToInt32(b, o) / 2147483648f; }
float[] audio; double rate = fs;
if (mode == "flexiq")
{
    var carrier = double.Parse(args[2]); var dec = Math.Max(1, (int)Math.Round(fs / 24000.0)); double outRate = fs / (double)dec;
    // mix to baseband, low-pass (boxcar average x2), FM discriminator, decimate
    var lp = new List<float>(); Complex prev = 0; Complex a1 = 0, a2 = 0; var cnt = 0;
    for (var i = 0; i < n; i++)
    {
        var c = new Complex(Samp(i, 0), Samp(i, 1)) * Complex.FromPolarCoordinates(1, -2 * Math.PI * carrier * i / fs);
        a1 += c; if (++cnt < dec) continue; cnt = 0; var z = a1 / dec; a1 = 0;
        var m = (z + a2) / 2; a2 = z;
        var d = m * Complex.Conjugate(prev); prev = m; lp.Add((float)(Math.Atan2(d.Imaginary, d.Real) / 1.2));
    }
    audio = lp.ToArray(); rate = outRate;
}
else { audio = new float[n]; for (var i = 0; i < n; i++) audio[i] = Samp(i, 0); }
Console.WriteLine($"{rate} Hz, {audio.Length} samples ({audio.Length / rate:0.0} s)");
if (Environment.GetEnvironmentVariable("MSB") == "1") FlexDecoder.MsbFirstInfo = true;
var d2 = new FlexDecoder(rate) { Diagnostics = true, EnableThirtyTwoHundred4Level = true }; if (Environment.GetEnvironmentVariable("DOFF") is { } dof) d2.FixedDataOffset = double.Parse(dof); var count = 0;
d2.Log += s => Console.WriteLine(s);
d2.Message += m => { count++; Console.WriteLine($"   message capcode {m.Address} {(m.IsNumeric ? "numeric" : "alpha")} {m.Text.Length} chars"); };
for (var i = 0; i < audio.Length; i += 2000) d2.Process(audio.AsSpan(i, Math.Min(2000, audio.Length - i)));
Console.WriteLine($"syncs {d2.Syncs}, frames {d2.Frames}, messages {count}, words ok {d2.WordsGood} bad {d2.WordsBad}");
