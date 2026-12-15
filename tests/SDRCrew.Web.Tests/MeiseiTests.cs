using SDRCrew.Web.Services.Sonde.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native Meisei (iMS-100 / RS-11G). No real recording of these sondes was found, so the signal here is made by a transmitter model built from the published description
// of the frame; the 24 data words are the real example frames of the description by rs1729 (the iMS-100 ones satisfy the checksum of the GPS words).
public class MeiseiTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public MeiseiTests(Xunit.Abstractions.ITestOutputHelper o) { _out = o; }

    private static ushort[] W(string even, string odd)
    {
        var s = (even + odd).Replace(" ", ""); var w = new ushort[24];
        for (var i = 0; i < 24; i++) w[i] = Convert.ToUInt16(s.Substring(4 * i, 4), 16);
        return w;
    }

    // iMS-100 (variant 2), a GPS frame (even counter) and the following one (odd counter)
    private static readonly ushort[] ImsEven = W("3E22 8023 DBF5 3FA7 0000 3C74 6284 30C1 0000 0000 ABE0 0B3B", "2390 031E ECCC 00E6 56E4 2327 562B 2436 C4C0 1CDB 0F18 B09A");
    private static readonly ushort[] ImsOdd = W("3E23 516A F62B 3FC7 0000 3C73 90D1 31C1 0000 0000 AB09 0000", "0000 0000 0000 0324 2322 2422 2020 1421 1B13 2200 0000 67C4");
    // RS-11G (variant 1): the frame with the time (odd counter), then the one with the position and the date (even counter)
    private static readonly ushort[] RsOdd = W("1C67 008C 73D7 1682 0000 4F0F 764B 31A2 FFFF 0000 1027 0B14", "0000 0000 0000 0000 0000 0000 0000 0000 0000 0000 0000 1D59");
    private static readonly ushort[] RsEven = W("1C66 7FDD 8F53 7C81 0000 4F20 7646 30A2 0000 0000 1004 0436", "8080 1F39 5FFE 08A7 6540 000F E01D 0C2C 1E75 0250 06DE 0A07");

    private static int Parity(int v) => (System.Numerics.BitOperations.PopCount((uint)v) & 1) == 0 ? 1 : 0;

    /// <summary>The 600 data bits of a frame: header, six blocks (two words, each followed by its parity bit, and 12 check bits), header, six blocks.</summary>
    private static byte[] FrameBits(ushort[] w)
    {
        var d = new List<byte>();
        void Put(ulong v, int n) { for (var i = n - 1; i >= 0; i--) d.Add((byte)((v >> i) & 1)); }
        for (var s = 0; s < 2; s++)
        {
            Put(s == 0 ? 0x049DCEUL : 0xFB6230UL, 24);
            for (var b = 0; b < 6; b++)
            {
                var a = w[12 * s + 2 * b]; var c = w[12 * s + 2 * b + 1];
                var msg = ((ulong)a << 18) | ((ulong)Parity(a) << 17) | ((ulong)c << 1) | (ulong)Parity(c);
                Put(MeiseiReceiver.Encode(msg), 46);
            }
        }
        return d.ToArray();
    }

    /// <summary>Biphase-S: the bit is a change (1) or no change (0) of the level, and each level lasts one bit made of two symbols, the second the opposite of the first.</summary>
    private static byte[] Symbols(byte[] d)
    {
        var sym = new byte[2 * d.Length]; byte m = 1;
        for (var i = 0; i < d.Length; i++) { sym[2 * i] = m; sym[2 * i + 1] = (byte)(m ^ 1); m ^= d[i]; }
        return sym;
    }

    private static float[] Fm(IEnumerable<byte[]> frames, double rate, bool invert, double noise, int seed = 1)
    {
        var rng = new Random(seed); var sps = rate / 2400; var o = new List<float>();
        float Noise() => (float)(noise * (rng.NextDouble() + rng.NextDouble() + rng.NextDouble() - 1.5));
        void Gap(int n) { for (var i = 0; i < n; i++) o.Add(Noise()); }
        Gap(3000);
        foreach (var f in frames)
        {
            var sym = Symbols(f); float lp = 0;
            for (var i = 0; i < sym.Length; i++)
            {
                var v = (sym[i] == 1 ? 1f : -1f) * (invert ? -1 : 1);
                var n = (int)Math.Round((i + 1) * sps) - (int)Math.Round(i * sps);
                for (var k = 0; k < n; k++) { lp += 0.35f * (v - lp); o.Add(lp + Noise()); }
            }
        }
        Gap(3000);
        return o.ToArray();
    }

    private static List<MeiseiFrame> Run(float[] fm, int chunk = 4096)
    {
        var rx = new MeiseiReceiver(96000); var list = new List<MeiseiFrame>(); rx.FrameReceived += f => list.Add(f);
        for (var i = 0; i < fm.Length; i += chunk) rx.Process(fm.AsSpan(i, Math.Min(chunk, fm.Length - i)));
        return list;
    }

    [Fact]
    public void Sync_symbols_follow_from_the_header()
    {
        var sym = Symbols(FrameBits(ImsEven)); ulong v = 0; for (var i = 0; i < 48; i++) v = (v << 1) | sym[i];
        Assert.Equal(0xAAA56A659A99UL, v);                      // the sync word of the reference decoder is exactly the header 0x049DCE sent as biphase-S
    }

    [Fact]
    public void Ims_example_frames_satisfy_the_gps_checksum()
    {
        var sum = 0; for (var i = 10; i <= 22; i++) sum += ImsEven[i];
        Assert.Equal(ImsEven[23], (ushort)(sum & 0xFFFF));
    }

    [Fact]
    public void Bch_corrects_two_bit_errors_and_rejects_three_often()
    {
        var rng = new Random(5); var rejected = 0;
        for (var t = 0; t < 400; t++)
        {
            var msg = ((ulong)rng.NextInt64()) & ((1UL << 34) - 1); var cw = MeiseiReceiver.Encode(msg);
            Assert.Equal(0, MeiseiReceiver.Remainder(cw));
            var w = cw; var a = rng.Next(46); var b = rng.Next(46); w ^= 1UL << a; if (b != a) w ^= 1UL << b;
            Assert.True(MeiseiReceiver.Correct(ref w) >= 0); Assert.Equal(cw, w);
            var w3 = cw; var set = new HashSet<int>(); while (set.Count < 3) set.Add(rng.Next(46)); foreach (var p in set) w3 ^= 1UL << p;
            if (MeiseiReceiver.Correct(ref w3) < 0) rejected++;
        }
        _out.WriteLine($"3 errors: {rejected}/400 detected as uncorrectable");
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void Ims100_example_frames_decode(bool invert)
    {
        var fm = Fm(new[] { FrameBits(ImsOdd), FrameBits(ImsEven), FrameBits(ImsOdd) }, 96000, invert, 0.0);
        var f = Run(fm); Assert.Single(f);
        var r = f[0]; Assert.Equal("IMS100", r.Subtype);
        Assert.Equal(52.59725, r.Latitude, 4); Assert.Equal(15.15921, r.Longitude, 4); Assert.Equal(23038.30, r.AltitudeM, 1);
        Assert.Equal(73.87, r.Heading!.Value, 1); Assert.Equal(19.88, r.SpeedMs!.Value, 1);
        Assert.Equal(11, r.TimeUtc.Hour); Assert.Equal(59, r.TimeUtc.Minute); Assert.Equal(44, r.TimeUtc.Second); Assert.Equal(9, r.TimeUtc.Day); Assert.Equal(10, r.TimeUtc.Month);
        Assert.Equal(0x3E22, r.Counter);
    }

    [Fact]
    public void Rs11g_example_frames_decode()
    {
        var fm = Fm(new[] { FrameBits(RsOdd), FrameBits(RsEven) }, 96000, false, 0.0);
        var f = Run(fm); Assert.Single(f);
        var r = f[0]; Assert.Equal("RS11G", r.Subtype);
        Assert.Equal(52.3854, r.Latitude, 3); Assert.Equal(14.5188, r.Longitude, 3); Assert.Equal(10404.13, r.AltitudeM, 1);
        Assert.Equal(31.16, r.SpeedMs!.Value, 1); Assert.Equal(77.97, r.Heading!.Value, 1);
        Assert.Equal(new DateTime(2014, 10, 7, 11, 20, 10, DateTimeKind.Utc), r.TimeUtc);
        _out.WriteLine($"{r.Latitude:0.00000} {r.Longitude:0.00000} {r.AltitudeM} {r.TimeUtc:o}");
    }

    [Fact]
    public void Chunk_size_does_not_matter()
    {
        var fm = Fm(new[] { FrameBits(ImsOdd), FrameBits(ImsEven), FrameBits(ImsOdd), FrameBits(ImsEven) }, 96000, false, 0.0);
        var a = Run(fm, 4096); var b = Run(fm, 777); var c = Run(fm, 100000);
        Assert.Equal(2, a.Count); Assert.Equal(a.Count, b.Count); Assert.Equal(a.Count, c.Count);
        Assert.Equal(a[1].Latitude, b[1].Latitude);
    }

    [Theory]
    [InlineData(0.30), InlineData(0.50)]
    public void Decodes_in_noise(double noise)
    {
        var ok = 0; const int Runs = 20;
        for (var s = 0; s < Runs; s++)
        {
            var fm = Fm(new[] { FrameBits(ImsOdd), FrameBits(ImsEven) }, 96000, false, noise, s + 10);
            var f = Run(fm); if (f.Count == 1 && Math.Abs(f[0].Latitude - 52.59725) < 1e-3) ok++;
        }
        _out.WriteLine($"noise {noise}: {ok}/{Runs}");
        Assert.True(ok >= (noise < 0.4 ? 18 : 10));
    }

    [Fact]
    public void Noise_alone_gives_no_frames()
    {
        var rng = new Random(3); var fm = new float[96000 * 20]; for (var i = 0; i < fm.Length; i++) fm[i] = (float)(rng.NextDouble() - 0.5);
        Assert.Empty(Run(fm));
    }
}
