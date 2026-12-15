using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

public class NxdnFalseLockTests
{
    // Two sync words the right distance apart with nothing real behind them (as happens now and then inside a DMR or System Fusion signal) must not count as NXDN nor produce sound.
    [Fact]
    public void Sync_words_alone_are_not_NXDN()
    {
        var rnd = new Random(3);
        var dibits = new int[192 * 8];
        for (var i = 0; i < dibits.Length; i++) dibits[i] = rnd.Next(4);
        for (var f = 0; f < 2; f++) for (var j = 0; j < 10; j++) dibits[192 * f + j] = (0xCDF59 >> (18 - 2 * j)) & 3;
        var levels = dibits.Select(d => Enumerable.Range(0, 4).Select(k => new[] { -3f, -1f, 1f, 3f }[k]).First(l => FourFskDemodulator.Dibit(l) == d)).ToList();
        var rx = new NxdnReceiver(); var voice = 0; rx.VoiceReceived += _ => voice++;
        rx.Process(levels);
        Assert.Equal(0, rx.Frames);
        Assert.Equal(0, voice);
    }
}
