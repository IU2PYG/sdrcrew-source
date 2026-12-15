using System;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class MhsCalibrationTests
    {
        private static void Put(byte[] b, int at, int v) { b[at] = (byte)(v >> 8); b[at + 1] = (byte)v; }

        private static byte[] Packet(int prt, int cold, int warm, int scene)
        {
            var b = new byte[MhsCalibration.PacketBytes];
            for (var k = 0; k < 5; k++) Put(b, 1225 + 2 * k, prt);
            Put(b, 1235, 3535); Put(b, 1237, 1523); Put(b, 1239, 218);
            for (var v = 0; v < 90; v++) for (var c = 0; c < 5; c++) Put(b, 49 + 12 * v + 2 * (c + 1), scene);
            for (var k = 0; k < 4; k++) for (var c = 0; c < 5; c++) { Put(b, 49 + 12 * (90 + k) + 2 * (c + 1), cold); Put(b, 49 + 12 * (94 + k) + 2 * (c + 1), warm); }
            return b;
        }

        [Fact]
        public void ReferenceChannelsGiveTheirResistances()
        {
            Assert.Equal(117.988, MhsCalibration.Ohms(3535, 3535, 1523, 218), 6);
            Assert.Equal(80.602, MhsCalibration.Ohms(218, 3535, 1523, 218), 6);
        }

        [Fact]
        public void PrtCountSeenOnARealPassGivesAboutRoomTemperature()
        {
            Assert.InRange(MhsCalibration.WarmKelvin(Packet(2409, 11000, 47000, 20000)), 285.0, 289.0);
        }

        [Fact]
        public void ColdAndWarmCountsGiveTheirReferenceTemperatures()
        {
            var tw = MhsCalibration.WarmKelvin(Packet(2409, 11000, 47000, 0));
            Assert.Equal(AmsuCalibration.CosmicK, MhsCalibration.Calibrate(Packet(2409, 11000, 47000, 11000))![2][10], 2);
            Assert.Equal(tw, MhsCalibration.Calibrate(Packet(2409, 11000, 47000, 47000))![4][80], 2);
        }

        [Fact]
        public void UnusablePacketsGiveNothing()
        {
            Assert.Null(MhsCalibration.Calibrate(Packet(2409, 20000, 20010, 20005)));
            Assert.Null(MhsCalibration.Calibrate(new byte[100]));
        }

        [Fact]
        public void MetopBReferencesGiveTheirResistances()
        {
            Assert.Equal(117.970, MhsCalibration.Ohms(3535, 3535, 1523, 218, MhsCalibration.MetopB.RefOhm), 6);
            Assert.Equal(80.594, MhsCalibration.Ohms(218, 3535, 1523, 218, MhsCalibration.MetopB.RefOhm), 6);
        }

        [Fact]
        public void AThermometerFarFromTheOthersIsDiscarded()
        {
            var p = Packet(2409, 11000, 47000, 20000); var good = MhsCalibration.WarmKelvin(p);
            Put(p, 1225 + 8, 400);       // fifth thermometer gives nonsense
            Assert.Equal(good, MhsCalibration.WarmKelvin(p), 1);
        }
    }
}
