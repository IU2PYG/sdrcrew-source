using System;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests;

public class DvbS2BchTests
{
    [Theory]
    [InlineData(false, 12, 192)] [InlineData(false, 10, 160)] [InlineData(false, 8, 128)] [InlineData(true, 12, 168)]
    public void Generator_degree_matches_the_standard(bool shortFrame, int t, int parity) => Assert.Equal(parity, DvbS2Bch.For(shortFrame, t).ParityBits);

    [Theory]
    [InlineData(false, 12, 16008)] [InlineData(false, 8, 57472)] [InlineData(true, 12, 3072)]
    public void Corrects_up_to_t_errors_and_gives_up_beyond(bool shortFrame, int t, int k)
    {
        var bch = DvbS2Bch.For(shortFrame, t); var rnd = new Random(5); var msg = new byte[k]; for (var i = 0; i < k; i++) msg[i] = (byte)rnd.Next(2);
        var word = msg.Concat(bch.Parity(msg)).ToArray(); var n = word.Length;
        Assert.Equal(0, bch.Correct((byte[])word.Clone(), n));
        foreach (var errs in new[] { 1, t / 2, t })
        {
            var w = (byte[])word.Clone(); foreach (var p in Enumerable.Range(0, n).OrderBy(_ => rnd.Next()).Take(errs)) w[p] ^= 1;
            Assert.Equal(errs, bch.Correct(w, n)); Assert.Equal(word, w);
        }
        var bad = (byte[])word.Clone(); foreach (var p in Enumerable.Range(0, n).OrderBy(_ => rnd.Next()).Take(t + 3)) bad[p] ^= 1;
        var copy = (byte[])bad.Clone(); var r = bch.Correct(bad, n);
        Assert.True(r == -1 || !bad.SequenceEqual(word)); if (r == -1) Assert.Equal(copy, bad);
    }

    // EN 302 307-1 V1.4.1 tables 6a (normal frame) and 6b (short frame), typed from the standard: g1..g12 as lists of exponents.
    private static readonly int[][] Table6a =
    {
        new[]{0,2,3,5,16}, new[]{0,1,4,5,6,8,16}, new[]{0,2,3,4,5,7,8,9,10,11,16}, new[]{0,2,4,6,9,11,12,14,16},
        new[]{0,1,2,3,5,8,9,10,11,12,16}, new[]{0,2,4,5,7,8,9,10,12,13,14,15,16}, new[]{0,2,5,6,8,9,10,11,13,15,16},
        new[]{0,1,2,5,6,8,9,12,13,14,16}, new[]{0,5,7,9,10,11,16}, new[]{0,1,2,5,7,8,10,12,13,14,16},
        new[]{0,2,3,5,9,11,12,13,16}, new[]{0,1,5,6,7,9,11,12,16},
    };
    private static readonly int[][] Table6b =
    {
        new[]{0,1,3,5,14}, new[]{0,6,8,11,14}, new[]{0,1,2,6,9,10,14}, new[]{0,4,7,8,10,12,14},
        new[]{0,2,4,6,8,9,11,13,14}, new[]{0,3,7,8,9,13,14}, new[]{0,2,5,6,7,10,11,13,14},
        new[]{0,5,8,9,10,11,14}, new[]{0,1,2,3,9,10,14}, new[]{0,3,6,9,11,12,14},
        new[]{0,4,11,12,14}, new[]{0,1,2,3,5,6,7,8,10,13,14},
    };

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void Generator_is_the_product_of_the_standards_polynomials(bool shortFrame)
    {
        var table = shortFrame ? Table6b : Table6a;
        for (var t = 1; t <= 12; t++)
        {
            var prod = new byte[] { 1 };
            for (var i = 0; i < t; i++)
            {
                var g = new byte[table[i].Max() + 1]; foreach (var e in table[i]) g[e] = 1;
                var next = new byte[prod.Length + g.Length - 1];
                for (var a = 0; a < prod.Length; a++) if (prod[a] != 0) for (var b = 0; b < g.Length; b++) next[a + b] ^= g[b];
                prod = next;
            }
            Assert.Equal(prod, DvbS2Bch.For(shortFrame, t).Generator.ToArray());
        }
    }
}
