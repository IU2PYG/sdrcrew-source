using System;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests;

public class JpssAtmsCalibrationTests
{
    private static byte[] Science(bool sync, int angle, int ms, int count)
    {
        var p = new byte[62]; p[0] = (byte)(528 >> 8); p[1] = (byte)(528 & 0xFF);
        p[6] = 0x6E; p[7] = 0x00; p[8] = (byte)(ms >> 24); p[9] = (byte)(ms >> 16); p[10] = (byte)(ms >> 8); p[11] = (byte)ms;
        p[14] = (byte)(angle >> 8); p[15] = (byte)angle; if (sync) p[16] = 0x80;
        for (var c = 0; c < 22; c++) { p[18 + 2 * c] = (byte)((count + c) >> 8); p[19 + 2 * c] = (byte)(count + c); }
        return p;
    }

    [Fact]
    public void CoefficientTableHasThe_three_satellites()
    {
        foreach (var id in new[] { 157, 159, 177 })
        {
            var k = JpssAtmsCalibration.For(JpssAtmsCalibration.TableName(id));
            Assert.NotNull(k);
            Assert.Equal(22, k!.CentralFrequency.Length); Assert.Equal(96, k.ScanBias[0].Length); Assert.Equal(22, k.BeamEfficiency.Length);
            Assert.InRange(k.CentralFrequency[0], 23.7e9, 23.9e9);
        }
        Assert.Null(JpssAtmsCalibration.For(JpssAtmsCalibration.TableName(1)));
    }

    [Fact]
    public void PlanckConversionsAreInverse()
    {
        foreach (var f in new[] { 23.8e9, 89e9, 183e9 })
            foreach (var t in new[] { 3.0, 150.0, 280.0 })
            {
                var v = JpssAtmsCalibration.WavenumberOfHz(f);
                Assert.Equal(t, JpssAtmsCalibration.RadianceToTemperature(JpssAtmsCalibration.TemperatureToRadiance(t, v), v), 6);
            }
        Assert.Equal(0.7937, JpssAtmsCalibration.WavenumberOfHz(23.795e9), 3);
    }

    [Fact]
    public void ReaderSplitsEarthColdAndWarmViews()
    {
        // one scan: three Earth views, four cold-space views, four warm-target views
        var packets = new System.Collections.Generic.List<byte[]>();
        var ms = 1000; var pos = 0;
        foreach (var count in new[] { 100, 101, 102 }) { packets.Add(Science(pos == 0, 100 + pos, ms += 18, count)); pos++; }
        // the reader expects 96 Earth views before the calibration views: fill the rest with a fixed count
        for (; pos < 96; pos++) packets.Add(Science(false, 100 + pos, ms += 18, 500));
        foreach (var c in new[] { 10, 11, 12, 13 }) packets.Add(Science(false, 7, ms += 18, c));
        foreach (var c in new[] { 20, 21, 22, 23 }) packets.Add(Science(false, 9, ms += 18, c));
        var scans = JpssAtmsCalibration.Read(packets);
        Assert.Single(scans);
        var s = scans[0];
        Assert.Equal(new ushort[] { 10, 11, 12, 13 }, s.Cold[0]); Assert.Equal(new ushort[] { 20, 21, 22, 23 }, s.Warm[0]);
        Assert.Equal(new ushort[] { 104, 103, 102 }, s.Counts[2].Skip(93).ToArray());     // views are stored mirrored; channel 3 is offset by 2
        Assert.Equal(100, s.Counts[0][95]); Assert.Equal(500, s.Counts[0][0]);
        // without calibration packets nothing can be calibrated
        var tb = JpssAtmsCalibration.Calibrate(s, JpssAtmsCalibration.For("Suomi NPP")!);
        Assert.All(tb, ch => Assert.All(ch, v => Assert.True(double.IsNaN(v))));
    }

    [Fact]
    public void FramesWithoutAtmsGiveNothing() => Assert.Empty(JpssAtmsCalibration.SaveFromFrames(Array.Empty<byte[]>(), System.IO.Path.GetTempPath()));
}
