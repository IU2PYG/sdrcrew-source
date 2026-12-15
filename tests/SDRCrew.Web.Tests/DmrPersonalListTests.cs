using System;
using System.IO;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Meteor;
using Xunit;

namespace SDRCrew.Web.Tests;

public class DmrPersonalListTests
{
    [Fact]
    public void Parses_talkgroups_users_and_repeaters_and_skips_bad_lines()
    {
        var (tg, users, reps) = DmrUserDirectory.ParsePersonal(new[]
        {
            "# comment", "", "tg,22200,Mio gruppo, locale", "user,2221234,IU2XYZ,Mario,Bergamo",
            "repeater,222123,IR2ABC,438.8,-7.6,1,Bergamo", "tg,abc,bad", "unknown,1,x", "tg,5",
        });
        Assert.Equal("Mio gruppo, locale", tg[22200]);
        Assert.Single(users); Assert.Equal("IU2XYZ", users[0].Callsign); Assert.Equal("Bergamo", users[0].City);
        Assert.Single(reps); Assert.Equal(438.8, reps[0].FrequencyMHz, 3); Assert.Equal(-7.6, reps[0].OffsetMHz, 3); Assert.Equal(1, reps[0].ColorCode);
    }

    [Fact]
    public void Meteor_audio_writer_makes_a_valid_wav_with_the_carrier_at_1_kHz()
    {
        var path = Path.Combine(Path.GetTempPath(), "met_" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            const int rate = 6000;
            var re = new float[rate]; var im = new float[rate]; Array.Fill(re, 0.5f);       // a carrier exactly at 0 Hz
            using (var w = new MeteorAudioWriter(path, rate)) w.Write(re, im, rate);
            var b = File.ReadAllBytes(path);
            Assert.Equal(44 + rate * 2, b.Length);
            Assert.Equal(rate * 2, BitConverter.ToInt32(b, 40));
            // count zero crossings of one second: a 1 kHz tone crosses zero ~2000 times
            var cross = 0; short prev = 0;
            for (var i = 0; i < rate; i++) { var s = BitConverter.ToInt16(b, 44 + 2 * i); if (i > 0 && (s >= 0) != (prev >= 0)) cross++; prev = s; }
            Assert.InRange(cross, 1990, 2010);
        }
        finally { File.Delete(path); }
    }
}
