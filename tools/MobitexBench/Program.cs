using SDRCrew.Web.Services.Satellite;

// MobitexBench symbols.f32   soft symbols (float32) of a BEESAT-9 frame: every block must pass its CRC
var raw = File.ReadAllBytes(args[0]); var sym = new float[raw.Length / 4]; Buffer.BlockCopy(raw, 0, sym, 0, sym.Length * 4);
MobitexDeframer.Debug = true; var de = new MobitexDeframer(true);
de.OnFrame = f => Console.WriteLine($"frame: callsign {f.Callsign} (CRC {(f.CallsignOk ? "ok" : "no")}), header {Convert.ToHexString(f.Header.Take(3).ToArray())}, blocchi buoni {f.GoodBlocks}/{f.Blocks.Count}, dati {f.Data.Length} byte");
foreach (var s in sym) de.PushSoft(s);
Console.WriteLine($"{sym.Length} simboli, sync {de.SyncHits}, frame {de.Frames}");

// whole-frame check against the reference output (header without the control parity byte, callsign, CRC, then the data blocks)
var refPath = Path.Combine(Path.GetDirectoryName(args[0])!, "qa_mobitex_deframer_frame.bin");
if (File.Exists(refPath))
{
    var rf = File.ReadAllBytes(refPath); var de2 = new MobitexDeframer(true); byte[]? got = null;
    de2.OnFrame = f => got = f.Data; foreach (var s in sym) de2.PushSoft(s);
    Console.WriteLine(got != null && got.AsSpan().SequenceEqual(rf.AsSpan(10, got.Length)) ? $"dati identici al riferimento ({got.Length} byte)" : "DIVERSO dal riferimento");
}

// recordings (48 kHz audio): MobitexBench vector.f32 dir
if (args.Length > 1)
    foreach (var name in new[] { "amgu_1", "sokrat", "technosat" })
    {
        var b = File.ReadAllBytes(Path.Combine(args[1], name + ".wav")); var pos = 12; short[]? pcm = null; var rate = 48000;
        while (pos + 8 <= b.Length) { var id = System.Text.Encoding.ASCII.GetString(b, pos, 4); var len = BitConverter.ToInt32(b, pos + 4); if (id == "fmt ") rate = BitConverter.ToInt32(b, pos + 12); if (id == "data") { len = Math.Min(len, b.Length - pos - 8); pcm = new short[len / 2]; Buffer.BlockCopy(b, pos + 8, pcm, 0, pcm.Length * 2); break; } pos += 8 + len + (len & 1); }
        var audio = pcm!.Select(v => v / 32768f).ToArray();
        foreach (var cut in new[] { 0.6, 0.75, 1.0 })
        {
            var rx = new MobitexAudioReceiver(rate, cut); var first = "";
            rx.OnFrame = (f, nx) => { if (first == "") first = $"{(nx ? "NX" : "plain")} {f.Callsign} blocchi {f.GoodBlocks}/{f.Blocks.Count} dati {Convert.ToHexString(f.Data.Take(20).ToArray())}"; };
            rx.Process(audio); rx.Flush(); Console.WriteLine($"{name} (taglio {cut}): sync {rx.SyncHits}, frame {rx.Frames} {first}");
        }
    }
