using SDRCrew.Web.Services.Vdl.Native;
using System.Numerics;
using SDRCrew.Web.Services.Vdl;
using Xunit;

namespace SDRCrew.Web.Tests;

// Native VDL Mode 2: the codes of the physical layer, with data made from the published parameters.
public class VdlNativeTests
{
    private static byte[] Codeword(byte[] data, int parityKept = 6)
    {
        var cw = new byte[255]; Array.Copy(data, cw, data.Length);
        var par = VdlReedSolomon.Parity(cw[..249]);
        for (var i = 0; i < 6; i++) cw[249 + i] = par[i];
        return cw;
    }

    [Fact] public void ReedSolomon_NoErrors_ZeroSyndromes()
    {
        var rnd = new Random(1); var d = new byte[249]; rnd.NextBytes(d);
        var cw = Codeword(d); Assert.Equal(0, VdlReedSolomon.Decode(cw));
    }

    [Theory] [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public void ReedSolomon_Corrects_UpToThreeErrors(int errors)
    {
        var rnd = new Random(10 + errors);
        for (var t = 0; t < 40; t++)
        {
            var d = new byte[249]; rnd.NextBytes(d); var cw = Codeword(d); var bad = (byte[])cw.Clone();
            var pos = Enumerable.Range(0, 255).OrderBy(_ => rnd.Next()).Take(errors).ToList();
            foreach (var p in pos) bad[p] ^= (byte)(1 + rnd.Next(255));
            Assert.Equal(errors, VdlReedSolomon.Decode(bad)); Assert.Equal(cw, bad);
        }
    }

    [Fact] public void ReedSolomon_FourErrors_AreNotMiscorrectedSilently()
    {
        var rnd = new Random(77); var wrong = 0;
        for (var t = 0; t < 40; t++)
        {
            var d = new byte[249]; rnd.NextBytes(d); var cw = Codeword(d); var bad = (byte[])cw.Clone();
            foreach (var p in Enumerable.Range(0, 255).OrderBy(_ => rnd.Next()).Take(4)) bad[p] ^= (byte)(1 + rnd.Next(255));
            var r = VdlReedSolomon.Decode(bad); if (r >= 0 && !bad.SequenceEqual(cw)) wrong++;
        }
        Assert.True(wrong <= 16, $"{wrong} of 40 four-error words were corrected to something else");     // a miscorrection is possible but rare
    }

    [Theory] [InlineData(2, 0)] [InlineData(4, 0)] [InlineData(4, 1)] [InlineData(6, 0)]
    public void ReedSolomon_ShortenedBlock_WithErasedParity(int missingParity, int errors)
    {
        var rnd = new Random(100 + missingParity); var n = 40;
        for (var t = 0; t < 30; t++)
        {
            var d = new byte[n]; rnd.NextBytes(d); var full = new byte[249]; Array.Copy(d, full, n);
            var cw = Codeword(full); var rx = (byte[])cw.Clone(); var erased = new List<int>();
            for (var p = 255 - missingParity; p < 255; p++) { rx[p] = 0; erased.Add(p); }
            foreach (var p in Enumerable.Range(0, n).OrderBy(_ => rnd.Next()).Take(errors)) rx[p] ^= (byte)(1 + rnd.Next(255));
            Assert.True(VdlReedSolomon.Decode(rx, erased) >= 0); Assert.Equal(cw, rx);
        }
    }

    [Fact] public void Header_RoundTrip_And_SingleBitErrors()
    {
        foreach (var len in new[] { 1, 100, 1992, 5000, 131071 })
        {
            var h = VdlTables.EncodeHeader(len);
            Assert.Equal(len, VdlTables.DecodeHeader(h));
            for (var i = 0; i < 25; i++) Assert.Equal(len, VdlTables.DecodeHeader(h ^ (1 << i)));
        }
    }

    [Fact] public void Scrambler_HasTheDocumentedPeriod()
    {
        var s = new VdlScrambler(); var first = new int[64]; for (var i = 0; i < 64; i++) first[i] = s.Next();
        var t = new VdlScrambler(); for (var i = 0; i < 32767; i++) t.Next();
        var again = new int[64]; for (var i = 0; i < 64; i++) again[i] = t.Next();
        Assert.Equal(first, again);                                                              // a maximal length sequence of 2^15 - 1 bits
    }

    [Fact] public void Crc_FrameWithFcs_LeavesTheGoodResidue()
    {
        var frame = VdlCrc.AppendFcs(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 });
        Assert.True(VdlCrc.Good(frame)); frame[3] ^= 1; Assert.False(VdlCrc.Good(frame));
    }

    [Fact] public void Layout_FollowsTheShortenedBlockRule()
    {
        Assert.Equal((1, 2, 0, 0), VdlReceiver.Layout(2));
        Assert.Equal((1, 30, 2, 2), VdlReceiver.Layout(30));
        Assert.Equal((1, 31, 4, 4), VdlReceiver.Layout(31));
        Assert.Equal((1, 68, 6, 6), VdlReceiver.Layout(68));
        Assert.Equal((2, 249, 6, 12), VdlReceiver.Layout(498));
        Assert.Equal((2, 1, 0, 6), VdlReceiver.Layout(250));
    }

    // ---- a transmitter built from the same description, to drive the whole receiver (not an independent check of the bit order: that was done on real recordings) ----

    private static byte[] Address(uint addr, int type, int status)
    {
        var v = ((uint)status << 27) | ((uint)type << 24) | addr; uint w = 0;
        for (var i = 0; i < 28; i++) if ((v >> i & 1) != 0) w |= 1u << (27 - i);
        return new[] { (byte)((w & 0x7F) << 1), (byte)(((w >> 7) & 0x7F) << 1), (byte)(((w >> 14) & 0x7F) << 1), (byte)((((w >> 21) & 0x7F) << 1) | 1) };
    }

    private static byte[] AcarsFrame(string reg, string label, char blockId, string text)
    {
        var o = new List<byte>();
        o.AddRange(Address(0x1892B4, 4, 0)); o.AddRange(Address(0x4A1234, 1, 0)); o.Add(0x00);
        o.AddRange(new byte[] { 0xFF, 0xFF, 0x01 });
        o.Add((byte)'2'); foreach (var c in reg.PadLeft(7, '.')) o.Add((byte)c); o.Add(0x15); foreach (var c in label) o.Add((byte)c); o.Add((byte)blockId);
        o.Add(0x02); foreach (var c in text) o.Add((byte)c); o.Add(0x03);
        return o.ToArray();
    }

    private static List<int> HdlcBits(byte[] frameWithFcs)
    {
        var bits = new List<int>(); void Flag() { for (var i = 0; i < 8; i++) bits.Add(0x7E >> i & 1); }
        Flag(); var ones = 0;
        foreach (var b in frameWithFcs) for (var i = 0; i < 8; i++) { var bit = b >> i & 1; bits.Add(bit); if (bit == 1) { if (++ones == 5) { bits.Add(0); ones = 0; } } else ones = 0; }
        Flag(); return bits;
    }

    private static Complex[] Transmit(List<int> hdlc, double carrierHz, double fs)
    {
        var len = hdlc.Count; var octets = (len + 7) / 8; var lay = VdlReceiver.Layout(octets);
        var data = new byte[octets]; for (var i = 0; i < len; i++) data[i / 8] |= (byte)(hdlc[i] << (i % 8));
        var blocks = new byte[lay.blocks][]; var par = new byte[lay.blocks][]; var at = 0;
        for (var b = 0; b < lay.blocks; b++)
        {
            var n = b == lay.blocks - 1 ? lay.lastData : 249; blocks[b] = data[at..(at + n)]; at += n;
            var full = new byte[249]; Array.Copy(blocks[b], full, n); var p = VdlReedSolomon.Parity(full);
            par[b] = p[..(b == lay.blocks - 1 ? lay.lastParity : 6)];
        }
        var wire = new List<byte>();
        for (var j = 0; j < 249; j++) for (var b = 0; b < lay.blocks; b++) if (j < blocks[b].Length) wire.Add(blocks[b][j]);
        for (var j = 0; j < 6; j++) for (var b = 0; b < lay.blocks; b++) if (j < par[b].Length) wire.Add(par[b][j]);
        var bits = new List<int>(); var hd = VdlTables.EncodeHeader(len); for (var i = 24; i >= 0; i--) bits.Add(hd >> i & 1);
        foreach (var b in wire) for (var i = 0; i < 8; i++) bits.Add(b >> i & 1);
        var scr = new VdlScrambler(); for (var i = 0; i < bits.Count; i++) bits[i] ^= scr.Next();
        while (bits.Count % 3 != 0) bits.Add(0);
        var steps = new List<int>(); steps.AddRange(new int[5]); steps.AddRange(VdlTables.UniqueWordSteps);
        for (var i = 0; i < bits.Count; i += 3) { var v = bits[i] << 2 | bits[i + 1] << 1 | bits[i + 2]; steps.Add(Array.IndexOf(VdlTables.Gray, v)); }
        const int sps = 4; var total = (steps.Count + 40) * sps; var x = new Complex[total + 64];
        var phase = 0.0; var pos = 20 * sps;
        x[pos] = 1;
        foreach (var k in steps) { phase += k * Math.PI / 4; pos += sps; x[pos] = Complex.FromPolarCoordinates(1, phase); }
        // root raised cosine shaping, alpha 0.6, 8 symbols long
        var taps = new double[8 * sps + 1]; for (var i = 0; i < taps.Length; i++) { var t = (i - taps.Length / 2) / (double)sps; taps[i] = Srrc(t, 0.6); }
        var y = new Complex[x.Length];
        for (var i = 0; i < x.Length; i++) if (x[i] != Complex.Zero) for (var j = 0; j < taps.Length; j++) { var o = i + j - taps.Length / 2; if (o >= 0 && o < y.Length) y[o] += x[i] * taps[j]; }
        for (var i = 0; i < y.Length; i++) y[i] *= Complex.FromPolarCoordinates(1, 2 * Math.PI * carrierHz * i / fs);
        return y;
    }

    private static double Srrc(double t, double a)
    {
        if (Math.Abs(t) < 1e-9) return 1 - a + 4 * a / Math.PI;
        if (Math.Abs(Math.Abs(4 * a * t) - 1) < 1e-9) return a / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(Math.PI / (4 * a)) + (1 - 2 / Math.PI) * Math.Cos(Math.PI / (4 * a)));
        return (Math.Sin(Math.PI * t * (1 - a)) + 4 * a * t * Math.Cos(Math.PI * t * (1 + a))) / (Math.PI * t * (1 - Math.Pow(4 * a * t, 2)));
    }

    private static List<VdlFrame> Receive(byte[] frameWithFcs, double carrierHz)
    {
        var y = Transmit(HdlcBits(frameWithFcs), carrierHz, 42000);
        var rx = new VdlReceiver(42000, 0.6, true); var frames = new List<VdlFrame>(); rx.BurstReceived += b => frames.AddRange(b.Frames);
        var re = y.Select(c => (float)c.Real).ToArray(); var im = y.Select(c => (float)c.Imaginary).ToArray();
        for (var i = 0; i < re.Length; i += 2048) { var m = Math.Min(2048, re.Length - i); rx.Process(re.AsSpan(i, m), im.AsSpan(i, m)); }
        return frames;
    }

    [Fact] public void Receiver_ShortAcarsFrame_RoundTrip()
    {
        var f = AcarsFrame("EIDEE", "H1", '3', "M01AEI1234POSITION TEST");
        var got = Receive(VdlCrc.AppendFcs(f), 150);
        Assert.Contains(got, g => g.CrcOk && g.Octets.SequenceEqual(f));
    }

    [Fact] public void Receiver_LongFrame_TwoBlocks_RoundTrip()
    {
        var f = AcarsFrame("EIDEE", "H1", '3', "M02AEI1234" + string.Concat(Enumerable.Repeat("NOTAM TEST LINE 0123456789 ", 14)));
        Assert.True(f.Length > 300);
        var got = Receive(VdlCrc.AppendFcs(f), -80);
        Assert.Contains(got, g => g.CrcOk && g.Octets.SequenceEqual(f));
    }

    [Fact] public void Avlc_AcarsFrame_IsRead()
    {
        var m = VdlAvlc.Parse(AcarsFrame("EIDEE", "H1", '3', "M01AEI1234POSITION TEST"), DateTime.Now, 136.975)!;
        Assert.Equal(VdlKind.Acars, m.Kind); Assert.Equal("4A1234", m.SourceAddress); Assert.Equal("Aircraft", m.SourceType); Assert.Equal("Ground station", m.DestinationType); Assert.Equal("1892B4", m.DestinationAddress);
        Assert.Equal("EIDEE", m.Acars!.Registration); Assert.Equal("H1", m.Acars.Label); Assert.Equal("M01A", m.Acars.MessageNumber); Assert.Equal("EI1234", m.Acars.FlightId); Assert.Equal("POSITION TEST", m.Acars.Text); Assert.True(m.Acars.EndOfMessage);
    }

    [Fact] public void Avlc_RealXidFromGroundStation_IsRead()
    {
        // a ground station XID broadcast taken from a real recording (the first bytes)
        var o = Convert.FromHexString("F2FEFEFE94AC4819AF828000140109383838353A3139393302020001030320A4");
        var m = VdlAvlc.Parse(o, DateTime.Now, 136.975)!;
        Assert.Equal("Ground station", m.SourceType); Assert.Equal("XID", m.Command); Assert.Equal(VdlKind.Link, m.Kind); Assert.Equal("U", m.FrameType);
    }

    // ---- network layers, on frames that came off the air in a real recording (ground station routing traffic) ----

    private static string Cmd(string hex) => VdlAvlc.Parse(Convert.FromHexString(hex), DateTime.Now, 136.975)!.Command;
    private static System.Text.Json.JsonElement Tree(string hex) => VdlAvlc.Parse(Convert.FromHexString(hex), DateTime.Now, 136.975)!.Frame;

    [Fact] public void Network_RealIdrpKeepalive_IsRead()
    {
        var hex = "14420C58507800B7081BFFA81E28F640000A85001E0400000003000000062004FB342933BC4A66F1BCE7E9BBAE29B7FE";
        Assert.Equal("IDRP KEEPALIVE", Cmd(hex));
        var idrp = Tree(hex).GetProperty("x25").GetProperty("clnp").GetProperty("idrp");
        Assert.Equal(3, idrp.GetProperty("sequence").GetInt32()); Assert.Equal(6, idrp.GetProperty("ack").GetInt32()); Assert.True(Tree(hex).GetProperty("x25").GetProperty("clnp").GetProperty("compressed").GetBoolean());
    }

    [Fact] public void Network_RealEsIsHello_IsRead()
    {
        var hex = "14420C58507800B72A1BFFAA821E010004FFFF000014470027415341530047806D000100000000000100";
        Assert.Equal("ES-IS IS Hello", Cmd(hex));
        Assert.StartsWith("47002741534153", Tree(hex).GetProperty("x25").GetProperty("esis").GetProperty("network_entity_title").GetString());
    }

    [Fact] public void Network_RealReceiveReady_IsRead()
    {
        Assert.Equal("X.25 Receive Ready", Cmd("14420C58507800B7061BFFA1"));
    }

    // ---- FANS-1/A ADS-C: examples published with their decoded values in the libacars documentation and in acarsdec's README ----

    [Fact] public void AdsC_PublishedExample1_BasicReport_AndEarthReference()
    {
        var r = Arinc622.Parse("#M1B/B6 LHWE1YA.ADS.N572UP07263B5872A048C9F21C1F0E5B88D700000239", false)!;
        Assert.True(r.CrcOk); Assert.Equal(VdlKind.AdsC, r.Kind); Assert.Equal("N572UP", r.AircraftAddress);
        var g = (List<object?>)r.Tree["groups"]!; var basic = (Dictionary<string, object?>)g[0]!;
        Assert.Equal(53.7634850, (double)basic["lat"]!, 6); Assert.Equal(20.1490974, (double)basic["lon"]!, 6); Assert.Equal(35996, basic["altitude_ft"]); Assert.Equal(3207.0, (double)basic["time_s_past_hour"]!, 3);
        var earth = (Dictionary<string, object?>)g[1]!; Assert.Equal(257.4, (double)earth["true_track_deg"]!, 1); Assert.Equal(430.0, (double)earth["ground_speed_kt"]!, 1); Assert.Equal(0, earth["vertical_speed_ft_min"]);
    }

    [Fact] public void AdsC_PublishedExample2_WaypointChange_WithRoute()
    {
        var r = Arinc622.Parse("/LPAFAYA.ADS.VQ-BPJ1423CCA85D2D090886301D0D24C7D0704309088442255CC87CE2C90880DF97", false)!;
        Assert.True(r.CrcOk);
        var g = (List<object?>)r.Tree["groups"]!; var wc = (Dictionary<string, object?>)g[0]!;
        Assert.Equal("Waypoint change event", wc["name"]); Assert.Equal(50.3429604, (double)wc["lat"]!, 6); Assert.Equal(16.3785553, (double)wc["lon"]!, 6); Assert.Equal(37000, wc["altitude_ft"]); Assert.Equal(396.0, (double)wc["time_s_past_hour"]!, 3);
        var route = (Dictionary<string, object?>)g[1]!; Assert.StartsWith("51.7226028, 19.7335052", (string)route["next_waypoint"]!); Assert.Equal(1090, route["next_eta_s"]); Assert.StartsWith("52.5409126, 21.9525719", (string)route["next_plus_one_waypoint"]!);
    }

    [Fact] public void AdsC_PublishedExample3_LongReport_FlightId_AirReference()
    {
        var r = Arinc622.Parse("#M1B/B6 LPAFAYA.ADS.G-OOBE0720BD17DFD188CAEAE01F0C50F3715C88200D2344EFF62F08CA8883238E3FF7748768C00E0C88D9FFFC0F08A9847FFCFC16", false)!;
        Assert.True(r.CrcOk);
        var g = (List<object?>)r.Tree["groups"]!; var all = g.Cast<Dictionary<string, object?>>().ToList();
        Assert.Equal(46.0385513, (double)all[0]["lat"]!, 6); Assert.Equal(-5.6569290, (double)all[0]["lon"]!, 6); Assert.Equal(36012, all[0]["altitude_ft"]);
        Assert.Equal("TOM1WH", all.First(x => (string?)x["name"] == "Flight ID data")["flight_id"]);
        var air = all.First(x => (string?)x["name"] == "Air reference data"); Assert.Equal(24.3, (double)air["true_heading_deg"]!, 1); Assert.Equal(0.7765, (double)air["mach"]!, 4); Assert.Equal(-16, air["vertical_speed_ft_min"]);
        var earth = all.First(x => (string?)x["name"] == "Earth reference data"); Assert.Equal(35.2, (double)earth["true_track_deg"]!, 1); Assert.Equal(435.5, (double)earth["ground_speed_kt"]!, 1);
    }

    [Fact] public void Arinc622_BadCrc_IsFlagged()
    {
        var r = Arinc622.Parse("#M1B/B6 LHWE1YA.ADS.N572UP07263B5872A048C9F21C1F0E5B88D700000238", false)!;
        Assert.False(r.CrcOk);
    }

    // ---- FANS-1/A CPDLC (ASN.1 unaligned PER), example published with its decoded text in the libacars documentation ----

    [Fact] public void Cpdlc_PublishedUplinkExample_IsDecoded()
    {
        var r = Arinc622.Parse("/AKLCDYA.AT1.9V-SVG21D0755D84AD067448398722949A7521C8AB4A1C8EAB5CE393", true)!;
        Assert.True(r.CrcOk); Assert.Equal(VdlKind.Cpdlc, r.Kind);
        Assert.True(r.Tree.ContainsKey("cpdlc"), r.Tree.TryGetValue("cpdlc_error", out var e) ? e?.ToString() : "no decoder");
        var lines = (List<string>)r.Tree["cpdlc"]!; var all = string.Join(" | ", lines);
        Assert.Contains("Msg ID: 3", all); Assert.Contains("Timestamp: 20:07:21", all);
        Assert.Contains("AT VANDA CONTACT", r.Summary); Assert.Contains("CHRISTCHURCH", all); Assert.Contains("128.100", all);
        Assert.Contains("Facility function: control", all);
    }

    private readonly Xunit.Abstractions.ITestOutputHelper _out;
    public VdlNativeTests(Xunit.Abstractions.ITestOutputHelper o) { _out = o; }

    [Theory]
    [InlineData("/SOUCAYA.AT1.HL8251243F880C3D903BB412903604FE326C2479F4A64F7F62528B1A9CF8382738186AC28B16668E013DF464D8A7F0")]
    [InlineData("/MSTEC7X.AT1.VT-ANKA094D88C3D903BB465D0723053B2E5123CFA53279400014B0894A2C6A73CBD8F52447AF1244CB4C9B94600089D65C84314892694587510528B1A9CF41169D440C1AB36A08B42")]
    [InlineData("/MELCAYA.AT1.ZK-OKC253C21CC3D903BA178F96618F0B28024B83127CD7886A12E9D85266B927584A9169C1A8EEB2800EEA7")]
    public void Cpdlc_UnverifiedDownlinkSamples_DecodeWithoutError(string text)
    {
        var r = Arinc622.Parse(text, false)!;
        _out.WriteLine(r.Summary + " crc=" + r.CrcOk);
        if (r.Tree.TryGetValue("cpdlc", out var l)) foreach (var x in (List<string>)l!) _out.WriteLine("  " + x);
        if (r.Tree.TryGetValue("cpdlc_error", out var e)) _out.WriteLine("  ERR " + e);
        Assert.True(r.Tree.ContainsKey("cpdlc"), r.Tree.TryGetValue("cpdlc_error", out var e2) ? e2?.ToString() : "");
    }

    // ---- ATN upper layers: a PDU assembled by hand from the ASN.1 definitions (no real ATN frame was available), checks the layering only ----

    private static byte[] Bits(params (long Value, int Bits)[] fields)
    {
        var bits = new List<int>(); foreach (var (v, n) in fields) for (var i = n - 1; i >= 0; i--) bits.Add((int)(v >> i & 1));
        while (bits.Count % 8 != 0) bits.Add(0);
        var o = new byte[bits.Count / 8]; for (var i = 0; i < bits.Count; i++) o[i / 8] |= (byte)(bits[i] << (7 - i % 8)); return o;
    }

    [Fact] public void Atn_FullyEncodedData_WithProtectedCpdlcAbort_IsLayeredCorrectly()
    {
        // downlink ProtectedAircraftPDUs abortUser(undefined .. enum 1): extension bit 0, choice index 0 (2 bits), enum extension bit 0, enum 1 (4 bits)
        var user = Bits((0, 1), (0, 2), (0, 1), (1, 4));
        // Fully-encoded-data: size extension bit, no transfer syntax, context id (extension bit + 7 bits of value-1) = 3 (user ASE), choice arbitrary (index 2 of 3), bit string length, bits
        var fed = Bits((0, 1), (0, 1), (0, 1), (2, 7), (2, 2), (0, 1), (8, 7), (user[0], 8));
        var r = AtnUlcs.Parse(fed, false)!;
        Assert.NotNull(r); Assert.Equal(VdlKind.Cpdlc, r.Kind); Assert.Equal("user ASE", r.Tree["presentation_context"]); Assert.Contains("abortUser", r.Summary);
    }

    // ---- ATN B1 CPDLC, real messages published with their decoded values (radarspotting.com forum thread "CPDLC in UK Airspace", posts by the author of dumpvdl2) ----

    [Theory]
    [InlineData("00a809832c28a58d467a10128254ab4e4ce2005958390" + "0", true)]
    [InlineData("00a80fa3301768658d47ce201d622d0af5e2bc1a54ed41af060c3860 74bc826ef6e720", true)]
    [InlineData("00a808165 2d0cb181faf21064aa21102c72c5d98", false)]
    [InlineData("00a79650d10aab1ece40094aa103d99e2700", false)]
    [InlineData("00a809832c2885548c73b01282 4d932e7d6204d03668e0", true)]
    [InlineData("00a8196330 2ae8655284cc002dc9e1d5a54a2cea8820d48682ace935104c97060aca14a0c8828294189069 2c871675 48b4881590c28340", true)]
    [InlineData("00a80fa3301768454e8ad2101d622c4ab562948 8b267 20a506241a406ff08140 10a0e8", true)]
    public void Atn_RealPublishedCpdlcMessages_AreDecoded(string hex, bool uplink)
    {
        var r = AtnUlcs.Parse(Convert.FromHexString(hex.Replace(" ", "")), uplink);
        Assert.NotNull(r); _out.WriteLine(r!.Summary);
        if (r.Tree.TryGetValue("cpdlc", out var l)) foreach (var x in (List<string>)l!) _out.WriteLine("   " + x);
        if (r.Tree.TryGetValue("cpdlc_error", out var e)) _out.WriteLine("   ERR " + e);
        Assert.Equal(VdlKind.Cpdlc, r.Kind);
        var all = string.Join(" | ", r.Summary, string.Join(" | ", ((List<string>)r.Tree["cpdlc"]!)));
        if (hex.StartsWith("00a79650")) { Assert.Contains("messageIdNumber: 4", all); Assert.Contains("FL370", all); Assert.Contains("year: 2017", all); Assert.Contains("hours: 15", all); }
        if (hex.StartsWith("00a80fa3301768658d")) { Assert.Contains("EPWW", all); Assert.Contains("WARSZAWAACC", all); Assert.Contains("134.875 MHz", all); Assert.Contains("messageIdNumber: 3", all); }
        if (hex.StartsWith("00a80fa3301768454e")) { Assert.Contains("RHEIN RADAR", all); Assert.Contains("133.340 MHz", all); }
        if (hex.StartsWith("00a809832c28a58d")) { Assert.Contains("PROCEED DIRECT TO TUSIN", r.Summary); Assert.Contains("messageIdNumber: 5", all); }
        if (hex.StartsWith("00a809832c288554")) Assert.Contains("PROCEED DIRECT TO MIKOV", r.Summary);
        if (hex.StartsWith("00a8196330")) Assert.Contains("CURRENT ATC UNIT LKAA,PRAHA RADAR,CENTER", all);
        if (hex.StartsWith("00a808165")) { Assert.Contains("FL370", all); Assert.Contains("DUE TO AIRCRAFT PERFORMANCE", r.Summary); }
    }

    // ---- the whole chain on a synthetic burst: modulation -> receiver -> AVLC -> X.25 -> CLNP -> transport -> ATN -> CPDLC (the CPDLC bytes are a real published message) ----

    [Fact] public void FullChain_AtnCpdlcInsideX25ClnpCotp_ThroughTheReceiver()
    {
        var atn = Convert.FromHexString("00a809832c28a58d467a10128254ab4e4ce20059583900");
        // transport: DT TPDU (length 2, code F0, last unit), then the user data
        var cotp = new byte[] { 0x02, 0xF0, 0x80 }.Concat(atn).ToArray();
        // compressed CLNP data PDU: type 1 (segmentation permitted), priority 0xE, lifetime, flags, local reference, PDU id
        var clnp = new byte[] { 0x1E, 0x28, 0xF6, 0x40, 0x00, 0x07 }.Concat(cotp).ToArray();
        // X.25 modulo 8 data packet, logical channel 0xBFF, sequence numbers 0
        var x25 = new byte[] { 0x1B, 0xFF, 0x00 }.Concat(clnp).ToArray();
        var frame = new List<byte>(); frame.AddRange(Address(0x42432C, 1, 0)); frame.AddRange(Address(0x2B86F7, 4, 0)); frame.Add(0x00); frame.AddRange(x25);
        // (the two addresses are swapped here: destination aircraft, source ground station, as in a ground to air message)
        var got = Receive(VdlCrc.AppendFcs(frame.ToArray()), 120);
        var ok = got.FirstOrDefault(g => g.CrcOk); Assert.NotNull(ok);
        var m = VdlAvlc.Parse(ok!.Octets, DateTime.Now, 136.975)!;
        Assert.Equal(VdlKind.Cpdlc, m.Kind); Assert.Contains("PROCEED DIRECT TO TUSIN", m.Command); Assert.Equal("2B86F7", m.SourceAddress); Assert.Equal("Ground station", m.SourceType);
    }

    [Fact] public void Robustness_RandomBytes_NeverThrow()
    {
        var rnd = new Random(5);
        for (var i = 0; i < 3000; i++)
        {
            var b = new byte[rnd.Next(1, 120)]; rnd.NextBytes(b);
            VdlAvlc.Parse(b, DateTime.Now, 136.975);
            if (b.Length > 12) { b[8] = (byte)(rnd.Next(2) == 0 ? 0x00 : 0x02); VdlAvlc.Parse(b, DateTime.Now, 136.975); }
            AtnUlcs.Parse(b, rnd.Next(2) == 0);
            VdlNetwork.Parse(b, 1, 2, rnd.Next(2) == 0, DateTime.Now);
        }
        for (var i = 0; i < 500; i++)
        {
            var hex = new string(Enumerable.Range(0, rnd.Next(10, 80)).Select(_ => "0123456789ABCDEF"[rnd.Next(16)]).ToArray());
            Arinc622.Parse("/ABCDEFG.AT1.N12345" + hex, rnd.Next(2) == 0); Arinc622.Parse("#M1B/B6 ABCDEFG.ADS.N12345" + hex, false);
        }
    }

    // every distinct frame of the real recording (cut at 70 octets by the bench: the tail may be missing, so only "does not throw" and the readable parts are checked)
    private static readonly string[] RealFrames =
    {
        "14420C58507800B702FFFF0132AE4CCEAD52D0C11551B03102D338B6C1D3CBB0B6B9B08318A57F",
        "14420C58507800B7061BFFA1",
        "14420C58507800B7081BFFA81E28F640000A85001E0400000003000000062004FB342933BC4A66F1BCE7E9BBAE29B7FE",
        "14420C58507800B72A1BFFAA821E010004FFFF000014470027415341530047806D000100000000000100",
        "14420C58507800B72C1BFFE1",
        "14420C58507800B74A1BFFA1",
        "14420C58507800B74E1BFFE41E28F640000885001E0400000003000000032003A3C08F70522504AD4341D3B828F361C8",
        "14420C58507800B7641BFF401E28F640000685003E01000000010000000120042E773770602628818624629EF24152F50103840BB80B470027415341530047806D01010E",
        "14420C58507800B786FFFF0132AE4CCEAD52D0C115D3C13202D33837C1D3CBB0B6B9B0B045323131B5B9B338328357497F",
        "14420C58507800B7C01BFF21",
        "14420C58507800B7C21BFF61",
        "14420C58527800B7ADC1E001",
        "945846E89026086522FFFF0132AE46ADC743C2C71532543702CDB0B6C1C146B0B0B0B0D645522FB0B3382FC23734372FCD0D8AD343C82FC14652B63734382F4C46D0C72F",
        "945846E89026086564FFFF0132AE46ADC743C2C7C8DF7F3802D33131C1C146B0B0B0B083864F7F",
        "94AC48E810888A4B22FFFF0132AEC8C2AD494A5715C2B9B902CDB0B6C14C58B03732CB2F45C8C1CDAE5449322FB034B045C8C1CDC1434646C183B0327F",
        "94AC48E810888A4B64FFFF0132AEC8C2AD494A57D0DF7FB002D331B3C14C58B03732CB8352407F",
        "94AC681894AC68197D00000000000000155351000230305853",
        "94B008EC50742A8300FFFF0132AE5443AD4A52C11551B0B902D33237C154CB31B9B53283B9BC7F",
        "F218000294AC481920FFFF0132AE43CEAD524F46B0DF7FCE838BDA7F",
        "F218000296AC4819BF828000140109383838353A3139393302020001030320A488F00025000156010101030102040120C1044C535A48C406534954000001C50494000000",
        "F2FEFEFE94AC4819AF828000140109383838353A3139393302020001030320A488F0001F000156040120C1044C535A48C406534954000001C50494000000C8031DB056",
        "F2FEFEFE94AC48E9AF828000140109383838353A3139393302020001030320A488F0001F000156040120C1044C535A48C406000000000000C50494000000C8031DB056"
    };

    [Fact] public void RealRecordingFrames_AllParse_AndAcarsIsRead()
    {
        var acars = 0;
        foreach (var h in RealFrames)
        {
            var m = VdlAvlc.Parse(Convert.FromHexString(h.Length % 2 == 0 ? h : h[..^1]), DateTime.Now, 136.975);
            Assert.NotNull(m); _out.WriteLine(m!.Kind + " " + m.SourceType + " " + m.SourceAddress + " -> " + m.DestinationAddress + " " + m.Command + (m.Acars != null ? "  [" + m.Acars.Registration + " " + m.Acars.Label + " " + System.Text.RegularExpressions.Regex.Replace(m.Acars.Text, "[\r\n]", " ") + "]" : ""));
            if (m.Acars != null) { acars++; Assert.Matches("^[A-Z0-9-]+$", m.Acars.Registration); }
        }
        Assert.True(acars >= 4);
    }

    // ---- the engine front end: a burst at 42 kS/s is raised to 1.05 MS/s, shifted 200 kHz, noise added, quantised to 8 bit like the dongle, then brought back with the same filters the engine uses ----

    [Theory] [InlineData(0.0, 0.0)] [InlineData(0.0, 3000.0)] [InlineData(0.05, 0.0)] [InlineData(0.2, 0.0)]
    public void EngineFrontEnd_8BitDongleSignal_WithNoiseAndOffset(double noise, double carrierErrorHz)
    {
        var f = AcarsFrame("EIDEE", "H1", '3', "M01AEI1234POSITION TEST FRONT END");
        var bb = Transmit(HdlcBits(VdlCrc.AppendFcs(f)), carrierErrorHz, 42000);
        var pad = new Complex[20000]; var sig = pad.Concat(bb).Concat(pad).ToArray();
        const int up = 25; var rate = 42000 * up; var offsetHz = 200000.0; var rnd = new Random(3);
        var iq = new byte[sig.Length * up * 2]; var k = 0;
        for (var n = 0; n < sig.Length * up; n++)
        {
            var c = sig[n / up] * Complex.FromPolarCoordinates(0.25, 2 * Math.PI * offsetHz * n / rate);
            double G() { double a = 1 - rnd.NextDouble(), b = rnd.NextDouble(); return Math.Sqrt(-2 * Math.Log(a)) * Math.Cos(2 * Math.PI * b); }
            var i = c.Real + noise * G() * 0.25 * 3; var q = c.Imaginary + noise * G() * 0.25 * 3;
            iq[k++] = (byte)Math.Clamp((int)Math.Round(127.5 + 127 * i), 0, 255); iq[k++] = (byte)Math.Clamp((int)Math.Round(127.5 + 127 * q), 0, 255);
        }
        var down = new SDRCrew.Web.Services.Dsp.ChannelDownconverter(rate, offsetHz, boxcar: up, firDecimation: 1, cutoffHz: 9000, taps: 63);
        var rxs = new[] { new VdlReceiver(42000, 0.6, true), new VdlReceiver(42000, 0.6, false) }; var found = new List<VdlFrame>();
        foreach (var rx in rxs) rx.BurstReceived += b => found.AddRange(b.Frames.Where(x => x.CrcOk));
        var buf = new byte[65536]; var re = new float[40000]; var im = new float[40000];
        for (var at = 0; at + buf.Length <= iq.Length; at += buf.Length)
        {
            Array.Copy(iq, at, buf, 0, buf.Length); var m = down.Process(buf, buf.Length / 2, re, im);
            foreach (var rx in rxs) rx.Process(re.AsSpan(0, m), im.AsSpan(0, m));
        }
        Assert.Contains(found, g => g.Octets.SequenceEqual(f));
    }

    // ---- the engine itself, against an rtl_tcp stand-in that sends the 8 bit IQ of a burst on one of the configured channels ----

    [Fact] public async System.Threading.Tasks.Task Engine_EndToEnd_WithFakeRtlTcpServer()
    {
        var engine = new VdlEngine();
        var channels = VdlEngine.ChannelsFor(engine.SettingsStore.Load());
        var (oversample, center) = VdlEngine.PlanFor(channels);
        var channelMhz = channels[channels.Count / 2]; var rate = 105000 * oversample; var up = rate / 42000; var offsetHz = channelMhz * 1e6 - center;
        var f = AcarsFrame("EIDEE", "H1", '3', "M01AEI1234POSITION FROM THE ENGINE TEST");
        var bb = Transmit(HdlcBits(VdlCrc.AppendFcs(f)), 0, 42000); var pad = new Complex[30000]; var sig = pad.Concat(bb).Concat(pad).ToArray();
        var iq = new byte[sig.Length * up * 2]; var k = 0;
        for (var n = 0; n < sig.Length * up; n++)
        {
            var c = sig[n / up] * Complex.FromPolarCoordinates(0.25, 2 * Math.PI * offsetHz * n / rate);
            iq[k++] = (byte)Math.Clamp((int)Math.Round(127.5 + 127 * c.Real), 0, 255); iq[k++] = (byte)Math.Clamp((int)Math.Round(127.5 + 127 * c.Imaginary), 0, 255);
        }
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var commands = new List<byte>();
        var server = System.Threading.Tasks.Task.Run(async () =>
        {
            using var cl = await listener.AcceptTcpClientAsync(); var st = cl.GetStream();
            await st.WriteAsync(new byte[] { (byte)'R', (byte)'T', (byte)'L', (byte)'0', 0, 0, 0, 5, 0, 0, 0, 29 });
            _ = System.Threading.Tasks.Task.Run(async () => { var b = new byte[5]; try { while (await st.ReadAsync(b) > 0) lock (commands) commands.AddRange(b); } catch { } });
            for (var at = 0; at < iq.Length; at += 65536) await st.WriteAsync(iq.AsMemory(at, Math.Min(65536, iq.Length - at)));
            await System.Threading.Tasks.Task.Delay(1500);
        });
        VdlEngine.ConnectorForTests = async _ => { var c = new System.Net.Sockets.TcpClient(); await c.ConnectAsync(System.Net.IPAddress.Loopback, port); c.NoDelay = true; var h = new byte[12]; var got = 0; while (got < 12) got += await c.GetStream().ReadAsync(h.AsMemory(got)); return c; };
        try
        {
            var tcs = new System.Threading.Tasks.TaskCompletionSource<VdlMessage>();
            engine.MessageDecoded += m => { if (m.Acars?.Registration == "EIDEE") tcs.TrySetResult(m); };
            await engine.StartAsync(0);
            var done = await System.Threading.Tasks.Task.WhenAny(tcs.Task, System.Threading.Tasks.Task.Delay(30000));
            Assert.Same(tcs.Task, done);
            var msg = await tcs.Task;
            Assert.Equal("H1", msg.Acars!.Label); Assert.Contains("POSITION FROM THE ENGINE TEST", msg.Acars.Text); Assert.Equal(channelMhz, msg.FrequencyMHz, 3);
            Assert.True(engine.MessagesDecoded >= 1);
            lock (commands) Assert.True(commands.Count >= 5 * 4);           // sample rate, gain, agc, direct sampling, ppm, frequency were sent
        }
        finally { engine.Stop(); VdlEngine.ConnectorForTests = null; listener.Stop(); }
    }
}
