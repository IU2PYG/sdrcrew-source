using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests;

public class MeteorMsuMapTests
{
    [Fact]
    public void LineTimes_FollowALostStretch_AndIgnoreClockGlitches()
    {
        const double fps = 665_400.0 / (1024 * 8);
        var lines = new List<MeteorHrpt.Line>();
        for (var i = 0; i < 600; i++)
        {
            var frame = i * 13;
            var clock = 15 * 3600 + frame / fps + (i >= 300 ? 21 : 0);          // 21 s of frames lost before line 300
            var s = (int)clock;
            var hour = i == 100 ? 31 : s / 3600;                                // a glitch in the instrument clock
            lines.Add(new MeteorHrpt.Line(hour, s / 60 % 60, s % 60, clock - s, 4, System.Array.Empty<ushort[]>(), frame));
        }
        var times = MeteorMsuMap.Times(lines, new System.DateTime(2024, 8, 5));
        Assert.Equal(12 * 3600, times[0].TimeOfDay.TotalSeconds, 1);            // Moscow to UTC
        Assert.Equal(12 * 3600 + 100 * 13 / fps, times[100].TimeOfDay.TotalSeconds, 1);
        Assert.Equal(21 + 13 / fps, (times[300] - times[299]).TotalSeconds, 1);
    }
}

public class MeteorLrptCaduTests
{
    [Fact]
    public void FramesWithoutPictures_AreNotTakenForLrpt()
    {
        var path = System.IO.Path.GetTempFileName();
        try
        {
            var data = new byte[1024 * 200]; new System.Random(1).NextBytes(data);
            for (var i = 0; i < data.Length; i += 1024) { data[i] = 0x1A; data[i + 1] = 0xCF; data[i + 2] = 0xFC; data[i + 3] = 0x1D; }
            System.IO.File.WriteAllBytes(path, data);
            Assert.False(LrptNative.LooksLikeLrptCadu(path));
        }
        finally { System.IO.File.Delete(path); }
    }
}

public class MeteorMsuCalibrationTests
{
    [Fact]
    public void APixelReadingLikeABlackBody_HasItsTemperature()
    {
        // channel 5 (index 4): cold body 100 counts at -8 C, hot body 600 counts at 43 C
        var head = new byte[50]; head[13] = 0x0F;
        head[14 + 9] = head[14 + 10] = 16;                                  // -16 * 0.5 + 273.15 = 265.15 K
        head[14 + 12] = head[14 + 13] = unchecked((byte)-86);               // 316.15 K
        var words = new int[12]; words[8] = 100; words[9] = 600;
        for (var group = 0; group < 3; group++)
        {
            ulong w = 0; for (var k = 0; k < 4; k++) w = w << 10 | (ulong)words[group * 4 + k];
            for (var k = 0; k < 5; k++) head[35 + group * 5 + k] = (byte)(w >> (32 - 8 * k));
        }
        var lines = new List<MeteorHrpt.Line>();
        for (var i = 0; i < 20; i++)
        {
            var channels = new ushort[6][]; for (var c = 0; c < 6; c++) channels[c] = new ushort[MeteorHrpt.Pixels];
            channels[4][0] = 100; channels[4][1] = 600;
            lines.Add(new MeteorHrpt.Line(0, 0, 0, 0, 4, channels, i, head));
        }
        var t = MeteorMsuCalibration.Temperatures(lines, 4)!;
        Assert.Equal(265.15, t[0], 2);
        Assert.Equal(316.15, t[1], 2);
        Assert.True(float.IsNaN(t[2]));
    }
}
