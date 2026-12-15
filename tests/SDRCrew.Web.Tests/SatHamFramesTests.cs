using System;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

/// <summary>Real recordings of amateur satellites (daniestevez/satellite-recordings, Unlicense; research_notes/samples/satham, git-ignored).</summary>
public class SatHamFramesTests
{
    private readonly ITestOutputHelper _out; public SatHamFramesTests(ITestOutputHelper o) { _out = o; }

    internal static float[]? Load(string name, out int rate)
    {
        rate = 48000; var dir = AppContext.BaseDirectory; string? path = null;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir)) { var p = Path.Combine(dir, "research_notes", "samples", "satham", name + ".wav"); if (File.Exists(p)) { path = p; break; } }
        if (path == null) return null;
        var b = File.ReadAllBytes(path); var pos = 12; short[]? pcm = null;
        while (pos + 8 <= b.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(b, pos, 4); var len = BitConverter.ToInt32(b, pos + 4);
            if (id == "fmt ") rate = BitConverter.ToInt32(b, pos + 12);
            if (id == "data") { len = Math.Min(len, b.Length - pos - 8); pcm = new short[len / 2]; Buffer.BlockCopy(b, pos + 8, pcm, 0, pcm.Length * 2); break; }
            pos += 8 + len + (len & 1);
        }
        return pcm!.Select(s => s / 32768f).ToArray();
    }

    internal int Run(string file, SatFrames.Format fmt, Action<string>? log = null)
    {
        var audio = Load(file, out var rate); if (audio == null) return -1;
        var best = 0;
        foreach (var cut in new[] { 0.5, 0.6, 0.75, 1.0, 1.5, 2.0 })
            foreach (var invert in new[] { false, true })
            {
                var prevBit = false; var fr = new SyncFramer(fmt.Sync, fmt.SyncBits, fmt.MaxErrors, fmt.TakeBytes, fmt.Decode);
                fr.OnFrame = f => log?.Invoke($"   {fmt.Name} cut {cut}: {f.Length} bytes {Convert.ToHexString(f.Take(16).ToArray())}");
                var clk = new FskSymbolClock(rate, fmt.Baud, cut) { OnSymbol = s => { var v = invert ? -s : s; if (fmt.Nrzi) { var b = v > 0; var o = b == prevBit; prevBit = b; fr.PushBit(o); } else fr.PushSoft(v); } }; clk.Push(audio); fr.Finish();
                _out.WriteLine($"{file} {fmt.Name}: cut {cut}{(invert ? " inv" : "")}: sync hits {fr.SyncHits}, good frames {fr.Frames}");
                best = Math.Max(best, fr.Frames);
            }
        return best;
    }

    [Theory]
    [InlineData("lucky_7", "Lucky-7")]
    [InlineData("at03", "TT-64")]
    [InlineData("reaktor_hello_world", "Reaktor Hello World")]
    [InlineData("fossasat2", "FOSSASAT-2")]
    [InlineData("sat_3cat_1", "SAT-3CAT-1")]
    [InlineData("sanosat1", "SanoSat-1")]
    [InlineData("swiatowid", "Swiatowid")]
    [InlineData("eseo", "ESEO")]
    [InlineData("beesat_9", "BEESAT-9")]
    [InlineData("ideassat", "IDEASSat")]
    [InlineData("technosat", "Mobitex-NX")]
    [InlineData("floripasat_1", "NGHam 1200")]
    [InlineData("astrocast", "Astrocast FX.25 NRZ-I")]
    [InlineData("astrocast_old", "Astrocast FX.25")]
    [InlineData("aausat_4", "AAUSAT-4 2400")]
    public void Framed_fsk_satellites(string file, string name)
    {
        var fmt = SatFrames.Formats.First(f => f.Name == name); var n = Run(file, fmt, m => _out.WriteLine(m));
        if (n < 0) return; Assert.True(n > 0, $"{name}: no frame");
    }

    [Fact]
    public void Trisat_ccsds_concatenated()
    {
        var audio = Load("trisat", out var rate); if (audio == null) return; var best = 0;
        foreach (var cut in new[] { 0.6, 0.75, 1.0, 1.5 })
        {
            var soft = new System.Collections.Generic.List<float>(); var clk = new FskSymbolClock(rate, 9766, cut) { OnSymbol = x => soft.Add(x) }; clk.Push(audio);
            var dec = new CcsdsConcatDecoder { Differential = false, DualBasis = true, FrameSize = 223 }; var r = dec.Decode(soft);
            _out.WriteLine($"trisat cut {cut}: {soft.Count} symbols, {r.Count} frames" + (r.Count > 0 ? $", case {r[0].Case}, {Convert.ToHexString(r[0].Data.Take(16).ToArray())}" : ""));
            best = Math.Max(best, r.Count);
        }
        Assert.True(best > 0);
    }

    [Theory]
    [InlineData("tanusha3_pm", 1200)]
    [InlineData("snet_a", 1200)]
    [InlineData("swiatowid-ax25", 1200)]
    [InlineData("cape3", 1200)]
    [InlineData("upmsat_2", 1200)]
    public void Afsk_subcarrier_ax25(string file, int baud)
    {
        var audio = Load(file, out var rate); if (audio == null) return;
        foreach (var carrier in new[] { 1500, 1700, 1800, 2000, 2400 })
            foreach (var lp in new[] { 900.0, 1500.0 })
            {
                var d = AfskFront.Discriminate(audio, rate, carrier, lp); var best = 0;
                foreach (var cut in new[] { 0.6, 0.75, 1.0 })
                {
                    var n = 0; var rx = new FskPacketReceiver(rate, baud, cut); rx.OnFrame = (fr, scr) => { n++; _out.WriteLine($"   {file} fc {carrier} lp {lp}: {fr.Length} bytes {Convert.ToHexString(fr.Take(20).ToArray())}"); }; rx.Process(d);
                    best = Math.Max(best, n);
                }
                if (best > 0) _out.WriteLine($"{file} AFSK carrier {carrier} lp {lp}: {best} frames");
            }
    }

    [Fact]
    public void Snet_afsk_with_bch()
    {
        var audio = Load("snet_a", out var rate); if (audio == null) return; var best = 0;
        foreach (var carrier in new[] { 1400, 1500, 1600 })
            foreach (var lp in new[] { 900.0, 1500.0 })
            {
                var d = AfskFront.Discriminate(audio, rate, carrier, lp); var fmt = SatFrames.Formats.First(x => x.Name == "S-NET");
                foreach (var cut in new[] { 0.6, 1.0 })
                {
                    var fr = new SyncFramer(fmt.Sync, fmt.SyncBits, fmt.MaxErrors, fmt.TakeBytes, fmt.Decode); fr.OnFrame = p => _out.WriteLine($"   PDU {p.Length} bytes {Convert.ToHexString(p.Take(16).ToArray())}");
                    var clk = new FskSymbolClock(rate, 1200, cut) { OnSymbol = x => fr.PushSoft(x) }; clk.Push(d); fr.Finish();
                    _out.WriteLine($"snet carrier {carrier} lp {lp} cut {cut}: sync hits {fr.SyncHits}, PDUs {fr.Frames}"); best = Math.Max(best, fr.Frames);
                }
            }
        Assert.True(best > 0);
    }

    [Fact]
    public void Ua01_bpsk_double_nrzi()
    {
        var audio = Load("ua01", out var rate); if (audio == null) return; var best = 0;
        foreach (var pre in new[] { 0, 1, 2 })
        {
            var rx = new BpskPacketReceiver(rate, 9600); var soft = new System.Collections.Generic.List<float>(); rx.OnSoftSymbol = x => soft.Add(x); rx.Process(audio);
            foreach (var g3 in new[] { true, false })
            {
                var h = new BpskPacketReceiver.Hdlc(g3); var n = 0; h.OnFrame = fr => { n++; _out.WriteLine($"   frame {fr.Length} bytes {Convert.ToHexString(fr.Take(20).ToArray())}"); };
                var prev = false; var prev2 = false;
                foreach (var x in soft)
                {
                    var b = x > 0; var o = b;
                    if (pre >= 1) { o = b == prev; prev = b; }
                    if (pre >= 2) { var o2 = o == prev2; prev2 = o; o = o2; }
                    h.PushRaw(o);
                }
                _out.WriteLine($"ua01 pre-NRZI {pre} g3ruh {g3}: {soft.Count} symbols, {n} frames"); best = Math.Max(best, n);
            }
        }
        Assert.True(best > 0);
    }

    [Theory]
    [InlineData("smog_p_long", 1250)]
    public void Ao40_fec_fsk(string file, int baud)
    {
        var audio = Load(file, out var rate); if (audio == null) return; var best = 0;
        foreach (var b in new[] { 1250, 2500, 5000, 12500 })
            foreach (var cut in new[] { 0.6, 0.75, 1.0 })
            {
                var soft = new System.Collections.Generic.List<float>(); var clk = new FskSymbolClock(rate, b, cut) { OnSymbol = x => soft.Add(x) }; clk.Push(audio);
                var r = Ao40Fec.Decode(soft); if (r.Count > 0) _out.WriteLine($"{file} baud {b} cut {cut}: {soft.Count} symbols, {r.Count} AO-40 frames, first {Convert.ToHexString(r[0].Data.Take(16).ToArray())}");
                best = Math.Max(best, r.Count);
            }
        _out.WriteLine($"{file}: best {best}");
        if (file == "smog_p_long") Assert.True(best > 0);
    }

    [Theory]
    [InlineData("lucky_7", "Lucky-7")]
    [InlineData("sat_3cat_1", "SAT-3CAT-1")]
    [InlineData("eseo", "ESEO")]
    [InlineData("aausat_4", "AAUSAT-4")]
    [InlineData("smog_p_long", "AO-40")]
    [InlineData("ideassat", "IDEASSat")]
    public void Live_bank_finds_the_satellite_by_itself(string file, string expect)
    {
        var audio = Load(file, out var rate); if (audio == null) return; var names = new System.Collections.Generic.List<string>();
        var live = SatHamLive.ForAudio(rate); live.FrameDecoded += f => { names.Add(f.Satellite); _out.WriteLine(f.Text); };
        for (var i = 0; i < audio.Length; i += 4800) live.ProcessAudio(new ReadOnlySpan<float>(audio, i, Math.Min(4800, audio.Length - i)));
        live.Flush();
        Assert.Contains(names, n => n.StartsWith(expect));
    }

    [Fact]
    public void Audio_file_entry_point_decodes_a_wav()
    {
        var dir = AppContext.BaseDirectory; string? path = null;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir)) { var p = Path.Combine(dir, "research_notes", "samples", "satham", "fossasat2.wav"); if (File.Exists(p)) { path = p; break; } }
        if (path == null) return;
        Assert.True(SatHamAudioFile.IsMonoAudio(path)); var lines = SatHamAudioFile.Decode(path); foreach (var l in lines) _out.WriteLine(l);
        Assert.Contains(lines, l => l.StartsWith("FOSSASAT-2"));
    }

    /// <summary>SATSWEEP=1: AX.25 behind FSK at every common baud rate on every recording (diagnostics).</summary>
    [Fact]
    public void Sweep_ax25_fsk()
    {
        if (Environment.GetEnvironmentVariable("SATSWEEP") != "1") return;
        var dir = AppContext.BaseDirectory; string? d2 = null;
        for (var i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir)) { var p = Path.Combine(dir, "research_notes", "samples", "satham"); if (Directory.Exists(p)) { d2 = p; break; } }
        if (d2 == null) return;
        foreach (var f in Directory.GetFiles(d2, "*.wav").OrderBy(x => x))
        {
            var name = Path.GetFileNameWithoutExtension(f); var audio = Load(name, out var rate); if (audio == null) continue; var res = new System.Collections.Generic.List<string>();
            foreach (var baud in new[] { 1200, 2400, 4800, 9600, 19200 })
                foreach (var cut in new[] { 0.6, 0.75, 1.0 })
                {
                    var n = 0; var rx = new FskPacketReceiver(rate, baud, cut); rx.OnFrame = (fr, scr) => n++; rx.Process(audio);
                    if (n > 0) res.Add($"{baud}@{cut}:{n}");
                }
            if (res.Count > 0) _out.WriteLine($"SWEEP {name}: " + string.Join(" ", res));
        }
    }
}
