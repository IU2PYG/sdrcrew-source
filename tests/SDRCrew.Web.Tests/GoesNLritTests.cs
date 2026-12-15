using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class GoesNLritTests
{
    private readonly ITestOutputHelper _out; public GoesNLritTests(ITestOutputHelper o) { _out = o; }

    [Fact]
    public void Real_goes_n_lrit_frames_give_files()
    {
        var dir = AppContext.BaseDirectory; string? path = null;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir)) { var p = Path.Combine(dir, "research_notes", "samples", "goesn", "goes_lrit.cadu"); if (File.Exists(p)) { path = p; break; } }
        if (path == null) return;
        var asm = new HritAssembler(); var files = new List<HritAssembler.LritFile>(); asm.OnFile = f => files.Add(f);
        using (var fs = File.OpenRead(path)) { var buf = new byte[1024]; while (fs.Read(buf, 0, 1024) == 1024) { if (buf[0] != 0x1A || buf[1] != 0xCF || buf[2] != 0xFC || buf[3] != 0x1D) continue; asm.PushVcdu(buf.AsSpan(4, 892).ToArray()); } }
        _out.WriteLine($"frames {asm.Frames} packets {asm.Packets} lost {asm.PacketsLost} files {files.Count} broken {asm.FilesBroken}");
        foreach (var g in files.GroupBy(f => (f.VcId, f.FileType)).OrderBy(g => g.Key)) _out.WriteLine($"VC {g.Key.VcId} type {g.Key.FileType}: {g.Count()} files, {g.Sum(f => (long)f.Bytes.Length)} B, e.g. '{g.First().Name}'");
        foreach (var f in files.Where(f => f.FileType != 214).Take(30)) _out.WriteLine($"VC {f.VcId} APID {f.Apid} #{f.FileCounter} {f.Bytes.Length} B type {f.FileType} hdr {f.HeaderLength} data {f.DataLength} '{f.Name}' img {f.ImageStructure}");
        var dcs = files.Where(f => f.FileType == 130).Take(2).ToList();
        foreach (var f in dcs) { _out.WriteLine("DCS " + f.Name + " data: " + Convert.ToHexString(f.Data.Take(160).ToArray())); _out.WriteLine("   ascii: " + new string(f.Data.Take(160).Select(x => x >= 32 && x < 127 ? (char)x : '.').ToArray())); }
        var outDir = Path.Combine(Path.GetDirectoryName(path)!, "dcs"); Directory.CreateDirectory(outDir); foreach (var f in files.Where(f => f.FileType == 130)) File.WriteAllBytes(Path.Combine(outDir, f.Name), f.Data);
        var msgs = files.Where(f => f.FileType == 130).SelectMany(f => GoesDcs.Parse(f.Data)).ToList();
        foreach (var m in msgs.Take(6)) _out.WriteLine($"DCP {m.Address} {m.TimeUtc:yyyy-MM-dd HH:mm:ss} {m.Status}{m.SignalDbm} off {m.FreqOffsetHz} ch {m.Channel} {m.Spacecraft}{m.Source} {m.Data.Length} B: {m.Text}");
        _out.WriteLine($"DCS messages {msgs.Count} in {files.Count(f => f.FileType == 130)} files");
        Assert.Equal(31, msgs.Count); Assert.All(msgs, m => { Assert.Equal(2016, m.TimeUtc.Year); Assert.Equal(8, m.Address.Length); Assert.InRange(m.Channel, 1, 266); });
        var tmp = Path.Combine(Path.GetTempPath(), "goesn_" + Guid.NewGuid().ToString("N"));
        try { Assert.Equal(31, GoesDcs.ProcessCadu(path, tmp)); Assert.True(File.Exists(Path.Combine(tmp, "dcs_messages.csv"))); } finally { try { Directory.Delete(tmp, true); } catch { } }
        Assert.True(files.Count > 0);
    }
}
