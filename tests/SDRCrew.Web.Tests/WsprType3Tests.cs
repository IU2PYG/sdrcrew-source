using System.Linq;
using SDRCrew.Web.Services.Wspr;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class WsprType3Tests
    {
        [Fact]
        public void HashMatchesTheLookup3ReferenceValues()
        {
            // the test vectors of Bob Jenkins' lookup3.c driver
            Assert.Equal(0xdeadbeefu, WsprType3.HashLittle(new byte[0], 0));
            var s = System.Text.Encoding.ASCII.GetBytes("Four score and seven years ago");
            Assert.Equal(0x17770551u, WsprType3.HashLittle(s, 0));
            Assert.Equal(0xcd628161u, WsprType3.HashLittle(s, 1));
        }

        [Fact]
        public void Type3RoundTrips()
        {
            var bits = WsprType3.Pack("K1ABC", "FK52UD", 37)!.Value;
            Assert.False(WsprCodec.Unpack(bits, out _, out _, out _));                 // not a type 1 message
            Assert.True(WsprType3.Unpack(bits, out var g, out var h, out var p));
            Assert.Equal("FK52UD", g); Assert.Equal(37, p); Assert.Equal(WsprType3.CallHash("K1ABC"), h);
            // a type 1 message is never taken for a type 3 one
            Assert.False(WsprType3.Unpack(WsprCodec.Pack("IU2PYG", "JN45", 37)!.Value, out _, out _, out _));
        }

        [Fact]
        public void Type3ResolvesTheCallsignHeardBefore()
        {
            WsprType3.Forget();
            var dec = new WsprDecoder();
            var first = dec.Decode(WsprNativeTests.Synth("K1ABC", "FN42", 37, 1480, 5, 11));
            Assert.Contains(first, r => r.Text == "K1ABC FN42 37");
            var bits = WsprType3.Pack("K1ABC", "FN42AB", 37)!.Value;
            var info = new byte[WsprCodec.InfoBits]; for (var i = 0; i < WsprCodec.MessageBits; i++) info[i] = (byte)((bits >> (WsprCodec.MessageBits - 1 - i)) & 1);
            var second = dec.Decode(WsprNativeTests.Synth("", "", 0, 1520, 5, 12, tonesOverride: WsprCodec.TonesFromInfo(info)));
            Assert.Contains(second, r => r.Text == "<K1ABC> FN42AB 37");
            WsprType3.Forget();
            var third = dec.Decode(WsprNativeTests.Synth("", "", 0, 1520, 5, 12, tonesOverride: WsprCodec.TonesFromInfo(info)));
            Assert.Contains(third, r => r.Text == "<...> FN42AB 37");
        }
    }
}
