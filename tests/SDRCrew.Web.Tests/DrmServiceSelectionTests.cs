using System;
using System.IO;
using System.Linq;
using System.Numerics;
using SDRCrew.Web.Services.Drm;
using Xunit;
using Xunit.Abstractions;

namespace SDRCrew.Web.Tests;

public class DrmServiceSelectionTests
{
    private readonly ITestOutputHelper _out; public DrmServiceSelectionTests(ITestOutputHelper o) { _out = o; }

    private static DrmSdcInfo TwoServices()
    {
        var s = new DrmSdcInfo();
        s.Audio[0] = new DrmAudioInfo { ShortId = 0, StreamId = 0, Coding = 3, Mode = 0, SampleRateHz = 24000 };
        s.Audio[2] = new DrmAudioInfo { ShortId = 2, StreamId = 1, Coding = 0, Sbr = true, Mode = 2, SampleRateHz = 24000 };
        s.Labels[0] = "Uno"; s.Labels[2] = "Tre"; s.LanguageCountry[2] = "deu/DE";
        return s;
    }

    [Fact]
    public void Selection_picks_the_service_falls_back_and_labels_follow()
    {
        var rx = new DrmReceiver(12000); var p = new DrmAudioPipeline(rx); p.SetSdcForTest(TwoServices());
        Assert.Equal(new[] { 0, 2 }, p.Services.Select(x => x.ShortId).ToArray());
        Assert.Equal(0, p.ActiveService!.ShortId); Assert.Equal("Uno", p.ServiceLabel);
        p.SelectedService = 2;
        Assert.Equal(2, p.ActiveService!.ShortId); Assert.Equal("Tre", p.ServiceLabel);
        Assert.Equal("AAC+SBR", p.Services[1].Codec); Assert.Equal("Tre", p.Services[1].Label);
        p.SelectedService = 3;                                   // not in the multiplex: the first one plays
        Assert.Equal(0, p.ActiveService!.ShortId);
    }

    [Fact]
    public void Active_announcement_in_the_same_multiplex_takes_over_the_audio()
    {
        var rx = new DrmReceiver(12000); var p = new DrmAudioPipeline(rx); var sdc = TwoServices(); p.SetSdcForTest(sdc);
        sdc.AddAnnouncement(new DrmAnnouncement(0b0001, false, 2, 0b00001, 0));          // service 0 has travel news on service 2, not active
        Assert.Equal(0, p.ActiveService!.ShortId);
        sdc.AddAnnouncement(new DrmAnnouncement(0b0001, false, 2, 0b00001, 0b00001));    // now active
        Assert.Equal(2, p.ActiveService!.ShortId);
        p.AnnouncementSwitching = false; Assert.Equal(0, p.ActiveService!.ShortId);
        p.AnnouncementSwitching = true; sdc.AddAnnouncement(new DrmAnnouncement(0b0001, true, 2, 0b00001, 0b00001));   // carried elsewhere: never followed
        Assert.Equal(2, p.ActiveService!.ShortId);                                       // the old in-multiplex entry is still there; remove the check by a fresh sdc
        var sdc2 = TwoServices(); p.SetSdcForTest(sdc2); sdc2.AddAnnouncement(new DrmAnnouncement(0b0001, true, 2, 0b00001, 0b00001));
        Assert.Equal(0, p.ActiveService!.ShortId);
    }

    [Fact]
    public void Real_recording_names_the_audio_service_not_the_data_service()
    {
        var dir = DrmFrontEndTests.SamplesDir(); if (dir == null) return; var path = Path.Combine(dir, "good", "FMGold_DRM_iq.wav"); if (!File.Exists(path)) return;
        var (x, rate) = DrmFrontEndTests.ReadIq(path); var rx = new DrmReceiver(rate); var p = new DrmAudioPipeline(rx);
        for (var i = 0; i < Math.Min(x.Length, 20 * rate); i += rate / 2) rx.Push(new ReadOnlySpan<Complex>(x, i, Math.Min(rate / 2, x.Length - i)));
        _out.WriteLine($"services: {string.Join("; ", p.Services)}; label '{p.ServiceLabel}'");
        Assert.Single(p.Services); Assert.Equal("FM Gold", p.ServiceLabel);
    }
}
