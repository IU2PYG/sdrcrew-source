// Finds TETRA carriers with the program's own scanner and records raw IQ (8-bit unsigned, 1.8 Msps, tuned 500 kHz below the carrier) for the native decoder.
//   dotnet run -c Release --project tools/TetraRec -- scan [lowHz] [highHz]
//   dotnet run -c Release --project tools/TetraRec -- rec <carrierHz> <seconds> <outFile> [gainTenthsDb] [ppm]
using System.Net;
using System.Net.Sockets;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Tetra;

var mode = args.Length > 0 ? args[0] : "scan";
if (mode == "scan")
{
    long lo = args.Length > 1 ? long.Parse(args[1]) : 380_000_000, hi = args.Length > 2 ? long.Parse(args[2]) : 400_000_000;
    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(8));
    var list = await TetraScanner.ScanAsync(0, lo, hi, 400, m => Console.WriteLine("  " + m), cts.Token, 1);
    Console.WriteLine($"{list.Count} confirmed carriers");
    foreach (var c in list) Console.WriteLine($"{c.FrequencyHz} Hz  {c.LevelDb:0.0} dB");
    return;
}

var carrier = long.Parse(args[1]); var seconds = int.Parse(args[2]); var outFile = args[3];
var gain = args.Length > 4 ? int.Parse(args[4]) : 400; var ppm = args.Length > 5 ? int.Parse(args[5]) : 1;
var port = await RtlTcpHub.Instance.EnsureAsync(0);
using var client = new TcpClient(); await client.ConnectAsync(IPAddress.Loopback, port);
var s = client.GetStream();
void Send(byte cmd, uint v) { var b = new byte[] { cmd, (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v }; s.Write(b, 0, 5); }
Send(0x02, 1_800_000); Send(0x03, 1); Send(0x04, (uint)gain); Send(0x05, unchecked((uint)ppm)); Send(0x01, (uint)(carrier - 500_000));
var buf = new byte[65536]; long need = 1_800_000L * 2 * seconds, got = 0;
using var f = File.Create(outFile);
await Task.Delay(500);
while (got < need) { var n = await s.ReadAsync(buf); if (n <= 0) break; f.Write(buf, 0, n); got += n; }
Console.WriteLine($"wrote {got} bytes ({got / 3_600_000.0:0.0} s) to {outFile}");
