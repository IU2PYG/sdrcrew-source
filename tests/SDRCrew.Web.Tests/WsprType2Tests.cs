using SDRCrew.Web.Services.Wspr;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class WsprType2Tests
    {
        [Theory]
        [InlineData("PJ4/K1ABC", 37)]
        [InlineData("DL/IU2PYG", 30)]
        [InlineData("1/W1AW", 43)]
        [InlineData("K1ABC/7", 23)]
        [InlineData("K1ABC/P", 10)]
        [InlineData("IU2PYG/12", 33)]
        public void Type2RoundTrips(string call, int power)
        {
            var bits = WsprType2.Pack(call, power)!.Value;
            Assert.False(WsprCodec.Unpack(bits, out _, out _, out _));
            Assert.False(WsprType3.Unpack(bits, out _, out _, out _));
            Assert.True(WsprType2.Unpack(bits, out var c, out var p));
            Assert.Equal(call, c); Assert.Equal(power, p);
        }

        [Fact]
        public void Type1IsNotTakenForType2()
        {
            Assert.False(WsprType2.Unpack(WsprCodec.Pack("IU2PYG", "JN45", 37)!.Value, out _, out _));
            Assert.False(WsprType2.Unpack(WsprType3.Pack("K1ABC", "FN42AB", 37)!.Value, out _, out _));
        }

        [Fact]
        public void Type2IsDecodedFromAudioAndFeedsTheHashTable()
        {
            WsprType3.Forget();
            var bits = WsprType2.Pack("PJ4/K1ABC", 37)!.Value;
            var info = new byte[WsprCodec.InfoBits]; for (var i = 0; i < WsprCodec.MessageBits; i++) info[i] = (byte)((bits >> (WsprCodec.MessageBits - 1 - i)) & 1);
            var res = new WsprDecoder().Decode(WsprNativeTests.Synth("", "", 0, 1500, 5, 21, tonesOverride: WsprCodec.TonesFromInfo(info)));
            Assert.Contains(res, r => r.Text == "PJ4/K1ABC 37");
            Assert.Equal("PJ4/K1ABC", WsprType3.Lookup(WsprType3.CallHash("PJ4/K1ABC")));
        }
    }
}
