using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SDRCrew.Web.Services.DigitalVoice.Native;
using Xunit;

namespace SDRCrew.Web.Tests;

public class DmrDataNativeTests
{
    private static byte[] Bits(IEnumerable<byte> bytes) => bytes.SelectMany(b => Enumerable.Range(0, 8).Select(i => (byte)((b >> (7 - i)) & 1))).ToArray();

    [Fact]
    public void Trellis_code_reads_back_the_data()
    {
        var data = Enumerable.Range(0, 18).Select(i => (byte)(i * 37 + 5)).ToArray();
        var bits = Bits(data); var state = 0; var dibits = new int[98];
        for (var t = 0; t < 49; t++)
        {
            var tribit = t < 48 ? bits[3 * t] << 2 | bits[3 * t + 1] << 1 | bits[3 * t + 2] : 0;
            var nibble = Array.IndexOf(DmrDataAssembler.TrellisPoint, DmrDataAssembler.TrellisNext[state * 8 + tribit]);
            dibits[2 * t] = nibble >> 2; dibits[2 * t + 1] = nibble & 3; state = tribit;
        }
        var air = new byte[196];
        for (var i = 0; i < 98; i++) { var d = dibits[DmrDataAssembler.TrellisInterleave[i]]; air[2 * i] = (byte)(d >> 1); air[2 * i + 1] = (byte)(d & 1); }

        Assert.Equal(data, DmrDataAssembler.ThreeQuarters(air));
    }

    [Fact]
    public void Motorola_text_message()
    {
        var text = Encoding.Unicode.GetBytes("Ciao da IU2");
        var payload = new List<byte> { 0, (byte)(4 + text.Length), 0xA0, 0x00, 0x8F, 0x04 };
        payload.AddRange(text);
        Assert.Equal("Ciao da IU2", DmrDataAssembler.Tms(payload.ToArray()));
    }

    [Fact]
    public void Motorola_position()
    {
        var lat = (uint)(45.5 / 90.0 * 2147483648.0); var lon = (int)(9.25 / 180.0 * 2147483648.0);
        var p = new List<byte> { 0x0D, 0x0D, 0x22, 0x01, 0x07, 0x66 };
        p.AddRange(new[] { (byte)(lat >> 24), (byte)(lat >> 16), (byte)(lat >> 8), (byte)lat, (byte)(lon >> 24), (byte)(lon >> 16), (byte)(lon >> 8), (byte)lon });
        Assert.Equal("45.50000, 9.25000", DmrDataAssembler.Lrrp(p.ToArray()));
    }

    [Theory, InlineData(0, 7), InlineData(1, 8), InlineData(3, 16)]
    public void Talker_alias_is_put_together(int format, int size)
    {
        const string name = "IU2ABC Mario";
        var bits = new List<int>();
        foreach (var c in name) for (var i = size - 1; i >= 0; i--) bits.Add((c >> i) & 1);
        var at = 0;
        byte Take(int count) { var v = 0; for (var i = 0; i < count; i++) v = v << 1 | (at < bits.Count ? bits[at++] : 0); return (byte)v; }
        var info = new DmrTalkerInfo(); string? line = null;
        for (var block = 0; block < 4 && line == null; block++)
        {
            var lc = new byte[9]; lc[0] = (byte)(4 + block);
            if (block == 0) { lc[2] = (byte)(format << 6 | name.Length << 1); if (size == 7) lc[2] |= Take(1); for (var i = 3; i < 9; i++) lc[i] = Take(8); }
            else for (var i = 2; i < 9; i++) lc[i] = Take(8);
            line = info.Add(1, lc);
        }
        Assert.Equal("Talker Alias: " + name, line);
    }

    [Fact]
    public void Position_in_the_voice_link_control()
    {
        var lon = (int)Math.Round(-70.5 / 360.0 * (1 << 25)) & 0x1FFFFFF; var lat = (int)Math.Round(-33.25 / 180.0 * (1 << 24)) & 0xFFFFFF;
        var lc = new byte[] { 8, 0, (byte)(lon >> 24), (byte)(lon >> 16), (byte)(lon >> 8), (byte)lon, (byte)(lat >> 16), (byte)(lat >> 8), (byte)lat };
        Assert.Equal("position: -33.25000, -70.50000", new DmrTalkerInfo().Add(1, lc));
    }

    [Theory, InlineData(true), InlineData(false)]
    public void A_whole_text_message_call(bool damaged)
    {
        var text = Encoding.Unicode.GetBytes("QSL 73 da IU2");
        var tms = new List<byte> { 0, (byte)(4 + text.Length), 0xA0, 0x00, 0x8F, 0x04 }; tms.AddRange(text);
        var udpLength = 8 + tms.Count;
        var ip = new List<byte> { 0x45, 0, 0, (byte)(20 + udpLength), 0, 1, 0, 0, 64, 17, 0, 0, 12, 0, 0, 1, 12, 0, 0, 2, 0x0F, 0xA7, 0x0F, 0xA7, 0, (byte)udpLength, 0, 0 };
        ip.AddRange(tms);
        var blocks = (ip.Count + 4 + 11) / 12; var pad = blocks * 12 - 4 - ip.Count;
        ip.AddRange(new byte[pad]);
        var crc = DmrDataAssembler.Crc32(ip.ToArray());
        ip.AddRange(new[] { (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc });
        if (damaged) ip[30] ^= 4;

        var header = new byte[12];
        header[0] = (byte)(0x02 | (pad & 0x10)); header[1] = (byte)(0x40 | (pad & 0x0F)); header[4] = 222; header[7] = 111; header[8] = (byte)(0x80 | blocks);
        var check = DmrCsbkCrc.Compute(header.AsSpan(0, 10)) ^ 0xCCCC; header[10] = (byte)(check >> 8); header[11] = (byte)check;

        var messages = new List<string>(); var assembler = new DmrDataAssembler(); assembler.MessageReceived += (_, m) => messages.Add(m);
        assembler.Burst(1, 6, DmrFec.BptcEncode(Bits(header)));
        for (var b = 0; b < blocks; b++) assembler.Burst(1, 7, DmrFec.BptcEncode(Bits(ip.Skip(12 * b).Take(12))));
        if (damaged) Assert.Empty(messages);
        else Assert.Equal("message 111 -> 222: QSL 73 da IU2", Assert.Single(messages));
    }
}
