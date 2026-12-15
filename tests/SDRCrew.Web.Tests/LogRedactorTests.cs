using SDRCrew.Web.Services;
using Xunit;

namespace SDRCrew.Web.Tests;

public class LogRedactorTests
{
    // The consent text promises that user name, PC name and receiver serial numbers are not sent; the first technical logs (2026-11-23)
    // carried all three (content root path, dongle list, SDRplay lines).
    [Fact]
    public void RemovesUserNameSerialsAndPcName()
    {
        var log = @"Content root path: C:\Users\GianLuca\AppData\Local\SDRCrew\current\" + "\n" +
                  "  #0 Nooelec, NESDR SMArt v5, SN: 17306341  utilizzabile=True\n" +
                  "  #100 SDRplay RSPduo 2405073734  utilizzabile=True\n" +
                  "23:56:34.9 [SDRplay] SDRplay RSPduo 2405073734: 433,92 MHz, LNA stato 5\n" +
                  "PC: DESKTOP-ABC123 user gianluca\n";
        var r = LogRedactor.Redact(log, "GianLuca", "DESKTOP-ABC123");
        Assert.DoesNotContain("GianLuca", r, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("17306341", r);
        Assert.DoesNotContain("2405073734", r);
        Assert.DoesNotContain("DESKTOP-ABC123", r);
        Assert.Contains(@"C:\Users\<utente>\AppData", r);
        Assert.Contains("RSPduo <n. serie>: 433,92 MHz, LNA stato 5", r);
    }

    [Fact]
    public void KeepsFrequenciesRatesAndTimes()
    {
        var line = "23:56:45.1 [SDRplay] frammento iq-raw: 1048576 byte, hardware 2 MS/s, 433,92 MHz, blocchi 1983/s, 144800000 Hz";
        Assert.Equal(line, LogRedactor.Redact(line, "x", "y"));
    }

    // 2026-12-04: on a PC whose account is called "User" the logs read C:\<utente>s and <utente>.csv
    [Fact]
    public void GenericAccountNameDoesNotMangleWords() =>
        Assert.Equal(@"C:\Users\<utente>\AppData\Local\SDRCrew\data\user.csv", LogRedactor.Redact(@"C:\Users\User\AppData\Local\SDRCrew\data\user.csv", "User", null));

    [Theory]
    [InlineData(@"C:\Users\Mario\radio", @"C:\Users\<utente>\radio")]
    [InlineData("registrato da mario_rossi e Mario.", "registrato da <utente>_rossi e <utente>.")]
    [InlineData("Marioneta e SuperMario", "Marioneta e SuperMario")]       // other words stay
    public void PersonalNameIsHiddenWhereItStandsByItself(string input, string expected) =>
        Assert.Equal(expected, LogRedactor.Redact(input, "Mario", null));
}
