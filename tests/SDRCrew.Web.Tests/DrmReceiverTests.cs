using System.Numerics;
using SDRCrew.Web.Services.Drm;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class DrmReceiverTests
{
    private readonly ITestOutputHelper _out;
    public DrmReceiverTests(ITestOutputHelper o) { _out = o; }

    private sealed class Result { public int Fac, FacTotal, Msc, HeaderOk, Aus; public List<byte[]> AuList = new(); public DrmAudioInfo? Audio; public DrmSdcInfo? Sdc; public string Final = ""; }

    private Result Run(string file, double seconds = 0, bool track = true)
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("DRM_SPAN"), out var spanEnv)) DrmChannel.Span = spanEnv; if (Environment.GetEnvironmentVariable("DRM_NONOISE") == "1") DrmChannel.NoiseWeights = false; if (int.TryParse(Environment.GetEnvironmentVariable("DRM_ITER"), out var itEnv)) DrmMlcSm.Iterations = itEnv;
        var dir = DrmFrontEndTests.SamplesDir(); var res = new Result(); if (dir == null) return res;
        var path = Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar)); if (!File.Exists(path)) return res;
        var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate) { TrackingEnabled = track, DebugTrack = Environment.GetEnvironmentVariable("DRM_DEBUG") == "1" }; var sfp = new DrmXheaacSuperframe(); DrmSdcInfo? sdc = null;
        rx.SdcDecoded += s => { sdc = s; };
        rx.Log += m => _out.WriteLine("  " + m);
        rx.MscFrameDecoded += f =>
        {
            res.Msc++; var a = sdc?.Audio.Values.FirstOrDefault(); if (a == null || a.Coding != 3 || f.Streams.Length == 0) return; res.Audio = a;
            var list = sfp.Parse(f.Streams[0], a.TextFlag);
            if (list == null) { sfp.Reset(); return; }
            res.HeaderOk++; res.AuList.AddRange(list);
        };
        var n = seconds > 0 ? Math.Min(x.Length, (int)(seconds * rate)) : x.Length; var chunk = rate / 2;
        for (var i = 0; i < n; i += chunk) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(chunk, n - i)));
        res.Fac = rx.FacValid; res.FacTotal = rx.FacTotal; res.Aus = res.AuList.Count; res.Sdc = rx.Sdc;
        res.Final = $"locked {rx.Locked}, mode {rx.Mode}, occ {rx.Occupancy}, freq {rx.FreqOffsetHz:0.00} Hz, SNR {rx.SnrDb:0.0} dB";
        return res;
    }

    [Theory]
    [InlineData("good/CRN1_13825kHz_iq.wav", "crn1")]
    [InlineData("good/BBCWorldService3955kHz_IQ.wav", "bbc")]
    [InlineData("good/DRM_6030.000_iq.wav", "drm6030")]
    [InlineData("good/FMGold_DRM_iq.wav", "fmgold")]   // xHE-AAC stereo
    public void Receiver_follows_a_whole_recording(string file, string name)
    {
        var r = Run(file); if (r.Audio == null && r.Msc == 0 && r.FacTotal == 0) return;
        _out.WriteLine($"{name}: FAC {r.Fac}/{r.FacTotal}, MSC frames {r.Msc}, superframes with valid header {r.HeaderOk}, access units {r.Aus}; {r.Final}");
        if (r.Audio != null && r.Sdc != null)
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "research_notes", "xheaac"); Directory.CreateDirectory(dir);
            var xc = DrmXheaacConfig.Parse(r.Audio.Config, r.Audio.Mode == 2)!; var asc = xc.ToAudioSpecificConfig(DrmXheaacConfig.UsacRateIndex(r.Audio.SampleRateHz), r.Audio.SampleRateHz);
            using (var fs = File.Create(Path.Combine(dir, name + "_full.raw"))) { fs.Write(asc); foreach (var a in r.AuList) fs.Write(a); }
            File.WriteAllLines(Path.Combine(dir, name + "_full.meta"), new[] { "-dec_info_init:" + asc.Length, "-ia_mp4_stsz_entries:" + r.AuList.Count }.Concat(r.AuList.Select(a => "-ia_mp4_stsz_size:" + a.Length)));
        }
        Assert.True(r.FacTotal > 0 && r.Fac > r.FacTotal / 3, "FAC");
        Assert.True(r.HeaderOk > Math.Min(40, r.Msc / 6), "audio super frame headers");           // the BBC and DRM_6030 recordings fade deeply: about a quarter of the frames survive
    }

    [Fact]
    public void Tracking_off_vs_on()
    {
        foreach (var track in new[] { false, true })
        {
            foreach (var f in new[] { "good/CRN1_13825kHz_iq.wav", "good/BBCWorldService3955kHz_IQ.wav", "good/DRM_6030.000_iq.wav", "good/FMGold_DRM_iq.wav" }) { var r = Run(f, 0, track); if (r.FacTotal == 0) return;
            _out.WriteLine($"{f} tracking {track}: FAC {r.Fac}/{r.FacTotal}, MSC {r.Msc}, headers {r.HeaderOk}, AUs {r.Aus}; {r.Final}"); }
        }
    }

    private static byte[] Segment(bool toggle, bool first, bool last, int segNum, string text)
    {
        var body = System.Text.Encoding.UTF8.GetBytes(text); var h0 = (toggle ? 0x80 : 0) | (first ? 0x40 : 0) | (last ? 0x20 : 0) | (body.Length - 1); var h1 = first ? 0xF0 : (segNum & 7) << 4;
        var pre = new List<byte> { (byte)h0, (byte)h1 }; pre.AddRange(body); var bits = new byte[8 * pre.Count]; for (var i = 0; i < bits.Length; i++) bits[i] = (byte)(pre[i >> 3] >> (7 - (i & 7)) & 1);
        var crc = DrmCoding.Crc(bits, bits.Length, 16); pre.Add((byte)(crc >> 8)); pre.Add((byte)crc); return pre.ToArray();
    }

    [Fact]
    public void Text_message_segments_are_reassembled()
    {
        var tm = new DrmTextMessage(); string? got = null; tm.MessageChanged += s => got = s;
        var segs = new[] { Segment(true, true, false, 0, "Hello DRM wor"), Segment(true, false, true, 1, "ld - 73 de IU2") };         // first (10) then last (01)
        foreach (var seg in segs)
        {
            tm.Feed(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF });
            for (var i = 0; i < seg.Length; i += 4) { var four = new byte[4]; Array.Copy(seg, i, four, 0, Math.Min(4, seg.Length - i)); tm.Feed(four); }
            tm.Feed(new byte[4]);
        }
        Assert.Equal("Hello DRM world - 73 de IU2", got);
    }

    [Theory]
    [InlineData("test/Test_Mode_B_10kHz_IQ_Pos_26dB_SNR.wav")]
    [InlineData("test/Test_Mode_B_10kHz_IQ_Pos_Zero_Split_26dB_SNR.wav")]
    [InlineData("test/Test_Mode_A_20kHz_IQ_Pos_Split_2X_Upscale_26dB_SNR.wav")]
    public void Explore_test_recordings(string file)
    {
        var r = Run(file); if (r.FacTotal == 0 && r.Msc == 0) { _out.WriteLine(file + ": nothing"); return; }
        _out.WriteLine($"{file}: FAC {r.Fac}/{r.FacTotal}, MSC {r.Msc}, SDC {(r.Sdc != null ? r.Sdc.ToString() : "-")}; {r.Final}");
    }

    [Theory]
    [InlineData("test/Test_Mode_B_10kHz_IQ_Pos_26dB_SNR.wav")]
    [InlineData("test/Test_Mode_B_10kHz_IQ_Pos_Zero_Split_26dB_SNR.wav")]
    public void Aac_super_frames_split_into_frames(string file)
    {
        var dir = DrmFrontEndTests.SamplesDir(); if (dir == null) return;
        var path = Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar)); if (!File.Exists(path)) return;
        var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); DrmSdcInfo? sdc = null; var tm = new DrmTextMessage(); string? text = null; tm.MessageChanged += m => text = m;
        int ok = 0, total = 0; var sizes = new List<int>();
        rx.SdcDecoded += s => sdc = s;
        rx.MscFrameDecoded += f =>
        {
            var a = sdc?.Audio.Values.FirstOrDefault(); if (a == null || a.Coding != 0) return; total++;
            var frames = DrmAacSuperframe.Split(f.Streams[0], DrmAacSuperframe.FramesPerSuperframe(a.SampleRateHz), a.TextFlag);
            if (frames != null) { ok++; if (sizes.Count < 12) sizes.AddRange(frames.Select(fr => fr.Data.Length)); }
            var tb = DrmAacSuperframe.TextBytes(f.Streams[0], a.TextFlag); if (tb.Length == 4) tm.Feed(tb);
        };
        for (var i = 0; i < x.Length; i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
        _out.WriteLine($"{file}: {ok}/{total} super frames split; first frame sizes {string.Join(",", sizes.Take(12))}; text: {text}");
        Assert.True(total > 20 && ok > total * 9 / 10);
    }

    [Theory]
    [InlineData("good/CRN1_13825kHz_iq.wav", "crn1")]
    [InlineData("good/BBCWorldService3955kHz_IQ.wav", "bbc")]
    [InlineData("test/Test_Mode_B_10kHz_IQ_Pos_26dB_SNR.wav", "testb_aac")]
    [InlineData("good/FMGold_DRM_iq.wav", "fmgold")]
    [InlineData("more/DW_ModeB_10kHz.wav", "dw_modeb")]
    [InlineData("more/ProjectQoSAM_ModeC_10kHz.wav", "qosam_modec")]
    [InlineData("more/RNWB_ModeC_10kHz.wav", "rnwb_modec")]
    [InlineData("more/R_Nigeria_Mode_C_10kHz_flipped_spectrum.wav", "nigeria_modec")]
    public void Pipeline_turns_a_recording_into_a_wav(string file, string name)
    {
        var dir = DrmFrontEndTests.SamplesDir(); if (dir == null) return;
        var path = Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar)); if (!File.Exists(path)) return;
        var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); var pl = new DrmAudioPipeline(rx); var pcm = new MemoryStream();
        pl.AudioReady += (b, r) => pcm.Write(b, 0, b.Length);
        for (var i = 0; i < x.Length; i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
        _out.WriteLine($"{name}: {pcm.Length / 4 / 48000.0:0.0} s of audio, {pl.AudioUnits} access units, errors {pl.DecodeErrors}, aac crc errors {pl.AacCrcErrors}, label '{pl.ServiceLabel}', text '{pl.Text}', codec {pl.CodecName}");
        var dirOut = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "research_notes", "xheaac"); Directory.CreateDirectory(dirOut);
        using (var fs = File.Create(Path.Combine(dirOut, name + "_native.wav")))
        {
            var data = pcm.ToArray(); var h = new byte[44]; System.Text.Encoding.ASCII.GetBytes("RIFF").CopyTo(h, 0); BitConverter.GetBytes(36 + data.Length).CopyTo(h, 4); System.Text.Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(h, 8);
            BitConverter.GetBytes(16).CopyTo(h, 16); BitConverter.GetBytes((short)1).CopyTo(h, 20); BitConverter.GetBytes((short)2).CopyTo(h, 22); BitConverter.GetBytes(48000).CopyTo(h, 24); BitConverter.GetBytes(48000 * 4).CopyTo(h, 28); BitConverter.GetBytes((short)4).CopyTo(h, 32); BitConverter.GetBytes((short)16).CopyTo(h, 34);
            System.Text.Encoding.ASCII.GetBytes("data").CopyTo(h, 36); BitConverter.GetBytes(data.Length).CopyTo(h, 40); fs.Write(h); fs.Write(data);
        }
        Assert.True(pl.AudioUnits > 20);
    }

    [Fact]
    public void Survey_more_recordings()
    {
        var dir = DrmFrontEndTests.SamplesDir(); if (dir == null) return; var more = Path.Combine(dir, "more"); if (!Directory.Exists(more)) return;
        foreach (var path in Directory.GetFiles(more, "*.wav").OrderBy(p => p))
        {
            var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); DrmSdcInfo? sdc = null; var msc = 0; rx.SdcDecoded += s => sdc = s; rx.MscFrameDecoded += _ => msc++;
            try { for (var i = 0; i < x.Length; i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i))); } catch (Exception e) { _out.WriteLine(Path.GetFileName(path) + ": " + e.GetType().Name); continue; }
            _out.WriteLine($"{Path.GetFileName(path)}: rate {rate}, FAC {rx.FacValid}/{rx.FacTotal}, MSC {msc}, locked {rx.Locked} {rx.Mode} occ {rx.Occupancy} SNR {rx.SnrDb:0}; fac {rx.Fac}; audio {(sdc != null ? string.Join("; ", sdc.Audio.Values) : "-")}; streams {(sdc != null ? string.Join(",", sdc.Streams) : "-")} prot {sdc?.ProtectionA}/{sdc?.ProtectionB}");
        }
    }

    [Theory]
    [InlineData("more/DW_ModeB_10kHz.wav")]
    [InlineData("more/RNWB_ModeC_10kHz.wav")]
    public void Explore_acquire_windows(string file)
    {
        var dir = DrmFrontEndTests.SamplesDir(); if (dir == null) return; var path = Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar)); if (!File.Exists(path)) return;
        var (x, rate) = DrmFrontEndTests.ReadIq(path);
        for (var t0 = 0; t0 + 4 * rate < x.Length && t0 < 40 * rate; t0 += 8 * rate)
        {
            { var sg1 = x.Skip(t0).Take(4 * rate).ToArray(); var a4 = DrmFrontEnd.Acquire(sg1, rate); var y4 = DrmFrontEnd.Demodulate(DrmFrontEnd.Shift(sg1, a4.FracFreqHz, rate), a4.GuardStart, a4.Mode, rate, 60); var m4 = new DrmCellMap(a4.Mode, 3, rate); var f4 = DrmCells.FirstFrame(m4, a4.FramePhase) + m4.SymbolsPerFrame;
              var cells = DrmCells.Frame(y4, m4, a4.CarrierShift, f4, DrmCellMap.Fac, m4.SymbolsPerFrame, 65)!; for (var q = 0; q < 8; q++) { var rot = Complex.FromPolarCoordinates(1, q * Math.PI / 4); var ok = 0; for (var fr = f4; fr + m4.SymbolsPerFrame + 3 <= y4.Length; fr += m4.SymbolsPerFrame) { var cc = DrmCells.Frame(y4, m4, a4.CarrierShift, fr, DrmCellMap.Fac, m4.SymbolsPerFrame, 65); if (cc != null && DrmFac.TryDecode(cc.Select(z => z * rot).ToArray(), out _, out _)) ok++; } if (ok > 0) _out.WriteLine($"   rotation {q * 45} deg: {ok} FAC valid"); }
              _out.WriteLine("   FAC cell phases (deg): " + string.Join(" ", cells.Take(24).Select(z => ((int)Math.Round(z.Phase * 180 / Math.PI)).ToString())));
              var hh = DrmChannel.Estimate(y4, m4, a4.CarrierShift, f4 + 5, 5); _out.WriteLine("   H phase over carriers (deg): " + string.Join(" ", Enumerable.Range(0, hh.Length).Where(i => i % 12 == 0).Select(i => ((int)Math.Round(hh[i].Phase * 180 / Math.PI)).ToString())) + " |H| " + string.Join(" ", Enumerable.Range(0, hh.Length).Where(i => i % 24 == 0).Select(i => hh[i].Magnitude.ToString("0")))); }
            { var sg0 = x.Skip(t0).Take(4 * rate).ToArray(); var a3 = DrmFrontEnd.Acquire(sg0, rate); var y3 = DrmFrontEnd.Demodulate(DrmFrontEnd.Shift(sg0, a3.FracFreqHz, rate), a3.GuardStart, a3.Mode, rate, 60); var spf3 = new DrmCellMap(a3.Mode, 3, rate).SymbolsPerFrame;
              for (var dp = -3; dp <= 3; dp++) for (var ds = -2; ds <= 2; ds += 4) { var o = DrmCells.FindOccupancy(y3, a3.Mode, rate, a3.CarrierShift + ds, ((a3.FramePhase + dp) % spf3 + spf3) % spf3, out var v3); if (v3 > 0) _out.WriteLine($"   dp {dp} dshift {ds}: occ {o} valid {v3}"); } }
            foreach (var conj in new[] { false, true })
            {
                var sg = x.Skip(t0).Take(4 * rate).Select(v => conj ? Complex.Conjugate(v) : v).ToArray(); var a2 = DrmFrontEnd.Acquire(sg, rate); var xs = DrmFrontEnd.Shift(sg, a2.FracFreqHz, rate); var y = DrmFrontEnd.Demodulate(xs, a2.GuardStart, a2.Mode, rate, 60);
                var occ = DrmCells.FindOccupancy(y, a2.Mode, rate, a2.CarrierShift, a2.FramePhase, out var valid); _out.WriteLine($"   conj={conj}: shift {a2.CarrierShift} occupancy {occ} valid FAC {valid}");
            }
            var seg = x.Skip(t0).Take(4 * rate).ToArray(); var acq = DrmFrontEnd.DetectMode(seg, 0, seg.Length, rate, out var all);
            { var a2 = DrmFrontEnd.Acquire(seg, rate); var xs = DrmFrontEnd.Shift(seg, a2.FracFreqHz, rate); var y = DrmFrontEnd.Demodulate(xs, a2.GuardStart, a2.Mode, rate, 60);
              var occ = DrmCells.FindOccupancy(y, a2.Mode, rate, a2.CarrierShift, a2.FramePhase, out var valid); _out.WriteLine($"   rows {y.Length} occupancy {occ} valid {valid}");
              var map = new DrmCellMap(a2.Mode, 3, rate); var first = DrmCells.FirstFrame(map, a2.FramePhase); var c = DrmCells.Frame(y, map, a2.CarrierShift, first + map.SymbolsPerFrame, DrmCellMap.Fac, map.SymbolsPerFrame, 65); _out.WriteLine($"   first {first} spf {map.SymbolsPerFrame} cells {(c == null ? "null" : c.Length.ToString())} kmin {map.Kmin} n {map.FftSize}");
              if (c != null) { Complex m = 0; foreach (var z in c) m += Complex.Pow(z / z.Magnitude, 4); _out.WriteLine($"   constellation {m.Real / c.Length:0.00} {m.Imaginary / c.Length:0.00}; shift {a2.CarrierShift} frac {a2.FracFreqHz}"); } }
            _out.WriteLine($"{file} t={t0 / rate}s: " + string.Join(" ", all.Select(a => $"{a.mode}:{a.coherence:0.00}")) + " -> " + DrmFrontEnd.Acquire(seg, rate));
        }
    }

    [Fact]
    public void Channel_estimate_span()
    {
        foreach (var span in new[] { 4 })
        {
            DrmChannel.Span = span;
            foreach (var f in new[] { "good/CRN1_13825kHz_iq.wav", "good/BBCWorldService3955kHz_IQ.wav", "good/DRM_6030.000_iq.wav", "good/FMGold_DRM_iq.wav" })
            {
                var r = Run(f); if (r.FacTotal == 0) return;
                _out.WriteLine($"span {span} {f}: FAC {r.Fac}/{r.FacTotal}, MSC {r.Msc}, headers {r.HeaderOk}, AUs {r.Aus}");
            }
        }
        DrmChannel.Span = 4;
    }
}
