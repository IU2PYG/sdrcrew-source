using System.Numerics;
using SDRCrew.Web.Services.Vdl.Native;

// usage: VdlBench <iq.wav> [carrierHz]
var path = args[0]; var carrier = args.Length > 1 ? double.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 0.0;
var b = File.ReadAllBytes(path); var ch = BitConverter.ToInt16(b, 22); var fs = BitConverter.ToInt32(b, 24); var bits = BitConverter.ToInt16(b, 34); var fmt = BitConverter.ToInt16(b, 20);
var at = 12; while (at + 8 < b.Length && System.Text.Encoding.ASCII.GetString(b, at, 4) != "data") at += 8 + BitConverter.ToInt32(b, at + 4);
at += 8; var bytes = bits / 8; var n = (b.Length - at) / (bytes * ch);
float Samp(int i, int c) { var o = at + (i * ch + c) * bytes; return bits == 16 ? BitConverter.ToInt16(b, o) / 32768f : fmt == 3 ? BitConverter.ToSingle(b, o) : BitConverter.ToInt32(b, o) / 2147483648f; }
var re = new float[n]; var im = new float[n];
for (var i = 0; i < n; i++) { var c = new Complex(Samp(i, 0), Samp(i, 1)) * Complex.FromPolarCoordinates(1, -2 * Math.PI * carrier * i / fs); re[i] = (float)c.Real; im[i] = (float)c.Imaginary; }
if (Environment.GetEnvironmentVariable("FSOVR") is { } fo) fs = int.Parse(fo);
if (Environment.GetEnvironmentVariable("DEC") is { } dec)
{
    var d = int.Parse(dec); var nn = n / d; var r2 = new float[nn]; var i2 = new float[nn];
    for (var k = 0; k < nn; k++) { double a = 0, q = 0; for (var j = 0; j < d; j++) { a += re[k * d + j]; q += im[k * d + j]; } r2[k] = (float)(a / d); i2[k] = (float)(q / d); }
    re = r2; im = i2; n = nn; fs /= d;
}
Console.WriteLine($"{fs} Hz, {n} samples ({n / (double)fs:0.0} s)");
if (Environment.GetEnvironmentVariable("MSB") == "1") VdlReceiver.MsbFirstBytes = true;
if (Environment.GetEnvironmentVariable("SYML") == "1") VdlReceiver.SymLsbFirst = true;
if (Environment.GetEnvironmentVariable("TG") is { } tg) VdlReceiver.TimingGain = double.Parse(tg, System.Globalization.CultureInfo.InvariantCulture);
if (Environment.GetEnvironmentVariable("PADF") == "1") VdlReceiver.PadFront = true;
var rx = new VdlReceiver(fs, 0.6, Environment.GetEnvironmentVariable("NOMF") != "1") { Diagnostics = true }; var good = 0; var total = 0;
if (Environment.GetEnvironmentVariable("THR") is { } thr) rx.DetectionThreshold = double.Parse(thr, System.Globalization.CultureInfo.InvariantCulture);
rx.Log += s => Console.WriteLine(s);
rx.BurstReceived += br =>
{
    total++; var ok = br.Frames.Count(f => f.CrcOk); good += ok;
    Console.WriteLine($"t={br.StartSample / (double)fs:0.000}s uw {br.UwScore:0.00} off {br.FrequencyOffsetHz:0} Hz len {br.LengthBits} bits blocks {br.Blocks} rs fixed {br.CorrectedBytes} failed {br.FailedBlocks} frames {br.Frames.Count} crc ok {ok}");
    if (br.FailedBlocks == 0 && br.LengthBits > 1000) File.WriteAllText(Path.Combine(Path.GetTempPath(), $"vdl_raw_{br.StartSample}.hex"), Convert.ToHexString(br.RawBytes));
    if (br.FailedBlocks == 0) Console.WriteLine("    RAW " + Convert.ToHexString(br.RawBytes.AsSpan(0, Math.Min(64, br.RawBytes.Length))));
    foreach (var f in br.Frames.Where(f => f.CrcOk)) Console.WriteLine("    " + Convert.ToHexString(f.Octets.AsSpan(0, Math.Min(400, f.Octets.Length))));
};
for (var i = 0; i < n; i += 4096) { var m = Math.Min(4096, n - i); rx.Process(re.AsSpan(i, m), im.AsSpan(i, m)); }
Console.WriteLine($"bursts {total}, good frames {good}");
