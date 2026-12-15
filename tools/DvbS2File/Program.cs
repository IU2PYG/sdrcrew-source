using System.Globalization;
using SDRCrew.Web.Services.Satellite;

// DvbS2File file.u8 [fs=2048000] [baud=500000] [rolloff=0.35] [seconds=3] [skipSeconds=0] [out.ts]   Real DVB-S2 recording (unsigned 8-bit I/Q) -> DvbS2Receiver (normal and short frames)
var inv = CultureInfo.InvariantCulture; var path = args[0]; var fs = args.Length > 1 ? double.Parse(args[1], inv) : 2048000; var baud = args.Length > 2 ? double.Parse(args[2], inv) : 500000;
var ro = args.Length > 3 ? double.Parse(args[3], inv) : 0.35; var sec = args.Length > 4 ? double.Parse(args[4], inv) : 3; var skip = args.Length > 5 ? double.Parse(args[5], inv) : 0; var outTs = args.Length > 6 ? args[6] : null;
using var f = File.OpenRead(path); f.Seek((long)(skip * fs) * 2, SeekOrigin.Begin); var n = (int)(sec * fs); var raw = new byte[n * 2]; var got = f.Read(raw, 0, raw.Length) / 2;
var i = new float[got]; var q = new float[got]; for (var k = 0; k < got; k++) { i[k] = (raw[2 * k] - 127.5f) / 127.5f; q[k] = (raw[2 * k + 1] - 127.5f) / 127.5f; }
double mi = i.Average(), mq = q.Average(); for (var k = 0; k < got; k++) { i[k] -= (float)mi; q[k] -= (float)mq; }
var y = DvbS2Receiver.Symbols(i, q, fs, baud, ro); Console.WriteLine($"campioni {got}, simboli {y.Length}");
var rx = new DvbS2Receiver { Log = Console.WriteLine, MaxIter = int.Parse(Environment.GetEnvironmentVariable("ITER") ?? "50") }; var ts = new List<byte[]>(); var res = rx.Decode(y, p => ts.Add(p));
Console.WriteLine($"trame {res.Frames}, valide {res.GoodFrames}, pacchetti TS {ts.Count}");
var pids = ts.GroupBy(p => ((p[1] & 0x1F) << 8) | p[2]).OrderByDescending(g => g.Count()).Take(8).Select(g => $"PID {g.Key}: {g.Count()}"); Console.WriteLine(string.Join(", ", pids));
if (outTs != null && ts.Count > 0) { File.WriteAllBytes(outTs, ts.SelectMany(p => p).ToArray()); Console.WriteLine("scritto " + outTs); }

if (Environment.GetEnvironmentVariable("PWR") == "1")
{
    var line = new System.Text.StringBuilder();
    for (var k = 0; k < 40; k++) { var p0 = 26034 + 8370 * k + (k / 5 > 0 ? 0 : 0); if (p0 + 8370 >= y.Length) break; double pw = 0, pw2 = 0; for (var j = 0; j < 8280; j++) { var a = y[p0 + 90 + j]; pw += a.Magnitude * a.Magnitude; } var h = 4140; for (var j = 0; j < h; j++) { var a = y[p0 + 90 + j]; pw2 += a.Magnitude * a.Magnitude; } line.Append($"{k}:{pw / 8280:0.00}/{pw2 / h:0.00} "); }
    Console.WriteLine("potenza media per trama: " + line);
}
