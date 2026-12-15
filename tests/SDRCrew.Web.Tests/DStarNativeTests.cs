using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native D-STAR: header chain against bursts made by the MMDVM firmware's encoder (GopherTrunk test data, Apache-2.0, see TestData/NOTICE.txt).
public class DStarNativeTests
{
    private static List<(string name, byte[] header, byte[] bits)> Vectors()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "dstar_header_mmdvm.txt"); var l = new List<(string, byte[], byte[])>();
        foreach (var line in File.ReadAllLines(path))
        {
            if (line.StartsWith('#') || string.IsNullOrWhiteSpace(line)) continue;
            var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries); if (p.Length != 3) continue;
            l.Add((p[0], Convert.FromHexString(p[1]), p[2].Select(c => (byte)(c - '0')).ToArray()));
        }
        return l;
    }

    [Fact] public void Header_MmdvmVectors_DecodeAndEncodeExactly()
    {
        var v = Vectors(); Assert.True(v.Count >= 4);
        foreach (var (name, header, bits) in v)
        {
            Assert.Equal(20 + 660, bits.Length);
            var air = bits[20..];
            var dec = DStarFec.DecodeHeader(air, out var cost); Assert.Equal(0, cost); Assert.Equal(header, dec); Assert.True(DStarFec.HeaderCrcOk(dec), name);
            Assert.Equal(air, DStarFec.EncodeHeader(header));
        }
    }

    [Fact] public void Header_CorrectsScatteredBitErrors()
    {
        var (_, header, bits) = Vectors()[0]; var air = bits[20..]; for (var i = 30; i < 660; i += 97) air[i] ^= 1;
        var dec = DStarFec.DecodeHeader(air, out var cost); Assert.Equal(header, dec); Assert.True(cost > 0);
    }

    [Fact] public void HeaderSync_MatchesVectorPrefix()
    {
        foreach (var (_, _, bits) in Vectors()) { uint w = 0; for (var i = 0; i < 20; i++) w = (w << 1) | bits[i]; Assert.Equal(DStarFec.HeaderSync, w); }
    }

    // The silent frame every MMDVM transmitter sends (9E 8D 32 88 26 1A 3F 61 E8, each byte LSB first) must need no Golay correction.
    [Fact] public void NullVoiceFrame_NeedsNoCorrection()
    {
        var by = Convert.FromHexString("9E8D3288261A3F61E8"); var bits = new byte[72]; for (var i = 0; i < 72; i++) bits[i] = (byte)((by[i / 8] >> (i % 8)) & 1);
        AmbePlus2Decoder.RemoveFec(DStarFec.Deinterleave(bits), out var errs); Assert.Equal(0, errs);
    }

    // ---- a whole synthetic transmission (own transmitter model: only proves that the pieces fit together, the real-air check is still missing) ----
    private static byte[] HeaderBytes(string rpt2, string rpt1, string ur, string my, string my2)
    {
        var h = new byte[41]; string P(string t, int n) => t.PadRight(n)[..n]; var txt = System.Text.Encoding.ASCII.GetBytes(P(rpt2, 8) + P(rpt1, 8) + P(ur, 8) + P(my, 8) + P(my2, 4));
        Array.Copy(txt, 0, h, 3, 36); var c = DStarFec.Crc16(h, 39); h[39] = (byte)c; h[40] = (byte)(c >> 8); return h;
    }

    private static List<byte> Transmission(int frames, string text, byte[] voiceBits)
    {
        var bits = new List<byte>(); for (var i = 0; i < 64; i++) bits.Add((byte)(i & 1));     // 0101...01: with the 20 bits of the sync it is the 24 symbol header word
        for (var i = 19; i >= 0; i--) bits.Add((byte)((DStarFec.HeaderSync >> i) & 1));
        bits.AddRange(DStarFec.EncodeHeader(HeaderBytes("IR5UBO G", "IR5UBO B", "CQCQCQ", "IU2PYG", "TEST")));
        var pn = DStarFec.Pn(24); var t = text.PadRight(20)[..20];
        for (var f = 0; f < frames; f++)
        {
            bits.AddRange(voiceBits); var k = f % 21;
            if (k == 0) for (var i = 23; i >= 0; i--) bits.Add((byte)((DStarFec.DataSync >> i) & 1));
            else
            {
                var blk = (k - 1) / 6; var posInBlock = (k - 1) % 6;   // frame k carries slow-data bytes 3(k-1)..3(k-1)+2 of the cycle
                for (var b = 0; b < 3; b++)
                {
                    var idx = 3 * (k - 1) + b; var n = idx / 6; var o = idx % 6; byte val = 0x66;
                    if (n < 4) val = o == 0 ? (byte)(0x40 + n) : (byte)t[n * 5 + o - 1];
                    for (var i = 0; i < 8; i++) bits.Add((byte)(((val >> i) & 1) ^ pn[8 * b + i]));
                }
                _ = blk; _ = posInBlock;
            }
        }
        for (var i = 47; i >= 0; i--) bits.Add((byte)((DStarFec.EndSync >> i) & 1));
        for (var i = 0; i < 40; i++) bits.Add((byte)(i & 1));
        return bits;
    }

    private static (float[] i, float[] q) Gmsk(List<byte> bits, int fs, double offsetHz, double noise, int seed)
    {
        var sps = fs / 4800; var nrz = new double[bits.Count * sps]; for (var k = 0; k < nrz.Length; k++) nrz[k] = bits[k / sps] == 1 ? 1 : -1;
        var sigma = 0.8326 / (2 * Math.PI * 0.5) * sps; var half = (int)(3 * sigma) + 1; var g = new double[2 * half + 1]; double sum = 0;
        for (var j = -half; j <= half; j++) { g[j + half] = Math.Exp(-j * j / (2 * sigma * sigma)); sum += g[j + half]; }
        var ii = new float[nrz.Length + 100]; var qq = new float[nrz.Length + 100]; var rnd = new Random(seed); double ph = 0;
        for (var k = 0; k < ii.Length; k++)
        {
            double f = 0; for (var j = -half; j <= half; j++) { var idx = k + j - 50; if (idx >= 0 && idx < nrz.Length) f += g[j + half] * nrz[idx]; else f += g[j + half] * -1; }
            f /= sum; ph += 2 * Math.PI * (1200 * f + offsetHz) / fs;
            double n1 = 0, n2 = 0; if (noise > 0) { n1 = noise * Normal(rnd); n2 = noise * Normal(rnd); }
            ii[k] = (float)(Math.Cos(ph) + n1); qq[k] = (float)(Math.Sin(ph) + n2);
        }
        return (ii, qq);
    }
    private static double Normal(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());

    private static byte[] NullFrameBits() { var by = Convert.FromHexString("9E8D3288261A3F61E8"); var b = new byte[72]; for (var i = 0; i < 72; i++) b[i] = (byte)((by[i / 8] >> (i % 8)) & 1); return b; }

    [Theory]
    [InlineData(48000, 0.0, 0.0, 1)]
    [InlineData(48000, 600.0, 0.15, 2)]
    [InlineData(24000, -400.0, 0.1, 3)]
    public void SyntheticTransmission_HeaderTextAndVoiceFrames(int fs, double offset, double noise, int seed)
    {
        var bits = Transmission(45, "HELLO FROM TEST 1234", NullFrameBits());
        var (i, q) = Gmsk(bits, fs, offset, noise, seed);
        var rx = new DStarReceiver(fs); var headers = new List<DStarHeader>(); var texts = new List<string>(); var voice = new List<DStarVoice>(); var ended = 0;
        rx.HeaderReceived += headers.Add; rx.TextReceived += texts.Add; rx.VoiceReceived += voice.Add; rx.TransmissionEnded += () => ended++;
        for (var k = 0; k < i.Length; k += 2000) { var c = Math.Min(2000, i.Length - k); rx.Process(i.AsSpan(k, c), q.AsSpan(k, c)); }
        Assert.Single(headers); Assert.Equal("IU2PYG", headers[0].My.Trim()); Assert.Equal("CQCQCQ", headers[0].Ur.Trim()); Assert.Equal("TEST", headers[0].My2.Trim()); Assert.Equal("IR5UBO B", headers[0].Rpt1.Trim());
        Assert.True(voice.Count >= 44, $"voice frames {voice.Count}"); Assert.All(voice, v => Assert.Equal(0, v.Errors));
        Assert.Contains("HELLO FROM TEST 1234", texts); Assert.Equal(1, ended);
    }

    private static (DStarReceiver rx, List<DStarHeader> headers, List<DStarVoice> voice, List<(string who, double lat, double lon)> positions) Receive(List<byte> bits, Func<int>? ended = null)
    {
        var (i, q) = Gmsk(bits, 48000, 0, 0, 1);
        var rx = new DStarReceiver(); var headers = new List<DStarHeader>(); var voice = new List<DStarVoice>(); var positions = new List<(string, double, double)>();
        rx.HeaderReceived += headers.Add; rx.VoiceReceived += voice.Add; rx.PositionReceived += (w, a, o) => positions.Add((w, a, o));
        for (var k = 0; k < i.Length; k += 2400) { var c = Math.Min(2400, i.Length - k); rx.Process(i.AsSpan(k, c), q.AsSpan(k, c)); }
        return (rx, headers, voice, positions);
    }

    // A transmission that stops without its end pattern, then a new one: the second header must not be read as voice of the first.
    [Fact] public void CutOffTransmission_TheNextHeaderIsStillHeard()
    {
        var bits = Transmission(45, "FIRST", NullFrameBits()).Take(64 + 20 + 660 + 5 * 96).ToList();
        for (var k = 0; k < 2000; k++) bits.Add((byte)(k % 7 < 3 ? 1 : 0));
        bits.AddRange(Transmission(45, "SECOND", NullFrameBits()));
        var (_, headers, voice, _) = Receive(bits);
        Assert.Equal(2, headers.Count);
        Assert.True(voice.Count >= 60, $"voice frames {voice.Count}");
    }

    // Tuning in when the call is already running: no header, two superframes behind the resynchronisation word confirm it.
    [Fact] public void LateEntry_PlaysFromTheSecondSuperframe()
    {
        var bits = Transmission(105, "LATE", NullFrameBits()).Skip(64 + 20 + 660 + 3 * 96).ToList();
        var (rx, headers, voice, _) = Receive(bits);
        Assert.Empty(headers);
        Assert.True(voice.Count >= 42, $"voice frames {voice.Count}");
        Assert.False(rx.InCall);                              // the end pattern closed it
    }

    // One resynchronisation word alone is not a call.
    [Fact] public void OneSuperframeWithoutHeader_IsNotPlayed()
    {
        var bits = Transmission(30, "X", NullFrameBits()).Skip(64 + 20 + 660 + 3 * 96).ToList();
        var (_, _, voice, _) = Receive(bits);
        Assert.Empty(voice);
    }

    // D-PRS position in the slow data ($$CRC record, spread over GPS blocks).
    [Fact] public void DPrsPosition_IsRead()
    {
        var body = System.Text.Encoding.ASCII.GetBytes("IU2PYG>API510,DSTAR*:!4527.50N/00911.25E[test\r");
        var record = System.Text.Encoding.ASCII.GetBytes("$$CRC" + DStarFec.Crc16(body, body.Length).ToString("X4") + ",").Concat(body).ToArray();
        var blocks = new List<byte>(); for (var at = 0; at < record.Length; at += 5) { var n = Math.Min(5, record.Length - at); blocks.Add((byte)(0x30 | n)); for (var k = 0; k < 5; k++) blocks.Add(k < n ? record[at + k] : (byte)0x66); }
        var pn = DStarFec.Pn(24);
        var bits = Transmission(64, "", NullFrameBits());
        var first = 64 + 20 + 660;
        for (var f = 0; f < 64; f++)                          // replace the slow data of the data frames with the record
        {
            var k = f % 21; if (k == 0) continue;
            for (var b = 0; b < 3; b++)
            {
                var idx = (f / 21) * 60 + 3 * (k - 1) + b; var val = idx < blocks.Count ? blocks[idx] : (byte)0x66;
                for (var i = 0; i < 8; i++) bits[first + f * 96 + 72 + 8 * b + i] = (byte)(((val >> i) & 1) ^ pn[8 * b + i]);
            }
        }
        var (_, _, _, positions) = Receive(bits);
        var (who, lat, lon) = Assert.Single(positions);
        Assert.Equal("IU2PYG", who); Assert.Equal(45.45833, lat, 4); Assert.Equal(9.1875, lon, 4);
    }
}
