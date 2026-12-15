using System;
using System.Collections.Generic;
using System.Linq;
using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

public class EdacsNativeTests
{
    private static void Bits(List<float> levels, ulong value, int count) { for (var i = count - 1; i >= 0; i--) levels.Add(((value >> i) & 1) != 0 ? 1f : -1f); }

    private static void Frame(List<float> levels, int first, int second)
    {
        foreach (var c in "313131313131313131313111333133133131313131313131") levels.Add(c == '1' ? 1f : -1f);
        foreach (var message in new[] { first, second })
        {
            var word = EdacsReceiver.Encode(message);
            Bits(levels, word, 40); Bits(levels, ~word & 0xFFFFFFFFFFUL, 40); Bits(levels, word, 40);
        }
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Reads_the_control_channel_in_either_polarity(bool inverted)
    {
        var site = (7 << 25) | (7 << 22) | (0x08 << 17) | (5 << 12) | 9;              // site 9, control channel 5
        var call = (0 << 25) | (3 << 12) | 765 | ((8103 >> 7) << 18);                // analog group call 765 on channel 3
        var levels = new List<float>();
        for (var i = 0; i < 100; i++) levels.Add(i % 3 == 0 ? 1f : -1f);
        Frame(levels, site, site); Frame(levels, call, (8103 & 0x7F) << 17); Frame(levels, site, site);
        if (inverted) levels = levels.Select(l => -l).ToList();

        var rx = new EdacsReceiver(); var messages = new List<string>(); rx.MessageReceived += messages.Add;
        rx.Process(levels);
        Assert.Equal(3, rx.Frames);
        Assert.Equal(new[] { "site 9, control channel 5", "analog group call 765 from 8103 on channel 3" }, messages);
    }

    [Fact]
    public void ProVoice_plays_only_from_the_second_frame_in_step()
    {
        var random = new Random(3); var levels = new List<float>();
        for (var frame = 0; frame < 3; frame++)
        {
            foreach (var c in "13131333111311311133113311331133") levels.Add(c == '1' ? 1f : -1f);
            for (var i = 0; i < 736; i++) levels.Add(random.Next(2) == 0 ? 1f : -1f);
        }
        var rx = new EdacsReceiver(); var audio = 0; rx.VoiceReceived += pcm => { Assert.Equal(160, pcm.Length); audio++; };
        rx.Process(levels);
        Assert.Equal(2, rx.VoiceFrames);
        Assert.Equal(8, audio);
    }

    [Fact]
    public void Says_nothing_on_noise()
    {
        var random = new Random(11); var rx = new EdacsReceiver(); var events = 0;
        rx.MessageReceived += _ => events++; rx.VoiceReceived += _ => events++;
        rx.Process(Enumerable.Range(0, 2_000_000).Select(_ => random.Next(2) == 0 ? 1f : -1f).ToList());
        Assert.Equal(0, events);
    }
}
