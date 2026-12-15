using SDRCrew.Web.Services.Satellite;

// Fy4Bench file.wav outDir [baud=90000] [startSec=0] [segSec=20] [maxSeg=1]   DVB-S2 LRIT (FY-4) from a 16-bit stereo I/Q wav
var path = args[0]; var outDir = args[1]; var baud = args.Length > 2 ? double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 90000;
var startSec = args.Length > 3 ? double.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture) : 0; var segSec = args.Length > 4 ? double.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture) : 20; var maxSeg = args.Length > 5 ? int.Parse(args[5]) : 1;
using var f = File.OpenRead(path); var hdr = new byte[44]; f.Read(hdr, 0, 44); var rate = BitConverter.ToInt32(hdr, 24); f.Position = 44 + (long)(startSec * rate) * 4;
var ex = new Fy4Lrit.CaduExtractor(); var vcdus = new List<byte[]>(); ex.OnVcdu = vcdus.Add; int frames = 0, good = 0, packets = 0; var pids = new Dictionary<int, int>(); var dumped = new Dictionary<int, int>();
for (var s = 0; s < maxSeg; s++)
{
    var n = (int)(segSec * rate); var raw = new byte[n * 4]; n = f.Read(raw, 0, raw.Length) / 4; if (n < rate) break;
    var i = new float[n]; var q = new float[n]; for (var k = 0; k < n; k++) { i[k] = BitConverter.ToInt16(raw, 4 * k) / 32768f; q[k] = BitConverter.ToInt16(raw, 4 * k + 2) / 32768f; }
    var y = DvbS2Receiver.Symbols(i, q, rate, baud, 0.25); Console.WriteLine($"segmento {s}: {y.Length} simboli");
    var rx = new DvbS2Receiver { Log = Console.WriteLine };
    var r = rx.Decode(y, ts => { packets++; var pid = (ts[1] & 0x1F) << 8 | ts[2]; pids[pid] = pids.GetValueOrDefault(pid) + 1; if (pid != 8191 && dumped.GetValueOrDefault(pid) < 2) { dumped[pid] = dumped.GetValueOrDefault(pid) + 1; Console.WriteLine($"TS PID {pid}: {Convert.ToHexString(ts.AsSpan(0, 64))}"); } var afc = ts[3] >> 4 & 3; var off = 4; if ((afc & 2) != 0) off += 1 + ts[4]; if ((afc & 1) != 0 && off < 188) ex.Push(ts.AsSpan(off)); });
    frames += r.Frames; good += r.GoodFrames;
}
Console.WriteLine($"trame {frames}, buone {good}, pacchetti TS {packets}, PID: " + string.Join(", ", pids.OrderByDescending(p => p.Value).Take(8).Select(p => $"{p.Key}:{p.Value}")) + $"; CADU {ex.Cadus}, validi {ex.Good}");
var files = GoesHritNative.Assemble(vcdus, outDir, Console.WriteLine); Console.WriteLine($"file {files.Files}, immagini {files.Images.Count}");
