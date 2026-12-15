using SDRCrew.Web.Services.DigitalVoice;
using SDRCrew.Web.Services.Dsp;
using Xunit;

namespace SDRCrew.Web.Tests;

public class CarrierCenteringTests
{
    private const int InputRate = 576_000;        // 12 x 48 kHz

    // a 4-level FSK carrier (DMR deviation) at offsetHz from the tuned frequency, with noise, as the unsigned 8 bit I/Q of a dongle
    private static byte[] Signal(double offsetHz, double seconds, double noise, bool carrier = true)
    {
        var rnd = new Random(5); var n = (int)(InputRate * seconds); var b = new byte[n * 2];
        double phase = 0, dev = 0;
        double Gauss() => Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())) * Math.Cos(2 * Math.PI * rnd.NextDouble());
        for (var k = 0; k < n; k++)
        {
            if (k % (InputRate / 4800) == 0) dev = new[] { -1944.0, -648, 648, 1944 }[rnd.Next(4)];
            phase += 2 * Math.PI * (offsetHz + dev) / InputRate;
            var a = carrier ? 0.4 : 0;
            b[2 * k] = (byte)Math.Clamp(127.5 + 127.5 * (a * Math.Cos(phase) + noise * Gauss()), 0, 255);
            b[2 * k + 1] = (byte)Math.Clamp(127.5 + 127.5 * (a * Math.Sin(phase) + noise * Gauss()), 0, 255);
        }
        return b;
    }

    private static double Run(byte[] iq, CarrierCentering centring)
    {
        var down = new ChannelDownconverter(InputRate, 0, boxcar: 6, firDecimation: 2, cutoffHz: 7_500, taps: 63);
        const int block = 24_000; var part = new byte[block * 2]; var re = new float[block / 12 + 4]; var im = new float[re.Length];
        for (var at = 0; at + block * 2 <= iq.Length; at += block * 2)
        {
            Array.Copy(iq, at, part, 0, part.Length);
            var n = down.Process(part, block, re, im);
            if (centring.Process(re.AsSpan(0, n), im.AsSpan(0, n))) down.SetOffsetHz(centring.CorrectionHz);
        }
        return centring.CorrectionHz;
    }

    [Theory]
    [InlineData(3000)]
    [InlineData(-3000)]
    [InlineData(800)]
    [InlineData(0)]
    public void Finds_the_carrier_and_keeps_it(double offsetHz)
    {
        var centring = new CarrierCentering();
        Assert.InRange(Run(Signal(offsetHz, 1.0, 0.03), centring), offsetHz - 200, offsetHz + 200);
        // a silent channel (noise only) afterwards does not move what was found
        var found = centring.CorrectionHz;
        Assert.InRange(Run(Signal(0, 2.0, 0.1, carrier: false), centring), found - 100, found + 100);
    }

    [Fact]
    public void Noise_alone_does_not_move_the_tuning()
        => Assert.InRange(Run(Signal(0, 5.0, 0.2, carrier: false), new CarrierCentering()), -100, 100);
}
