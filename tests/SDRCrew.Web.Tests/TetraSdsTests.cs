using SDRCrew.Web.Services.Tetra.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

// SDS (short data service) written from EN 300 392-2: the PDUs are built bit by bit here from the tables of the specification, then read back through MAC reassembly, LLC, MLE, CMCE and SDS-TL.
// No real recording with SDS was available (see ROADMAP_TETRA_NATIVO.md): these tests prove the code follows the tables, not that it matches a live network.
public class TetraSdsTests
{
    private sealed class W
    {
        public readonly List<byte> B = new();
        public W Put(long v, int n) { for (var i = n - 1; i >= 0; i--) B.Add((byte)((v >> i) & 1)); return this; }
        public W Put(IEnumerable<byte> bits) { B.AddRange(bits); return this; }
        public byte[] ToArray() => B.ToArray();
    }

    // CMCE D-SDS-DATA with a length indicator and user defined data-4 (SDTI 3)
    private static byte[] DSdsData(long calling, byte[] userData4) =>
        new W().Put(15, 5).Put(1, 2).Put(calling, 24).Put(3, 2).Put(userData4.Length, 11).Put(userData4).Put(0, 1).ToArray();

    private static byte[] SimpleText(string text) => new W().Put(0x02, 8).Put(0, 1).Put(0, 7).Put(TetraSds.EncodeGsm7(text)).ToArray();
    private static byte[] TextSdsTl(string text, int reference) => new W().Put(0x82, 8).Put(0, 4).Put(0, 2).Put(0, 1).Put(0, 1).Put(reference, 8).Put(0, 1).Put(0, 7).Put(TetraSds.EncodeGsm7(text)).ToArray();

    // TM-SDU = LLC (BL-UDATA) + MLE protocol discriminator CMCE + CMCE PDU
    private static byte[] Sdu(byte[] cmce) => new W().Put(2, 4).Put(2, 3).Put(cmce).ToArray();

    // a MAC-RESOURCE PDU (address type SSI, no power control / slot granting / channel allocation) that ends on an octet boundary with fill bits when needed
    private static byte[] Resource(long ssi, byte[] sdu, int blockBits, int encryption = 0)
    {
        var headerBits = 2 + 1 + 1 + 2 + 1 + 6 + 3 + 24 + 3;
        var total = headerBits + sdu.Length; var octets = (total + 7) / 8; if (octets > 18) octets = 18 + 2 * ((octets - 18 + 1) / 2);
        var li = octets <= 18 ? octets : 18 + (octets - 18) / 2;
        var pduBits = octets * 8; var fill = total < pduBits;
        var w = new W().Put(0, 2).Put(fill ? 1 : 0, 1).Put(0, 1).Put(encryption, 2).Put(0, 1).Put(li, 6).Put(1, 3).Put(ssi, 24).Put(0, 3).Put(sdu);
        if (fill) { w.Put(1, 1); while (w.B.Count < pduBits) w.B.Add(0); }
        while (w.B.Count < blockBits) w.B.Add(0);
        return w.ToArray();
    }

    private static List<TetraSdsData> Receive(params byte[][] blocks)
    {
        var rx = new TetraMacProcessor(); var got = new List<TetraSdsData>();
        rx.SduReceived += (sdu, head) =>
        {
            var l3 = TetraMle.Layer3(sdu); if (l3 is { discriminator: 2 } && TetraSds.ParseCmce(l3.Value.rest, head.Ssi, head.Encrypted) is { } s) got.Add(s);
        };
        foreach (var b in blocks) rx.Process(b, 1);
        return got;
    }

    [Fact] public void SimpleTextMessage_InOneFullBlock()
    {
        var m = Assert.Single(Receive(Resource(1005685, Sdu(DSdsData(100601, SimpleText("Ciao Juri, 73 de IU2PYG"))), 268)));
        Assert.Equal("text", m.Kind); Assert.Equal("Ciao Juri, 73 de IU2PYG", m.Text); Assert.Equal(100601, m.CallingSsi); Assert.Equal(1005685, m.AddressedSsi); Assert.Equal(2, m.ProtocolId);
    }

    [Fact] public void TextMessageWithSdsTl_HasReference()
    {
        var m = Assert.Single(Receive(Resource(7, Sdu(DSdsData(42, TextSdsTl("Rientro alla base: ore 18:30 @ £5", 77))), 268)));
        Assert.Equal("Rientro alla base: ore 18:30 @ £5", m.Text); Assert.Equal(77, m.MessageReference); Assert.Equal(0x82, m.ProtocolId);
    }

    [Fact] public void LongMessage_IsReassembledFromFragments()
    {
        var text = "Messaggio lungo di prova: " + string.Concat(Enumerable.Repeat("0123456789 ", 6)) + "fine.";
        var sdu = Sdu(DSdsData(555, SimpleText(text)));
        // block 1: MAC-RESOURCE announcing fragmentation (length indication 63), as much of the TM-SDU as fits in a half slot (124 bits)
        var head = new W().Put(0, 2).Put(0, 1).Put(0, 1).Put(0, 2).Put(0, 1).Put(63, 6).Put(1, 3).Put(900, 24).Put(0, 3).ToArray();
        var first = head.Concat(sdu.Take(124 - head.Length)).ToArray();
        var rest = sdu.Skip(124 - head.Length).ToList(); var blocks = new List<byte[]> { first };
        while (rest.Count > 124 - 4 - 40)       // MAC-FRAG: 4 header bits, rest of the block is payload (here 120 bits)
        {
            var piece = rest.Take(120).ToList(); rest.RemoveRange(0, piece.Count);
            blocks.Add(new W().Put(1, 2).Put(0, 1).Put(0, 1).Put(piece).ToArray());
            if (rest.Count <= 80) break;
        }
        // MAC-END: type 01, subtype 1, fill, position of grant, length indication, slot granting flag, channel allocation flag, then the last part of the TM-SDU
        var endHeader = 2 + 1 + 1 + 1 + 6 + 1 + 1;
        var total = endHeader + rest.Count; var octets = (total + 7) / 8; var fill = total < octets * 8;
        var end = new W().Put(1, 2).Put(1, 1).Put(fill ? 1 : 0, 1).Put(0, 1).Put(octets, 6).Put(0, 1).Put(0, 1).Put(rest);
        if (fill) { end.Put(1, 1); while (end.B.Count < octets * 8) end.B.Add(0); }
        while (end.B.Count < 124) end.B.Add(0);
        blocks.Add(end.ToArray());
        var m = Assert.Single(Receive(blocks.ToArray()));
        Assert.Equal(text, m.Text); Assert.Equal(555, m.CallingSsi); Assert.Equal(900, m.AddressedSsi);
    }

    [Fact] public void EncryptedMessage_IsNeverInterpreted()
    {
        Assert.Empty(Receive(Resource(1, Sdu(DSdsData(2, SimpleText("secret"))), 268, encryption: 2)).Where(s => s.Text != null));
    }

    [Fact] public void StatusMessage_IsRead()
    {
        var cmce = new W().Put(8, 5).Put(1, 2).Put(31337, 24).Put(0x8003, 16).Put(0, 1).ToArray();
        var m = Assert.Single(Receive(Resource(5, Sdu(cmce), 124)));
        Assert.Equal("status", m.Kind); Assert.Equal(31337, m.CallingSsi); Assert.Equal("status 0x8003", m.Text);
    }

    // positions: the short location report of the Location Information Protocol (ETSI TS 100 392-18-1 clause 6.2.1), built from the field widths and scale factors of that table
    [Fact] public void ShortLocationReport_GivesPositionSpeedAndHeading()
    {
        // 45.4642 N 9.1900 E (Milan), speed code 30 (30.2 km/h), direction code 4 (90 degrees), position error "less than 20 m"
        var report = TetraSds.EncodeShortLocationReport(45.4642, 9.1900, speedCode: 30, directionCode: 4, positionError: 1);
        var m = Assert.Single(Receive(Resource(77, Sdu(DSdsData(4242, report)), 268)));
        Assert.Equal("location", m.Kind); Assert.Equal(4242, m.CallingSsi);
        var p = Assert.IsType<TetraPosition>(m.Position);
        Assert.Equal(45.4642, p.Latitude, 4); Assert.Equal(9.1900, p.Longitude, 4);
        Assert.Equal(30.2, p.SpeedKmh!.Value, 0); Assert.Equal(90.0, p.HeadingDegrees!.Value, 3); Assert.Equal("< 20 m", p.Accuracy); Assert.Equal(0, p.TimeElapsed);
    }

    [Fact] public void ShortLocationReport_SouthWest_UsesTwosComplement_AndUnknownSpeedAndDirectionAreNull()
    {
        var report = TetraSds.EncodeShortLocationReport(-33.8688, -70.6693, speedCode: 127, directionCode: 15, positionError: 7, timeElapsed: 1);
        var m = Assert.Single(Receive(Resource(5, Sdu(DSdsData(9, report)), 268)));
        var p = Assert.IsType<TetraPosition>(m.Position);
        Assert.Equal(-33.8688, p.Latitude, 4); Assert.Equal(-70.6693, p.Longitude, 4);
        Assert.Null(p.SpeedKmh); Assert.Null(p.HeadingDegrees); Assert.Equal(1, p.TimeElapsed);
    }

    // the long location messages (clause 6.2.2 / 6.2.16): bits built by hand from the tables, one byte per bit
    private static byte[] Bits(params (long v, int n)[] fields)
    {
        var bits = new System.Collections.Generic.List<byte>();
        foreach (var (v, n) in fields) for (var i = n - 1; i >= 0; i--) bits.Add((byte)((v >> i) & 1));
        return bits.ToArray();
    }
    private static long Lon(double d) => (long)Math.Round(d * (1L << 25) / 360.0) & ((1L << 25) - 1);
    private static long Lat(double d) => (long)Math.Round(d * (1L << 24) / 180.0) & ((1L << 24) - 1);

    [Fact] public void ImmediateLocationRequest_FromTheControlRoom_IsDescribed_NotLeftUnread()
    {
        // the first 16 bits of a real message heard on a network: protocol 0x0A, PDU type 1, extension 1, request, report type starting with 1
        var msg = Bits((0x0A, 8), (1, 2), (1, 4), (0, 1), (2, 2), (0, 16));
        var m = Assert.Single(Receive(Resource(77, Sdu(DSdsData(1231400, msg)), 268)));
        Assert.Equal("location-request", m.Kind); Assert.Null(m.Position); Assert.False(string.IsNullOrEmpty(m.Text));
    }

    [Fact] public void LongLocationReport_Point_WithTimeElapsedAndHorizontalVelocity()
    {
        var msg = Bits((0x0A, 8), (1, 2), (3, 4), (1, 2), (1, 2), (1, 4), (Lon(12.4964), 25), (Lat(41.9028), 24), (1, 3), (30, 7), (0, 1), (0, 1));
        var m = Assert.Single(Receive(Resource(77, Sdu(DSdsData(555, msg)), 268)));
        var p = Assert.IsType<TetraPosition>(m.Position);
        Assert.Equal(41.9028, p.Latitude, 4); Assert.Equal(12.4964, p.Longitude, 4); Assert.Equal(1, p.TimeElapsed); Assert.Equal(30.2, p.SpeedKmh!.Value, 0);
    }

    [Fact] public void LongLocationReport_Circle_NoTime_NoVelocity()
    {
        var msg = Bits((0x0A, 8), (1, 2), (3, 4), (0, 2), (2, 4), (Lon(-70.6693), 25), (Lat(-33.8688), 24), (12, 6), (0, 3), (0, 1), (0, 1));
        var m = Assert.Single(Receive(Resource(77, Sdu(DSdsData(556, msg)), 268)));
        var p = Assert.IsType<TetraPosition>(m.Position);
        Assert.Equal(-33.8688, p.Latitude, 4); Assert.Equal(-70.6693, p.Longitude, 4); Assert.Null(p.SpeedKmh); Assert.Equal(3, p.TimeElapsed);
    }

    [Fact] public void LongLocationReport_NoShape_HasNoPosition()
    {
        var msg = Bits((0x0A, 8), (1, 2), (3, 4), (0, 2), (0, 4), (0, 3), (0, 1), (0, 1));
        var m = Assert.Single(Receive(Resource(77, Sdu(DSdsData(557, msg)), 268)));
        Assert.Null(m.Position);
    }

    [Fact] public void SpeedCodes_FollowTheSpecificationTable()
    {
        Assert.Equal(0.0, TetraSds.SpeedFromCode(0)); Assert.Equal(28.0, TetraSds.SpeedFromCode(28));
        Assert.Equal(29.1, TetraSds.SpeedFromCode(29)!.Value, 1); Assert.Equal(50.8, TetraSds.SpeedFromCode(44)!.Value, 0);
        Assert.Equal(1043.0, TetraSds.SpeedFromCode(126)); Assert.Null(TetraSds.SpeedFromCode(127));
    }

    [Fact] public void Gsm7_RoundTrip_AndCutMessages_DoNotThrow()
    {
        var bits = TetraSds.EncodeGsm7("Test àèìòù ÄÖÑÜ §¿ ¡Δ");
        Assert.Equal("Test àèìòù ÄÖÑÜ §¿ ¡Δ", TetraSds.DecodeText(0, bits));
        var block = Resource(1, Sdu(DSdsData(2, SimpleText("hello world"))), 268);
        for (var n = 20; n < 268; n += 11) Receive(block[..n]);
    }
}
