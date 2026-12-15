using System;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class Fy3dInstrumentsTests
    {
        // Dumps the raw counts for the comparison with the reference pictures; runs only when the two variables are set
        [Fact]
        public void Dump_for_comparison()
        {
            var file = Environment.GetEnvironmentVariable("FY3D_CADU");
            var outDir = Environment.GetEnvironmentVariable("FY3D_OUT");
            if (file == null || outDir == null) return;
            Assert.True(Fy3dInstruments.Looks(file));
            void Dump(string name, System.Collections.Generic.List<ushort[]> rows)
            {
                using var f = File.Create(Path.Combine(outDir, name + ".bin"));
                foreach (var row in rows) f.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(row.AsSpan()));
            }
            var mwri = Fy3dInstruments.Mwri(file);
            for (var c = 0; c < mwri.Length; c++) Dump($"mwri{c + 1}", mwri[c]);
            var mwts = Fy3dInstruments.Mwts2(file);
            for (var c = 0; c < mwts.Length; c++) Dump($"mwts{c + 1}", mwts[c]);
            var wai = Fy3dInstruments.Wai(file);
            for (var i = 0; i < wai.Count; i++) Dump($"wai{i + 1}", wai[i]);
        }
    }
}
