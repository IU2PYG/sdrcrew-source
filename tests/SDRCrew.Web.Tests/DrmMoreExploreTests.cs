using System.Numerics;
using SDRCrew.Web.Services.Drm;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class DrmMoreExploreTests
{
    private readonly ITestOutputHelper _out;
    public DrmMoreExploreTests(ITestOutputHelper o) { _out = o; }

    // does the symbol clock of the 48 kHz real-IF recordings match the nominal one? prints where the guard intervals fall in successive windows
    [Theory]
    [InlineData("more/DW_ModeB_10kHz.wav")]
    [InlineData("more/RNWB_ModeC_10kHz.wav")]
    [InlineData("more/DreamWebcamApp_ModeA_10kHz.wav")]
    public void Symbol_clock_drift(string file)
    {
        var dir = DrmFrontEndTests.SamplesDir(); if (dir == null) return; var path = Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar)); if (!File.Exists(path)) return;
        var (x, rate) = DrmFrontEndTests.ReadIq(path);
        for (var t0 = 0; t0 + 4 * rate < x.Length && t0 < 48 * rate; t0 += 4 * rate)
        {
            var seg = x.Skip(t0).Take(4 * rate).ToArray(); var a = DrmFrontEnd.Acquire(seg, rate);
            var m = new DrmCellMap(a.Mode, 3, rate); var symLen = m.FftSize + m.GuardSize;
            _out.WriteLine($"{file} t={t0 / rate}s: {a.Mode} guardStart(abs mod symLen {symLen}) = {((t0 + a.GuardStart) % symLen)} frac {a.FracFreqHz:0.0} shift {a.CarrierShift} phase {a.FramePhase}");
        }
    }

    // brute force: any carrier shift / frame phase / occupancy at which a FAC block passes its CRC?
    [Theory]
    [InlineData("more/DW_ModeB_10kHz.wav")]
    [InlineData("more/RNWB_ModeC_10kHz.wav")]
    public void Find_a_valid_fac_anywhere(string file)
    {
        var dir = DrmFrontEndTests.SamplesDir(); if (dir == null) return; var path = Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar)); if (!File.Exists(path)) return;
        var (x, rate) = DrmFrontEndTests.ReadIq(path);
        var seg = x.Skip(8 * rate).Take(4 * rate).ToArray(); var a = DrmFrontEnd.Acquire(seg, rate);
        var y = DrmFrontEnd.Demodulate(DrmFrontEnd.Shift(seg, a.FracFreqHz, rate), a.GuardStart, a.Mode, rate, 60);
        var hits = new List<string>();
        for (var ds = -40; ds <= 40; ds++)
            for (var occ = 0; occ < 6; occ++)
            {
                DrmCellMap map; try { map = new DrmCellMap(a.Mode, occ, rate); } catch { continue; }
                if (map.NumCarriers + 2 > y[0].Length) continue;
                for (var s0 = 0; s0 + map.SymbolsPerFrame <= y.Length && s0 < map.SymbolsPerFrame; s0++)
                {
                    var c = DrmCells.Frame(y, map, a.CarrierShift + ds, s0, DrmCellMap.Fac, map.SymbolsPerFrame, DrmCellMap.NumFacCells);
                    if (c != null && DrmFac.TryDecode(c, out var info, out _)) hits.Add($"ds {ds} occ {occ} s0 {s0}: occupancy {info!.Occupancy}");
                }
            }
        _out.WriteLine($"{file}: acquisition {a}; valid FAC at {hits.Count} settings: {string.Join(" | ", hits.Take(12))}");
    }

    // control experiment: a recording that decodes (24 kHz IQ) turned into a real 48 kHz intermediate-frequency recording at 12 kHz, then read back the way the "more" files are
    [Theory]
    [InlineData("good/BBCWorldService3955kHz_IQ.wav", 0.0)]
    [InlineData("good/BBCWorldService3955kHz_IQ.wav", 57e-6)]
    public void Real_if_round_trip_decodes(string file, double clockError)
    {
        var dir = DrmFrontEndTests.SamplesDir(); if (dir == null) return; var path = Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar)); if (!File.Exists(path)) return;
        var (x, rate) = DrmFrontEndTests.ReadIq(path); var seconds = Math.Min(40, x.Length / rate); var n24 = seconds * rate;
        // up-sample 24 -> 48 kHz with a windowed-sinc interpolator, optionally with a sample clock error (resampling ratio 2 * (1 + e))
        var outLen = (int)(n24 * (48000.0 / rate) / (1 + clockError)); var up = new Complex[outLen]; const int half = 16;
        for (var i = 0; i < outLen; i++)
        {
            var pos = i * (1 + clockError) / (48000.0 / rate); var c = (int)Math.Floor(pos); var f = pos - c; Complex acc = 0;
            for (var k = -half + 1; k <= half; k++) { var idx = c + k; if (idx < 0 || idx >= n24) continue; var t = k - f; var w = t == 0 ? 1 : Math.Sin(Math.PI * t) / (Math.PI * t); w *= 0.5 + 0.5 * Math.Cos(Math.PI * t / half); acc += x[idx] * w; }
            up[i] = acc;
        }
        var real = new double[outLen]; for (var i = 0; i < outLen; i++) real[i] = (up[i] * Complex.FromPolarCoordinates(1, 2 * Math.PI * 12000.0 * i / 48000)).Real;
        var pk = real.Max(Math.Abs); var cx = real.Select(v => new Complex(v / pk * 12000, 0)).ToArray(); var an = DrmFrontEndTests.Analytic(cx);
        var shifted = new Complex[outLen]; for (var i = 0; i < outLen; i++) shifted[i] = up[i] * Complex.FromPolarCoordinates(1, 2 * Math.PI * 12000.0 * i / 48000);
        foreach (var (name, sig) in new[] { ("48k IQ at baseband", up), ("48k IQ shifted to 12 kHz", shifted), ("48k real IF -> Hilbert", an) })
        {
            { var seg = sig.Skip(8 * 48000).Take(4 * 48000).ToArray(); var a = DrmFrontEnd.Acquire(seg, 48000); var yy = DrmFrontEnd.Demodulate(DrmFrontEnd.Shift(seg, a.FracFreqHz, 48000), a.GuardStart, a.Mode, 48000, 60);
              var occ = DrmCells.FindOccupancy(yy, a.Mode, 48000, a.CarrierShift, a.FramePhase, out var ok); _out.WriteLine($"   {name}: acquisition {a}; occupancy {occ} valid FAC {ok}"); }
            var rx = new DrmReceiver(48000); var msc = 0; rx.MscFrameDecoded += _ => msc++;
            for (var i = 0; i < sig.Length; i += 24000) rx.Push(new ReadOnlySpan<Complex>(sig, i, Math.Min(24000, sig.Length - i)));
            _out.WriteLine($"{file} clock error {clockError * 1e6:0} ppm, {name}: FAC {rx.FacValid}/{rx.FacTotal}, MSC {msc}, locked {rx.Locked} {rx.Mode}");
        }
    }

    // what audio does each decodable recording carry?
    [Fact]
    public void Audio_of_every_good_recording()
    {
        var dir = DrmFrontEndTests.SamplesDir(); if (dir == null) return;
        foreach (var path in Directory.GetFiles(Path.Combine(dir, "good"), "*.wav").Concat(Directory.GetFiles(Path.Combine(dir, "test"), "*.wav")).OrderBy(p => p))
        {
            var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); var pl = new DrmAudioPipeline(rx); DrmSdcInfo? sdc = null; rx.SdcDecoded += s => sdc = s;
            for (var i = 0; i < Math.Min(x.Length, 30 * rate); i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
            var a = sdc?.Audio.Values.FirstOrDefault();
            var xc = a != null && a.Coding == 3 ? DrmXheaacConfig.Parse(a.Config, a.Mode == 2) : null;
            _out.WriteLine($"{Path.GetFileName(path)}: rate {rate}, mode {rx.Mode}, FAC {rx.FacValid}/{rx.FacTotal}; audio " + (a == null ? "-" : $"coding {a.Coding}, channels mode {a.Mode}, {a.SampleRateHz} Hz, SBR {a.Sbr}, text {a.TextFlag}")
                + $"; service info [{pl.ServiceDetails.Replace((char)10, (char)124)}]" + (xc == null ? "" : $"; xHE: frameLenIdx {xc.CoreSbrFrameLengthIndex}, stereo {xc.Stereo}, stereoConfigIndex {xc.StereoConfigIndex}, noiseFill {xc.NoiseFilling}, harmonicSbr {xc.HarmonicSbr}, pvc {xc.Pvc}, interTes {xc.InterTes}, freqRes {xc.BsFreqRes} fixedGainDmx {xc.BsFixedGainDmx} tempShape {xc.BsTempShapeConfig} highRate {xc.BsHighRateMode} phaseCoding {xc.BsPhaseCoding} ottPhase {xc.BsOttBandsPhase}/{xc.OttBandsPhasePresent} residualBands {xc.BsResidualBands}, pseudoLr {xc.BsPseudoLr}, ext {xc.ExtElements}"));
        }
    }

    // per MSC frame: did the audio super frame header survive, and what SNR did the last valid FAC measure?
    [Theory]
    [InlineData("good/DRM_6030.000_iq.wav")]
    [InlineData("good/BBCWorldService3955kHz_IQ.wav")]
    public void Msc_frame_quality_pattern(string file)
    {
        var dir = DrmFrontEndTests.SamplesDir(); if (dir == null) return; var path = Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar)); if (!File.Exists(path)) return;
        var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); DrmSdcInfo? sdc = null; rx.SdcDecoded += s => sdc = s; var sfp = new DrmXheaacSuperframe();
        var pat = new System.Text.StringBuilder(); var snr = new List<double>(); var okSnr = new List<double>(); var badSnr = new List<double>();
        rx.MscFrameDecoded += f =>
        {
            var a = sdc?.Audio.Values.FirstOrDefault(); if (a == null || a.Coding != 3) return; var ok = sfp.Parse(f.Streams[0], a.TextFlag) != null; if (!ok) sfp.Reset();
            pat.Append(ok ? '#' : '.'); (ok ? okSnr : badSnr).Add(rx.SnrDb);
        };
        for (var i = 0; i < x.Length; i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
        _out.WriteLine($"{file}: MSC mode {rx.Fac?.MscMode} long interleaver {rx.Fac?.LongInterleaver}; pattern {pat}");
        _out.WriteLine($"  mean FAC SNR when header ok {(okSnr.Count > 0 ? okSnr.Average() : 0):0.0} dB ({okSnr.Count}), when not {(badSnr.Count > 0 ? badSnr.Average() : 0):0.0} dB ({badSnr.Count})");
    }
}
