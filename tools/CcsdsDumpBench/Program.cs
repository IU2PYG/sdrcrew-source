using SDRCrew.Web.Services.Satellite;

// CcsdsDumpBench file [frameSize=0 (detect)] [outDir] [asmBytes=4]   Generic CCSDS frame file analyser (S/X-band science downlink frames).
var path = args[0]; var fs = args.Length > 1 ? int.Parse(args[1]) : 0; var outDir = args.Length > 2 && args[2] != "-" ? args[2] : null; var asm = args.Length > 3 ? int.Parse(args[3]) : 4;
var r = CcsdsDump.Analyze(path, outDir, Console.WriteLine, fs, asm);
if (r == null) return;
Console.WriteLine($"{Path.GetFileName(path)}: frame {r.FrameSize} byte, {r.Layout}, parita RS {r.Parity}, FECF {r.Fecf}, {r.Frames} frame, SCID piu frequente {r.Scid}, riallineamenti {r.Resyncs}");
Console.WriteLine("  canali virtuali: " + string.Join(", ", r.VcFrames.OrderBy(k => k.Key).Select(k => $"VC{k.Key}:{k.Value}")));
foreach (var a in r.Apids.Where(a => a.Packets >= 3).OrderByDescending(a => a.Packets).Take(25)) Console.WriteLine($"  VC{a.Vc} APID {a.Apid}: {a.Packets} pacchetti, {a.Bytes} byte, lunghezze {a.MinLen}-{a.MaxLen}, salti di sequenza {a.SeqGaps}, con intestazione secondaria {a.SecHdrPackets}");
if (outDir != null && r != null && Directory.GetFiles(outDir, "vc4_apid2*.bin").Length > 0 && r.Scid == 538)
{
    var pk = Directory.GetFiles(outDir, "vc4_apid*.bin").SelectMany(ProbaVSband.ReadPacketFile);
    ProbaVSband.Assemble(pk, Path.Combine(outDir, "probav"), Console.WriteLine);
}

if (outDir != null && r != null && r.Scid == 558 && File.Exists(Path.Combine(outDir, "vc1_apid100.bin")))
    MatsNadir.Assemble(ProbaVSband.ReadPacketFile(Path.Combine(outDir, "vc1_apid100.bin")), Path.Combine(outDir, "mats"), Console.WriteLine);
