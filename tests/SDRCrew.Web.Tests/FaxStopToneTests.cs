using SDRCrew.Web.Services.Modes;
using Xunit;

namespace SDRCrew.Web.Tests;

public class FaxStopToneTests
{
    private const int Fs = ModeCatalog.InputRate;

    // audio: a tone / FM-modulated line content, appended to a buffer
    private static void Tone(List<short> o, double hz, double sec, double amp = 8000)
    {
        var n = (int)(sec * Fs); for (var i = 0; i < n; i++) o.Add((short)(amp * Math.Sin(2 * Math.PI * hz * (o.Count) / Fs)));
    }
    private static void Fm(List<short> o, Func<double, double> hzAt, double sec, ref double ph)
    {
        var n = (int)(sec * Fs);
        for (var i = 0; i < n; i++) { ph += 2 * Math.PI * hzAt((double)i / n) / Fs; o.Add((short)(8000 * Math.Sin(ph))); }
    }

    [Fact]
    public void StopToneEndsPictureAndNothingNewStartsFromTheWhistle()
    {
        var a = new List<short>(); double ph = 0;
        Tone(a, 300, 3.5);                                         // start tone (IOC 576)
        for (var l = 0; l < 8; l++) { Fm(a, _ => 1500, 0.5 * 0.95, ref ph); Fm(a, _ => 2300, 0.5 * 0.05, ref ph); }   // phasing: white pulse per line
        for (var l = 0; l < 60; l++) Fm(a, t => 1500 + 800 * t, 0.5, ref ph);          // picture: a grey ramp per line
        var picEnd = a.Count;
        Tone(a, 450, 6);                                           // stop tone
        for (var i = 0; i < Fs * 40; i++) a.Add((short)(Math.Sin(i * 0.37) * 300 + Math.Sin(i * 0.011) * 200));   // quiet afterwards

        var d = new FaxDecoder(false);
        var started = 0; var ended = 0; var lines = 0; int linesAtEnd = 0;
        d.ImageStarted += _ => started++;
        d.LineDecoded += _ => lines++;
        d.ImageEnded += () => { ended++; linesAtEnd = lines; };
        d.Feed(a.ToArray());
        Assert.Equal(1, started);
        Assert.Equal(1, ended);
        Assert.True(linesAtEnd >= 45, "lines " + linesAtEnd);
        Assert.Equal(lines, linesAtEnd);                           // no more lines after the stop tone
    }
}
