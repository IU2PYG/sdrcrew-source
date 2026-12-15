using SDRCrew.Web.Services.Aprs;
using SDRCrew.Web.Services.Satellite;

// BpskBench file.wav [...]   48 kHz mono recordings with BPSK AX.25 on an audio subcarrier: tries 1200 and 9600 baud
foreach (var path in args)
{
    var b = File.ReadAllBytes(path); var pos = 12; short[]? pcm = null; var rate = 48000;
    while (pos + 8 <= b.Length)
    {
        var id = System.Text.Encoding.ASCII.GetString(b, pos, 4); var len = BitConverter.ToInt32(b, pos + 4);
        if (id == "fmt ") rate = BitConverter.ToInt32(b, pos + 12);
        if (id == "data") { len = Math.Min(len, b.Length - pos - 8); pcm = new short[len / 2]; Buffer.BlockCopy(b, pos + 8, pcm, 0, pcm.Length * 2); break; }
        pos += 8 + len + (len & 1);
    }
    var audio = pcm!.Select(s => s / 32768f).ToArray();
    var found = new List<string>(); var distinct = new HashSet<string>(); var total = 0;
    foreach (var baud in new[] { 1200, 9600 })
    {
        var rx = new BpskPacketReceiver(rate, baud);
        if (args.Length == 1) rx.Debug = m => Console.WriteLine($"  [{baud}] {m}");
        rx.OnFrame = (f, scr) => { total++; if (distinct.Add(Convert.ToHexString(f))) found.Add($"{baud} baud {(scr ? "G3RUH" : "NRZI ")}, portante {rx.CarrierHz:0} Hz: {Ax25Text.Describe(f)}  HEX={Convert.ToHexString(f)}"); };
        rx.Process(audio);
        if (args.Length == 1) Console.WriteLine($"  [{baud}] portante {rx.CarrierHz:0} Hz, {rx.Frames} frame");
    }
    Console.WriteLine($"== {Path.GetFileName(path)}: {total} frame, {distinct.Count} distinti");
    foreach (var f in found.Take(3)) Console.WriteLine("   " + f);
}
