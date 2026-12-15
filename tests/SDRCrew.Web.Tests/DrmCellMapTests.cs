using System.Globalization;
using SDRCrew.Web.Services.Drm;
using Xunit;

namespace SDRCrew.Web.Tests;

public class DrmCellMapTests
{
    // the numbers of Dream's own CCellMappingTable (TestData/drm/cellmap_dream.txt, made by a harness around Dream's code at 24 kHz): same grid, same pilots, same counts
    [Fact]
    public void Grid_matches_Dream_for_every_mode_and_occupancy()
    {
        var expected = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "TestData", "drm", "cellmap_dream.txt")).Where(l => l.Length > 0).ToList();
        var got = new List<string>();
        for (var m = 0; m < 4; m++)
            for (var so = 0; so < 6; so++)
            {
                if (DrmTables.TableCarrierKmin[so][m] == 0 && DrmTables.TableCarrierKmax[so][m] == 0) continue;
                var t = new DrmCellMap((DrmMode)m, so, 24000);
                double sr = 0, si = 0; long cs = 0;
                for (var s = 0; s < t.SymbolsPerSuperframe; s++)
                    for (var c = 0; c < t.NumCarriers; c++) { sr += t.Pilots[s][c].Real * (1 + (s * 7 + c) % 5); si += t.Pilots[s][c].Imaginary * (1 + (s * 3 + c) % 7); cs += t.Map[s][c] * (1 + (s + c) % 11); }
                got.Add(string.Format(CultureInfo.InvariantCulture, "{0} {1} fft {2} guard {3} car {4} msc/frame {5} sdc {6} maxmsc {7}  pilot {8:0.0000} {9:0.0000} map {10} pow {11:0.0000} {12:0.0000}",
                    m, so, t.FftSize, t.GuardSize, t.NumCarriers, t.NumMscCellsPerFrame, t.NumSdcCellsPerSuperframe, t.MaxMscCellsPerSymbol, sr, si, cs, t.AvPowerPerSymbol, t.AvScatPilotPower));
            }
        Assert.Equal(expected.Count, got.Count);
        for (var i = 0; i < got.Count; i++) Assert.Equal(expected[i], got[i]);
    }
}
