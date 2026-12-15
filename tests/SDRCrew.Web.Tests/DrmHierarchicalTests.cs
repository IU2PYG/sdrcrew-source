using System;
using System.Linq;
using System.Numerics;
using SDRCrew.Web.Services.Drm;
using Xunit;

namespace SDRCrew.Web.Tests;

public class DrmHierarchicalTests
{
    private static byte[] Bits(Random r, int n) { var b = new byte[n]; for (var i = 0; i < n; i++) b[i] = (byte)r.Next(2); return b; }

    private static Complex[] Noise(Complex[] z, double snrDb, Random r)
    {
        var sigma = Math.Sqrt(Math.Pow(10, -snrDb / 10) / 2); var o = new Complex[z.Length];
        double G() { var u1 = 1 - r.NextDouble(); var u2 = r.NextDouble(); return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2); }
        for (var i = 0; i < z.Length; i++) o[i] = z[i] + new Complex(sigma * G(), sigma * G()); return o;
    }

    [Theory]
    [InlineData(false, 1500, 400, 1, 2, 0)]
    [InlineData(false, 2200, 250, 0, 3, 2)]
    [InlineData(true, 1500, 400, 1, 2, 0)]
    [InlineData(true, 2200, 650, 2, 3, 1)]
    public void Layout_has_consistent_sizes(bool mix, int cells, int bytesA, int pa, int pb, int ph)
    {
        var l = DrmMlcHm.Make(mix, cells, bytesA, pa, pb, ph)!; Assert.NotNull(l);
        Assert.Equal(cells, l.N0 + l.N1);
        for (var p = 0; p < l.Streams; p++)
        {
            var coded = DrmCoding.Encode(new byte[l.M[p, 0] + l.M[p, 1]], l.Steps[p]).Length;
            Assert.Equal(l.CodedLength, coded);                                           // every stream fills exactly one coded bit per axis sample
        }
        Assert.True(l.HierBits > 0 && l.BitsA > 0 && l.BitsB > 0);
    }

    [Theory]
    [InlineData(false, 1500, 400, 1, 2, 0)]
    [InlineData(false, 2200, 250, 0, 3, 2)]
    [InlineData(true, 1500, 400, 1, 2, 0)]
    [InlineData(true, 2200, 650, 2, 3, 1)]
    public void Noise_free_roundtrip(bool mix, int cells, int bytesA, int pa, int pb, int ph)
    {
        var l = DrmMlcHm.Make(mix, cells, bytesA, pa, pb, ph)!; var r = new Random(7);
        var spp = Bits(r, l.BitsA + l.BitsB); var v = Bits(r, l.HierBits);
        var z = DrmMlcHm.Encode(spp, v, l); var w = Enumerable.Repeat(1.0, z.Length).ToArray();
        var (s2, v2) = DrmMlcHm.Decode(z, w, l);
        Assert.Equal(spp, s2); Assert.Equal(v, v2);
    }

    [Theory]
    [InlineData(false, 28.0)]
    [InlineData(true, 28.0)]
    public void Roundtrip_with_noise(bool mix, double snr)
    {
        var l = DrmMlcHm.Make(mix, 1800, 500, 1, 2, 0)!; var r = new Random(11); var ok = 0; var vspOk = 0;
        for (var t = 0; t < 4; t++)
        {
            var spp = Bits(r, l.BitsA + l.BitsB); var v = Bits(r, l.HierBits);
            var z = Noise(DrmMlcHm.Encode(spp, v, l), snr, r); var w = Enumerable.Repeat(1.0, z.Length).ToArray();
            var (s2, v2) = DrmMlcHm.Decode(z, w, l); if (s2.SequenceEqual(spp)) ok++; if (v2.SequenceEqual(v)) vspOk++;
        }
        Assert.Equal(4, vspOk); Assert.Equal(4, ok);
    }

    [Fact]
    public void Very_strongly_protected_part_survives_noise_the_standard_part_does_not()
    {
        var l = DrmMlcHm.Make(false, 1800, 500, 3, 3, 0)!; var r = new Random(3); var vOk = 0; var sOk = 0;
        for (var t = 0; t < 6; t++)
        {
            var spp = Bits(r, l.BitsA + l.BitsB); var v = Bits(r, l.HierBits);
            var z = Noise(DrmMlcHm.Encode(spp, v, l), 13.0, r); var w = Enumerable.Repeat(1.0, z.Length).ToArray();
            var (s2, v2) = DrmMlcHm.Decode(z, w, l); if (v2.SequenceEqual(v)) vOk++; if (s2.SequenceEqual(spp)) sOk++;
        }
        Assert.True(vOk > sOk, $"vspp {vOk}, spp {sOk}");
        Assert.True(vOk >= 5);
    }

    [Fact]
    public void Sdc_multiplex_description_with_hierarchical_stream_zero()
    {
        // AFS 5, entity type 0: protection A 1, B 2, stream 0 = hierarchical (protection 3, 77 bytes), stream 1 = 100 + 50 bytes
        var bits = new System.Collections.Generic.List<byte>();
        void Put(int v, int n) { for (var i = n - 1; i >= 0; i--) bits.Add((byte)(v >> i & 1)); }
        Put(5, 4); Put(6, 7); Put(0, 1); Put(0, 4); Put(1, 2); Put(2, 2); Put(3, 2); Put(0, 10); Put(77, 12); Put(100, 12); Put(50, 12);
        var buf = new byte[4].Concat(bits).ToArray(); var crc = DrmCoding.Crc(buf, buf.Length, 16); Put((int)crc, 16);
        Assert.Equal(84, bits.Count);
        Assert.True(DrmSdc.Check(bits.ToArray(), out var info, hierarchical: true));
        Assert.True(info!.Hierarchical); Assert.Equal(3, info.HierProtection); Assert.Equal(77, info.HierBytes);
        Assert.Equal(1, info.ProtectionA); Assert.Equal(2, info.ProtectionB);
        Assert.Equal(new[] { (0, 0), (100, 50) }, info.Streams.ToArray());
        Assert.True(DrmSdc.Check(bits.ToArray(), out var plain)); Assert.Equal(2, plain!.Streams.Count); Assert.Equal((3072, 77), plain.Streams[0]);   // without the flag the same bits read as ordinary streams
    }
}
