using System;
using System.IO;
using System.Linq;
using System.Numerics;
using SDRCrew.Web.Services.Drm;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

/// <summary>Diagnostics (DRMFADE=1): does a receiver started fresh in the middle of a recording find a signal where the continuous one lost it?</summary>
public class DrmFadingSurveyTests
{
    private readonly ITestOutputHelper _out; public DrmFadingSurveyTests(ITestOutputHelper o) { _out = o; }

    [Theory]
    [InlineData("good/DRM_6030.000_iq.wav")]
    [InlineData("good/BBCWorldService3955kHz_IQ.wav")]
    [InlineData("good/CRN1_13825kHz_iq.wav")]
    public void Fresh_start_versus_continuous(string file)
    {
        if (Environment.GetEnvironmentVariable("DRMFADE") != "1") return;
        var dir = DrmFrontEndTests.SamplesDir(); if (dir == null) return; var path = Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar)); if (!File.Exists(path)) return;
        var (x, rate) = DrmFrontEndTests.ReadIq(path); var secs = x.Length / rate;
        var cont = new DrmReceiver(rate); var perSec = new int[secs + 1]; var perSecAll = new int[secs + 1]; var pos = 0;
        if (Environment.GetEnvironmentVariable("DRMTRACK") == "1") cont.DebugTrack = true;
        cont.Log += m => { if (!m.StartsWith("DRM FAC") && (cont.DebugTrack ? m.StartsWith("track") : true)) _out.WriteLine($"    [{pos / rate} s] {m}"); };
        cont.FacDecoded += _ => { if (pos / rate < perSec.Length) perSec[pos / rate]++; };
        var lastValid = 0;
        for (var i = 0; i < x.Length; i += rate / 2)
        {
            pos = i; cont.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
            if (i % (rate * 4) == 0 && i < rate * 100) { _out.WriteLine($"    t {i / rate,3} s: freq {cont.FreqOffsetHz,7:0.00} Hz, snr {cont.SnrDb,5:0.0}, FAC valid +{cont.FacValid - lastValid}"); lastValid = cont.FacValid; }
        }
        _out.WriteLine($"{file}: {secs} s, continuous FAC {cont.FacValid}/{cont.FacTotal}");
        for (var t = 0; t + 20 <= secs; t += 10)
        {
            var r = new DrmReceiver(rate); var ok = 0; r.FacDecoded += _ => ok++;
            for (var i = t * rate; i < (t + 20) * rate; i += rate / 2) r.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
            var contOk = 0; for (var s = t; s < t + 20; s++) contOk += perSec[s];
            _out.WriteLine($"  t {t,3}-{t + 20,3} s: fresh FAC valid {ok,3} of ~{r.FacTotal,3}, continuous valid {contOk,3} (mode {r.Mode})");
        }
    }

    /// <summary>What the receiver makes of every recording of a folder (DRMFADE=1): lock, FAC, audio frames.</summary>
    [Theory]
    [InlineData("bad")]
    [InlineData("more")]
    public void Survey_folder(string folder)
    {
        if (Environment.GetEnvironmentVariable("DRMFADE") != "1") return;
        var dir = DrmFrontEndTests.SamplesDir(); if (dir == null) return;
        foreach (var path in Directory.GetFiles(Path.Combine(dir, folder), "*.wav").OrderBy(p => p))
        {
            var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); var pl = new DrmAudioPipeline(rx); var logs = 0; var relocks = 0;
            rx.Log += m => { if (m.Contains("lock") || m.Contains("sync")) { logs++; if (m.Contains("re-lock")) relocks++; } };
            for (var i = 0; i < x.Length; i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
            _out.WriteLine($"{folder}/{Path.GetFileName(path)}: {x.Length / rate} s @{rate}, mode {rx.Mode}, FAC {rx.FacValid}/{rx.FacTotal}, SDC {(rx.Sdc != null ? "yes" : "no")}, audio units {pl.AudioUnits}, data packets good {pl.DataPacketsGood} bad {pl.DataPacketsBad}, lock events {logs} (re-lock {relocks}), text '{pl.Text}'");
            _out.WriteLine($"    FAC: {rx.Fac}; SNR {rx.SnrDb:0.0} dB; SDC: {rx.Sdc}");
        }
    }
}

public class DrmBouquetDiag
{
    private readonly ITestOutputHelper _out; public DrmBouquetDiag(ITestOutputHelper o) { _out = o; }

    [Fact]
    public void Aac_superframes_of_Bouquet()
    {
        if (Environment.GetEnvironmentVariable("DRMFADE") != "1") return;
        var dir = DrmFrontEndTests.SamplesDir(); if (dir == null) return; var path = Path.Combine(dir, "bad", "BouquetFlevoNL_DRM_iq.wav"); if (!File.Exists(path)) return;
        var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); DrmSdcInfo? sdc = null; rx.SdcDecoded += s => sdc = s;
        int frames = 0, split = 0, crcOk = 0, crcAll = 0; SDRCrew.Web.Services.Aac.DrmAacDecoder? dec = null; var pat = new System.Text.StringBuilder();
        rx.MscFrameDecoded += f =>
        {
            var a = sdc?.Audio.Values.FirstOrDefault(); if (a == null) return; frames++;
            var n = DrmAacSuperframe.FramesPerSuperframe(a.SampleRateHz); var lenA = sdc!.Streams[a.StreamId].lenA;
            var fr = DrmAacSuperframe.Split(f.Streams[a.StreamId], n, a.TextFlag, lenA);
            if (fr == null) { pat.Append('.'); return; }
            split++; var ok = 0; dec ??= new SDRCrew.Web.Services.Aac.DrmAacDecoder(a.SampleRateHz, a.Mode == 2, a.Sbr, a.Mode == 1); foreach (var q in fr) { crcAll++; dec.DecodeFrame(q.Data, q.Crc, out var good); if (good) { crcOk++; ok++; } }
            pat.Append(ok == fr.Count ? '#' : ok > 0 ? '+' : 'x');
        };
        for (var i = 0; i < x.Length; i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
        _out.WriteLine($"MSC frames {frames}, superframe split ok {split}, AAC frames crc ok {crcOk}/{crcAll}, FAC SNR {rx.SnrDb:0.0}; pattern {pat}");
    }
}

public class DrmChannelSweep
{
    private readonly ITestOutputHelper _out; public DrmChannelSweep(ITestOutputHelper o) { _out = o; }

    [Fact]
    public void Sweep_channel_span_on_weak_recordings()
    {
        if (Environment.GetEnvironmentVariable("DRMSWEEP") != "1") return;
        var dir = DrmFrontEndTests.SamplesDir(); if (dir == null) return;
        foreach (var span in new[] { 2, 3, 4, 6 })
        {
            DrmChannel.Span = 6; DrmMlcSm.Iterations = span; var line = $"iterations {span}:";
            foreach (var (file, secs) in new[] { ("PDRK_6140kHz_iq.wav", 70), ("BouquetFlevoNL_DRM_iq.wav", 40) })
            {
                var path = Path.Combine(dir, "bad", file); var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); var pl = new DrmAudioPipeline(rx);
                var n = Math.Min(x.Length, secs * rate); int frames = 0, hdr = 0; DrmSdcInfo? sdc = null; rx.SdcDecoded += s => sdc = s;
                rx.MscFrameDecoded += f => { var a = sdc?.Audio.Values.FirstOrDefault(); if (a == null || a.Coding != 0) return; frames++; var nn = DrmAacSuperframe.FramesPerSuperframe(a.SampleRateHz); if (DrmAacSuperframe.Split(f.Streams[a.StreamId], nn, a.TextFlag, sdc!.Streams[a.StreamId].lenA) != null) hdr++; };
                for (var i = 0; i < n; i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, n - i)));
                line += $"  {file[..4]}: FAC {rx.FacValid}/{rx.FacTotal}, data pkts {pl.DataPacketsGood}/{pl.DataPacketsGood + pl.DataPacketsBad}, aac hdr {hdr}/{frames}";
            }
            _out.WriteLine(line);
        }
        DrmChannel.Span = 4; DrmMlcSm.Iterations = 2;
    }
}
