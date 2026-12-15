using SDRCrew.Web.Services.DigitalVoice;
using Xunit;

namespace SDRCrew.Web.Tests;

// The digital voice receivers on the Panadapter's own I/Q: a real DMR recording (48 kHz baseband) is put back on a 2.048 MS/s unsigned 8 bit stream, 150 kHz off the centre,
// the way the dongle delivers it, and the decoder must find the same call as when it is fed the baseband directly.
public class PanadapterDvTests
{
    [Fact] public void Dmr_group_call_is_decoded_from_the_wideband_stream()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "dmr_voice_term_48k.cf32");
        var raw = File.ReadAllBytes(path); var n = raw.Length / 8; var bi = new float[n]; var bq = new float[n];
        for (var k = 0; k < n; k++) { bi[k] = BitConverter.ToSingle(raw, 8 * k); bq[k] = BitConverter.ToSingle(raw, 8 * k + 4); }

        const int rate = 2_048_000; const double offset = 150_000;
        var total = (long)(n * (rate / 48000.0));
        var lines = new List<string>();
        var dec = new PanadapterDvDecoder(rate, offset, l => { lock (lines) lines.Add(l); }, _ => { });
        var rnd = new Random(5);
        const int block = 8192; var buf = new byte[block * 2];
        double peak = 0; for (var k = 0; k < n; k++) peak = Math.Max(peak, Math.Sqrt(bi[k] * bi[k] + bq[k] * bq[k]));
        var gain = 0.35 / peak; double phase = 0, step = 2 * Math.PI * offset / rate;
        for (long start = 0; start + block <= total; start += block)
        {
            for (var j = 0; j < block; j++)
            {
                var pos = (start + j) * 48000.0 / rate; var i0 = (int)pos; var f = pos - i0; if (i0 + 1 >= n) { i0 = n - 2; f = 1; }
                var si = (bi[i0] * (1 - f) + bi[i0 + 1] * f) * gain; var sq = (bq[i0] * (1 - f) + bq[i0 + 1] * f) * gain;
                var c = Math.Cos(phase); var s = Math.Sin(phase); phase += step; if (phase > 2 * Math.PI) phase -= 2 * Math.PI;
                var xi = si * c - sq * s + (rnd.NextDouble() - 0.5) * 0.01; var xq = si * s + sq * c + (rnd.NextDouble() - 0.5) * 0.01;
                buf[2 * j] = (byte)Math.Clamp(127.5 + xi * 127.5, 0, 255); buf[2 * j + 1] = (byte)Math.Clamp(127.5 + xq * 127.5, 0, 255);
            }
            dec.ProcessIq(buf, block);
        }
        Assert.True(dec.Frames > 0, "no frames decoded from the wideband stream");
        lock (lines) Assert.Contains(lines, l => l.Contains("DMR signal, colour code 12"));
    }
}
