using SDRCrew.Web.Services;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class ReceiverFloorTests
    {
        [Fact]
        public void FloorInA25kHzChannelIsAboutMinus65()
            => Assert.InRange(ReceiverFloor.FloorDbfs(25_000, 2_048_000), -65.5, -64);

        [Fact]
        public void ALevelAtTheFloorIsALimitNotASignal()
        {
            var floor = ReceiverFloor.FloorDbfs(25_000, 2_048_000);
            var net = ReceiverFloor.NetDbfs(0, floor + 0.5, 25_000, 2_048_000, out var atLimit);
            Assert.True(atLimit);
            Assert.Equal(floor - 3.01, net, 1);
        }

        [Fact]
        public void TheLimitDoesNotDependOnHowMuchNoiseWasMeasuredAtTheFloor()
        {
            var floor = ReceiverFloor.FloorDbfs(25_000, 2_048_000);
            var a = ReceiverFloor.NetDbfs(0, floor - 1, 25_000, 2_048_000, out _);
            var b = ReceiverFloor.NetDbfs(0, floor + 1, 25_000, 2_048_000, out _);
            Assert.Equal(a, b, 6);
        }

        [Fact]
        public void AStrongSignalIsBarelyChanged()
        {
            var net = ReceiverFloor.NetDbfs(0, -30, 25_000, 2_048_000, out var atLimit);
            Assert.False(atLimit);
            Assert.Equal(-30, net, 1);
        }

        [Fact]
        public void TheValueJoinsUpAtTheEdgeOfTheLimit()
        {
            var floor = ReceiverFloor.FloorDbfs(25_000, 2_048_000);
            var below = ReceiverFloor.NetDbfs(0, floor + 1.7, 25_000, 2_048_000, out var l1);
            var above = ReceiverFloor.NetDbfs(0, floor + 1.9, 25_000, 2_048_000, out var l2);
            Assert.True(l1); Assert.False(l2);
            Assert.InRange(above - below, 0, 0.6);
        }

        [Theory]
        [InlineData(60)]    // a recording
        [InlineData(92)]    // HackRF
        [InlineData(100)]   // SoapySDR (Airspy...)
        [InlineData(-1)]
        public void OtherReceiversAreNotTouched(int device)
        {
            var net = ReceiverFloor.NetDbfs(device, -65, 25_000, 2_048_000, out var atLimit);
            Assert.False(atLimit); Assert.Equal(-65, net);
        }

        [Fact]
        public void TheEmptyChannelAtZeroGainIsALimitAndAtMaxGainAMeasurement()
        {
            // the hub meter's own readings at 430 MHz, 25 kHz channel: -66.6 dBFS at 0 dB gain (the converter's floor), -50.2 dBFS at 49.6 dB
            ReceiverFloor.NetDbfs(0, -66.6, 25_000, 2_048_000, out var atZero);
            var net = ReceiverFloor.NetDbfs(0, -50.2, 25_000, 2_048_000, out var atMax);
            Assert.True(atZero);       // shown as "<": nothing below that can be seen at 0 dB gain
            Assert.False(atMax);
            Assert.Equal(-50.2, net, 0);
        }
    }
}
