using System.Numerics;
using SDRCrew.Web.Services.Drm;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

/// <summary>
/// Recordings that are not centred on the carrier grid (real intermediate-frequency files at 12 kHz, a dongle tuned a few carriers off) have a radio-frequency phase that advances from
/// symbol to symbol by 2 pi shift Tg / Tu. Before <see cref="DrmFrontEnd.Derotate"/> existed those files never decoded (DW mode B: half a turn per symbol, RNWB mode C: 131 degrees).
/// </summary>
public class DrmPilotConsistencyTests
{
    private readonly ITestOutputHelper _out;
    public DrmPilotConsistencyTests(ITestOutputHelper o) { _out = o; }

    /// <summary>Phase advance per symbol of the frequency pilots, in degrees, before and after the derotation.</summary>
    [Theory]
    [InlineData("good/BBCWorldService3955kHz_IQ.wav", 5.0, 5.0)]
    [InlineData("more/DW_ModeB_10kHz.wav", 150.0, 8.0)]
    [InlineData("more/RNWB_ModeC_10kHz.wav", 100.0, 8.0)]
    public void Frequency_pilots_stop_rotating_after_derotation(string file, double rawAtLeast, double derotatedAtMost)
    {
        var dir = DrmFrontEndTests.SamplesDir(); if (dir == null) return; var path = Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar)); if (!File.Exists(path)) return;
        var (x, rate) = DrmFrontEndTests.ReadIq(path); var seg = x.Skip(8 * rate).Take(4 * rate).ToArray(); var a = DrmFrontEnd.Acquire(seg, rate);
        var y = DrmFrontEnd.Demodulate(DrmFrontEnd.Shift(seg, a.FracFreqHz, rate), a.GuardStart, a.Mode, rate, 60); var n = y[0].Length;
        var fp = a.Mode == DrmMode.B ? DrmTables.TableFreqPilRobModB : a.Mode == DrmMode.C ? DrmTables.TableFreqPilRobModC : DrmTables.TableFreqPilRobModA;
        double Advance() { Complex acc = 0; foreach (var p in fp) { var b = ((p[0] + a.CarrierShift) % n + n) % n; for (var s = 1; s < y.Length; s++) acc += y[s][b] * Complex.Conjugate(y[s - 1][b]); } return Math.Abs(acc.Phase * 180 / Math.PI); }
        var raw = Advance(); DrmFrontEnd.Derotate(y, a.Mode, rate, a.CarrierShift); var fixedAdv = Advance();
        _out.WriteLine($"{file}: shift {a.CarrierShift}, pilot phase advance per symbol {raw:0.0} deg raw, {fixedAdv:0.0} deg derotated");
        if (rawAtLeast > 20) Assert.True(raw >= rawAtLeast * 0.8, "the recording was expected to rotate");
        Assert.True(fixedAdv <= derotatedAtMost, $"still rotating by {fixedAdv:0.0} deg per symbol");
    }

    /// <summary>The receiver locks on the 48 kHz real-IF recordings, each with nearly every FAC valid; the mirrored one is conjugated by the receiver.</summary>
    [Theory]
    [InlineData("more/DW_ModeB_10kHz.wav", DrmMode.B, false)]
    [InlineData("more/ProjectQoSAM_ModeC_10kHz.wav", DrmMode.C, false)]
    [InlineData("more/RNWB_ModeC_10kHz.wav", DrmMode.C, false)]
    [InlineData("more/R_Nigeria_Mode_C_10kHz_flipped_spectrum.wav", DrmMode.C, true)]
    public void Real_if_recordings_lock(string file, DrmMode mode, bool inverted)
    {
        var dir = DrmFrontEndTests.SamplesDir(); if (dir == null) return; var path = Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar)); if (!File.Exists(path)) return;
        var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); var pl = new DrmAudioPipeline(rx);
        for (var i = 0; i < x.Length; i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
        _out.WriteLine($"{file}: FAC {rx.FacValid}/{rx.FacTotal}, mode {rx.Mode}, inverted {rx.SpectrumInverted}, SNR {rx.SnrDb:0} dB, label '{pl.ServiceLabel}', {pl.AudioUnits} audio units, {pl.DecodeErrors} errors");
        Assert.True(rx.Locked); Assert.Equal(mode, rx.Mode); Assert.Equal(inverted, rx.SpectrumInverted);
        Assert.True(rx.FacValid >= 0.9 * rx.FacTotal && rx.FacTotal > 60, $"FAC {rx.FacValid}/{rx.FacTotal}");
        Assert.True(pl.AudioUnits > 300 && pl.ServiceLabel.Length > 0);
    }
}
