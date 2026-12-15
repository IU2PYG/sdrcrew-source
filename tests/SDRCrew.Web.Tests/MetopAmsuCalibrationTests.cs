using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class MetopAmsuCalibrationTests
    {
        private static ushort W(int count) => (ushort)(count << 1);

        private static ushort[] A2(int prt, int cold, int warm, int scene)
        {
            var w = new ushort[MetopAmsuA.A2Words];
            for (var v = 0; v < 30; v++) { w[2 + 4 * v] = W(scene); w[3 + 4 * v] = W(scene); }
            for (var k = 0; k < 2; k++) { w[122 + 2 * k] = W(cold); w[123 + 2 * k] = W(cold); w[148 + 2 * k] = W(warm); w[149 + 2 * k] = W(warm); }
            for (var i = 0; i < 19; i++) w[126 + i] = W(prt);
            return w;
        }

        private static ushort[] A1(int prt, int cold, int warm, int scene)
        {
            var w = new ushort[MetopAmsuA.A1Words];
            for (var v = 0; v < 30; v++) for (var c = 0; c < 13; c++) w[4 + 17 * v + c] = W(scene);
            for (var c = 0; c < 13; c++) { w[514 + c] = W(cold); w[527 + c] = W(cold); w[590 + c] = W(warm); w[603 + c] = W(warm); }
            for (var i = 0; i < 45; i++) w[540 + i] = W(prt);
            return w;
        }

        [Fact]
        public void A2ColdAndWarmSceneGiveTheirReferenceTemperatures()
        {
            var cold = MetopAmsuCalibration.CalibrateA2(A2(22600, 10000, 14000, 10000))!;
            var warm = MetopAmsuCalibration.CalibrateA2(A2(22600, 10000, 14000, 14000))!;
            Assert.Equal(AmsuCalibration.CosmicK, cold[0][3], 2);
            Assert.InRange(warm[1][7], 290.0, 300.0);          // PRT count seen on a real MetOp-B pass gives about 295 K
        }

        [Fact]
        public void A1ColdAndWarmSceneGiveTheirReferenceTemperatures()
        {
            var cold = MetopAmsuCalibration.CalibrateA1(A1(20000, 10000, 14000, 10000))!;
            var warm = MetopAmsuCalibration.CalibrateA1(A1(20000, 10000, 14000, 14000))!;
            Assert.Equal(13, cold.Length);
            Assert.Equal(AmsuCalibration.CosmicK, cold[4][9], 2);
            Assert.InRange(warm[8][9], 270.0, 300.0);
        }

        [Fact]
        public void ChannelWithEqualColdAndWarmCountsIsLeftOut()
        {
            var w = A1(20000, 10000, 14000, 12000);
            for (var c = 0; c < 2; c++) w[514 + 12 + 13 * c] = w[590 + 12 + 13 * c] = W(12500);
            var res = MetopAmsuCalibration.CalibrateA1(w)!;
            Assert.Null(res[12]);
            Assert.NotNull(res[0]);
        }

        [Fact]
        public void WrongLengthGivesNothing()
        {
            Assert.Null(MetopAmsuCalibration.CalibrateA2(new ushort[10]));
            Assert.Null(MetopAmsuCalibration.CalibrateA1(new ushort[10]));
        }
    }
}
