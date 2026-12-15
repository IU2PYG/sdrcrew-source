using System;
using System.Collections.Generic;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class NoaaHirsCalibrationTests
    {
        // word of channel 8 (index 7) is the 11th of the element; all words get the same count here
        private static NoaaHirsCalibration.Line MakeLine(int index, Func<int, int> count, double sdNoise, int prtCount = -2540)
        {
            var l = new NoaaHirsCalibration.Line { Index = index, Prt = new double[] { prtCount, prtCount, prtCount, prtCount } };
            for (var k = 0; k < 56; k++)
            {
                var v = new int[20]; for (var w = 0; w < 20; w++) v[w] = count(k) + (int)(sdNoise * ((k * 7 + w) % 5 - 2)); l.Views[k] = v; l.Valid[k] = true;
            }
            return l;
        }

        private static List<NoaaHirsCalibration.Line> Pass()
        {
            var lines = new List<NoaaHirsCalibration.Line>();
            for (var i = 0; i < 30; i++)
                lines.Add(i == 10 ? MakeLine(i, _ => 120, 2) : i == 11 ? MakeLine(i, _ => -970, 2) : MakeLine(i, k => -300 - 8 * (k % 20) - 3 * i, 90));
            return lines;
        }

        [Fact]
        public void LineTimeIsTheMedianSoOneDamagedTimeCodeDoesNotMatter()
        {
            var l = new NoaaHirsCalibration.Line(); var t0 = new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);
            for (var k = 0; k < 20; k++) l.Offsets.Add(t0.AddMilliseconds(k % 3));
            l.Offsets.Add(t0.AddHours(5));                                   // a wild time code
            Assert.InRange((NoaaHirsCalibration.LineTime(l)!.Value - t0).TotalMilliseconds, 0, 2);
            Assert.Null(NoaaHirsCalibration.LineTime(new NoaaHirsCalibration.Line()));
        }

        [Fact]
        public void PrtCountSeenOnARealPassGivesAboutTheWarmTargetTemperature()
        {
            Assert.InRange(NoaaHirsCalibration.PrtKelvin(0, -2544), 283, 286);
        }

        [Fact]
        public void BlackbodyRoundTripKeepsTheTemperature()
        {
            var r = NoaaHirsCalibration.Planck(250, 899.46);
            Assert.Equal(250, NoaaHirsCalibration.Kelvin(r, 899.46), 6);
        }

        [Fact]
        public void TheTwoConstantLinesAreTakenForTheCycleAndTheHigherCountsAreSpace()
        {
            var cycles = NoaaHirsCalibration.Cycles(Pass());
            var c = Assert.Single(cycles);
            Assert.Equal(10, c.SpaceLine); Assert.Equal(11, c.WarmLine);
            Assert.InRange(c.WarmKelvin, 283, 286);
        }

        [Fact]
        public void TheWarmTargetCountsGiveTheTargetTemperatureAndTheSpaceCountsGiveAColdScene()
        {
            var lines = Pass(); var cycles = NoaaHirsCalibration.Cycles(lines);
            lines[20] = MakeLine(20, _ => -970, 2); lines[21] = MakeLine(21, _ => 120, 2);
            var tb = NoaaHirsCalibration.Calibrate(lines, cycles)!;
            Assert.Null(tb[10]); Assert.Null(tb[11]);
            Assert.InRange(tb[20][7][5], 283, 286.5);
            Assert.True(tb[21][7][5] < 130);
        }

        [Fact]
        public void WithoutAnyCycleThereIsNothingToCalibrate()
        {
            var lines = Enumerable.Range(0, 30).Select(i => MakeLine(i, k => -300 - 8 * (k % 20), 90)).ToList();
            Assert.Empty(NoaaHirsCalibration.Cycles(lines));
            Assert.Null(NoaaHirsCalibration.Calibrate(lines, new List<NoaaHirsCalibration.Cycle>()));
        }

        [Fact]
        public void Noaa18ThermometersGiveRoomTemperatureAtTheSameCounts()
        {
            for (var k = 0; k < 5; k++) Assert.InRange(NoaaHirsCalibration.PrtKelvin(k, -2540, NoaaHirsCalibration.Noaa18), 280, 290);
        }
    }
}
