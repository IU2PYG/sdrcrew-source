using System;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class AmsuCalibrationTests
    {
        private static void Put(byte[] b, int at, int data) { var w = data << 1; b[at] = (byte)(w >> 8); b[at + 1] = (byte)w; }

        private static byte[] Block(int prtCount, int cold, int warm, int scene)
        {
            var b = new byte[AmsuCalibration.BlockBytes];
            for (var k = 12; k < 19; k++) Put(b, 260 + 2 * k, prtCount);
            for (var ch = 0; ch < 2; ch++) { Put(b, 252 + 2 * ch, cold); Put(b, 256 + 2 * ch, cold); Put(b, 304 + 2 * ch, warm); Put(b, 308 + 2 * ch, warm); }
            for (var v = 0; v < AmsuCalibration.Views; v++) for (var ch = 0; ch < 2; ch++) Put(b, 12 + 8 * v + 2 * ch, scene);
            return b;
        }

        [Fact]
        public void PlanckInverseGivesBackTheTemperature()
        {
            foreach (var nu in new[] { 0.793856, 1.04738 })
                foreach (var t in new[] { 3.0, 150.0, 290.0 })
                    Assert.Equal(t, AmsuCalibration.BrightnessTemperature(AmsuCalibration.Planck(t, nu), nu), 6);
        }

        [Fact]
        public void WarmLoadIsAboutRoomTemperatureForTypicalPrtCounts()
        {
            var tw = AmsuCalibration.WarmKelvin(Block(20200, 10600, 13000, 12000));
            Assert.InRange(tw, 289.0, 292.0);      // the PRT polynomial of table D.6-16 on a count seen in a real NOAA-19 pass (about 20200)
        }

        [Fact]
        public void SceneCountsOfTheColdAndWarmViewsGiveTheirReferenceTemperatures()
        {
            var tw = AmsuCalibration.WarmKelvin(Block(20200, 10600, 13000, 0));
            var cold = AmsuCalibration.CalibrateNoaa19A2(Block(20200, 10600, 13000, 10600))!;
            var warm = AmsuCalibration.CalibrateNoaa19A2(Block(20200, 10600, 13000, 13000))!;
            var mid = AmsuCalibration.CalibrateNoaa19A2(Block(20200, 10600, 13000, 11800))!;
            Assert.Equal(AmsuCalibration.CosmicK, cold[0][5], 2);
            Assert.Equal(tw, warm[1][7], 2);
            Assert.InRange(mid[0][0], AmsuCalibration.CosmicK + 20, tw - 20);
        }

        [Fact]
        public void UnusableCalibrationCountsGiveNothing()
        {
            Assert.Null(AmsuCalibration.CalibrateNoaa19A2(Block(20200, 12000, 12010, 12005)));
            Assert.Null(AmsuCalibration.CalibrateNoaa19A2(new byte[10]));
        }

        private static byte[] A1Block(int prtCount, int cold, int warm, int scene)
        {
            var b = new byte[AmsuCalibration.A1BlockBytes];
            for (var k = 35; k < 45; k++) Put(b, 1088 + 2 * k, prtCount);
            for (var c = 0; c < 13; c++) { Put(b, 1036 + 2 * c, cold); Put(b, 1062 + 2 * c, cold); Put(b, 1188 + 2 * c, warm); Put(b, 1214 + 2 * c, warm); }
            for (var v = 0; v < 30; v++) for (var c = 0; c < 13; c++) Put(b, 16 + 34 * v + 2 * c, scene);
            return b;
        }

        [Fact]
        public void A1WarmLoadsAreAboutRoomTemperature()
        {
            var b = A1Block(20200, 10600, 13000, 12000);
            Assert.InRange(AmsuCalibration.WarmKelvinA1(b, false), 288.0, 293.0);
            Assert.InRange(AmsuCalibration.WarmKelvinA1(b, true), 288.0, 293.0);
        }

        [Fact]
        public void A1ColdAndWarmSceneCountsGiveTheirReferenceTemperatures()
        {
            var cold = AmsuCalibration.CalibrateNoaa19A1(A1Block(20200, 10600, 13000, 10600))!;
            var warm = AmsuCalibration.CalibrateNoaa19A1(A1Block(20200, 10600, 13000, 13000))!;
            Assert.Equal(13, cold.Length);
            foreach (var ch in cold) Assert.Equal(AmsuCalibration.CosmicK, ch[3], 2);
            Assert.Equal(AmsuCalibration.WarmKelvinA1(A1Block(20200, 10600, 13000, 0), false), warm[4][9], 2);     // channel 7 is on A1-1
            Assert.Equal(AmsuCalibration.WarmKelvinA1(A1Block(20200, 10600, 13000, 0), true), warm[5][9], 2);      // channel 8 is on A1-2
        }

        [Fact]
        public void A1UnusableBlockGivesNothing()
        {
            Assert.Null(AmsuCalibration.CalibrateNoaa19A1(A1Block(20200, 12000, 12010, 12005)));
            Assert.Null(AmsuCalibration.CalibrateNoaa19A1(new byte[100]));
        }
    }
}
