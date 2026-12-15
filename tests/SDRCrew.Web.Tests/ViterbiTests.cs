using System;
using SDRCrew.Web.Services.Satellite;
using Xunit;

public class ViterbiTests
{
    // the decoder against a plain textbook one: same bits out, also on pure noise and with erasures (punctured codes), where ties and weak paths matter
    private static byte[] Plain(float[] soft)
    {
        static int Par(int x) => System.Numerics.BitOperations.PopCount((uint)x) & 1;
        var n = soft.Length / 2; var pm = new float[64]; var nw = new float[64]; var dec = new byte[n, 64];
        for (var t = 0; t < n; t++)
        {
            Array.Fill(nw, float.MaxValue);
            for (var st = 0; st < 64; st++)
                for (var u = 0; u < 2; u++)
                {
                    var reg = ((st << 1) | u) & 0x7F; var ns = reg & 0x3F;
                    var cost = pm[st] + (Par(reg & 0x6D) == 1 ? -soft[2 * t] : soft[2 * t]) + ((Par(reg & 0x4F) ^ 1) == 1 ? -soft[2 * t + 1] : soft[2 * t + 1]);
                    if (cost < nw[ns]) { nw[ns] = cost; dec[t, ns] = (byte)(st >> 5 & 1); }
                }
            (pm, nw) = (nw, pm);
            var mn = float.MaxValue; for (var i = 0; i < 64; i++) if (pm[i] < mn) mn = pm[i];
            for (var i = 0; i < 64; i++) pm[i] -= mn;
        }
        var state = 0; for (var i = 1; i < 64; i++) if (pm[i] < pm[state]) state = i;
        var bits = new byte[n];
        for (var t = n - 1; t >= 0; t--) { bits[t] = (byte)(state & 1); state = (state >> 1) | (dec[t, state] << 5); }
        return bits;
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void Fast_Viterbi_gives_the_same_bits_as_a_plain_one(int seed, bool erasures)
    {
        var rnd = new Random(seed); var soft = new float[20000];
        for (var i = 0; i < soft.Length; i++) soft[i] = erasures && rnd.Next(3) == 0 ? 0 : seed == 3 ? (rnd.Next(2) * 2 - 1) : (float)(rnd.NextDouble() * 2 - 1);
        Assert.Equal(Plain(soft), Ccsds.Conv.Decode(soft));
    }
}
