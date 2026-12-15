using SDRCrew.Web.Services;
using Xunit;

namespace SDRCrew.Web.Tests;

public class HubLevelMeterTests
{
    // The RSP server hands the meter blocks of ~1000 samples (fewer once resampled). The meter used to wait for one block of 1024 samples and so
    // never produced a reading: a tab on an RSPduo showed "— MHz" and a signal level of zero (tester's report, 2026-11-22).
    [Theory] [InlineData(1000)] [InlineData(525)] [InlineData(300)] [InlineData(4096)]
    public void SmallBlocks_StillGiveAReading(int samplesPerBlock)
    {
        var m = new HubLevelMeter { CenterHz = 136_850_000, SampleRate = 1_050_000 };
        var block = new byte[2 * samplesPerBlock];
        for (var k = 0; k < 40; k++)
        {
            for (var i = 0; i < samplesPerBlock; i++)
            {
                var n = k * samplesPerBlock + i; var ph = 2 * Math.PI * 100_000.0 / 1_050_000 * n;          // a tone 100 kHz off the centre
                block[2 * i] = (byte)(127.5 + 60 * Math.Cos(ph)); block[2 * i + 1] = (byte)(127.5 + 60 * Math.Sin(ph));
            }
            m.Feed(block, block.Length);
            if (m.Reading != null) break;
        }
        Assert.NotNull(m.Reading);
        Assert.Equal(136_850_000, m.Reading!.CenterHz);
        Assert.True(m.Reading.TotalDbfs > -20, "level " + m.Reading.TotalDbfs);
    }

    // Alpha diagnostics for every receiver: with collection on and a label, the first block announces the stream and, after the delay, one snippet
    // of what the modules receive is handed over; with collection off (normal releases, or no consent) nothing happens.
    [Fact]
    public void Diagnostics_AnnounceStreamAndGiveOneSnippet_OnlyWhenCollecting()
    {
        var oldDelay = HubDiag.SnippetDelaySeconds; var oldCollect = HubDiag.Collect;
        var started = new List<string>(); var snippets = new List<(string Kind, int Bytes)>();
        Action<string> onStart = l => started.Add(l);
        Action<string, string, byte[]> onSnip = (k, h, d) => snippets.Add((k, d.Length));
        HubDiag.StreamStarted += onStart; HubDiag.SnippetReady += onSnip;
        try
        {
            HubDiag.SnippetDelaySeconds = 0;
            var block = new byte[2 * 4096];
            Array.Fill(block, (byte)128);

            HubDiag.Collect = false;
            var off = new HubLevelMeter { DiagLabel = "RTL-SDR #0" };
            for (var i = 0; i < 200; i++) off.Feed(block, block.Length);
            Assert.Empty(started); Assert.Empty(snippets);

            HubDiag.Collect = true;
            var on = new HubLevelMeter { DiagLabel = "RTL-SDR #0", CenterHz = 433_920_000, SampleRate = 250_000 };
            for (var i = 0; i < 200; i++) on.Feed(block, block.Length);
            Assert.Equal(new[] { "RTL-SDR #0" }, started);
            Assert.Single(snippets);
            Assert.Equal(("iq-out", 500_000), snippets[0]);

            // a server that takes its own snippets (SDRplay) gets only the announcement from the meter
            snippets.Clear();
            var own = new HubLevelMeter { DiagLabel = "RSP", OwnDiagSnippets = true };
            for (var i = 0; i < 200; i++) own.Feed(block, block.Length);
            Assert.Empty(snippets);
        }
        finally { HubDiag.StreamStarted -= onStart; HubDiag.SnippetReady -= onSnip; HubDiag.SnippetDelaySeconds = oldDelay; HubDiag.Collect = oldCollect; }
    }
}
