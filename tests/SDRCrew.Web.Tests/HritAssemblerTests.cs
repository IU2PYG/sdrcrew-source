using System.Collections.Generic;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

public class HritAssemblerTests
{
    // CCSDS packet of an LRIT file: every packet ends with its own CRC, which must not end up in the file
    private static byte[] Packet(int flags, int seq, byte[] body)
    {
        var p = new List<byte> { 0x00, 0x20, (byte)((flags << 6) | (seq >> 8)), (byte)seq, (byte)((body.Length + 1) >> 8), (byte)(body.Length + 1) };
        p.AddRange(body); p.Add(0xEE); p.Add(0xDD);
        return p.ToArray();
    }

    [Fact]
    public void FileAcrossPacketsKeepsEveryByte()
    {
        var file = Enumerable.Range(0, 300).Select(i => (byte)(i * 7 + 3)).ToArray();
        var first = new byte[] { 0x00, 0x05 }.Concat(file.Take(100)).ToArray();       // file counter, then the file
        var stream = Packet(1, 0, first).Concat(Packet(0, 1, file.Skip(100).Take(100).ToArray())).Concat(Packet(2, 2, file.Skip(200).ToArray())).ToArray();
        var frame = new byte[892]; frame[1] = 1;
        stream.CopyTo(frame, 8);
        for (var i = 8 + stream.Length; i < frame.Length; i++) frame[i] = 0;
        var asm = new HritAssembler(); HritAssembler.LritFile? got = null; asm.OnFile = f => got = f;
        asm.PushVcdu(frame);
        Assert.NotNull(got);
        Assert.Equal(5, got!.FileCounter);
        Assert.Equal(file, got.Bytes);
    }
}
