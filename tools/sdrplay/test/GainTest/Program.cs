// Drives SdrplayServer (internal, through reflection) against the stand-in sdrplay_api.dll (tools/sdrplay/fake_sdrplay_api.c)
// to check the gain policy without an RSP: LNA start state, AGC scheme and times, the manual table, band change, the
// IF-gain / overload rules of the automatic mode, and that the API is closed at the end.
//   usage: GainTest <scenario> [seconds]      scenarios: auto | manual | bands
using System.Net.Sockets;
using System.Reflection;
using SDRCrew.Web.Services;

var scenario = args.Length > 0 ? args[0] : "auto";
var seconds = args.Length > 1 ? int.Parse(args[1]) : 8;
var web = typeof(AppLog).Assembly;
var type = web.GetType("SDRCrew.Web.Services.Sdrplay.SdrplayServer")!;
var open = type.GetMethod("Open", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
var server = open.Invoke(null, new object[] { 100, "FAKE0001", "RSP1A (prova)" })!;
var port = (int)type.GetProperty("Port")!.GetValue(server)!;

using var client = new TcpClient("127.0.0.1", port);
var stream = client.GetStream();
var header = new byte[12]; int got = 0; while (got < 12) got += stream.Read(header, got, 12 - got);
Console.WriteLine($"header {System.Text.Encoding.ASCII.GetString(header, 0, 4)} gain steps {(header[8] << 24 | header[9] << 16 | header[10] << 8 | header[11])}");
void Cmd(byte c, uint p) { stream.Write(new byte[] { c, (byte)(p >> 24), (byte)(p >> 16), (byte)(p >> 8), (byte)p }); Thread.Sleep(150); }
var sink = new Thread(() => { var b = new byte[65536]; try { while (stream.Read(b, 0, b.Length) > 0) { } } catch { } }) { IsBackground = true };
sink.Start();

Cmd(0x02, 2_048_000);
if (scenario == "manual")
{
    Cmd(0x01, 100_000_000); Cmd(0x03, 1);
    foreach (var idx in new uint[] { 0, 6, 12, 16, 21, 28 }) { Console.WriteLine($"--- passo RTL {idx}"); Cmd(0x0D, idx); }
    Console.WriteLine("--- guadagno 25.0 dB via 0x04"); Cmd(0x04, 250);
}
else if (scenario == "bands")
{
    Cmd(0x03, 0);
    foreach (var f in new uint[] { 100_000_000, 190_000_000, 150_000_000, 14_000_000, 433_000_000, 1_090_000_000 }) { Console.WriteLine($"--- sintonia {f / 1e6} MHz (auto)"); Cmd(0x01, f); }
    Cmd(0x03, 1); Cmd(0x0D, 10);
    foreach (var f in new uint[] { 14_000_000, 100_000_000, 433_000_000 }) { Console.WriteLine($"--- sintonia {f / 1e6} MHz (manuale, passo 10)"); Cmd(0x01, f); }
}
else
{
    Cmd(0x01, 100_000_000); Cmd(0x03, 0);
    Thread.Sleep(seconds * 1000);
}
Thread.Sleep(500);
client.Close();
type.GetMethod("Dispose")!.Invoke(server, null);
RtlTcpHubClose();
Console.WriteLine("=== AppLog ===");
foreach (var l in AppLog.GetText().Split("\r\n")) if (l.Contains("[SDRplay]")) Console.WriteLine(l);

static void RtlTcpHubClose()
{
    var native = typeof(AppLog).Assembly.GetType("SDRCrew.Web.Services.Sdrplay.SdrplayNative")!;
    native.GetMethod("CloseApi")!.Invoke(null, null);
}
