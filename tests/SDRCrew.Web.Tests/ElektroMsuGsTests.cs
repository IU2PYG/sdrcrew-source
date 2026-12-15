using System;
using System.IO;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class ElektroMsuGsTests
    {
        // Dumps the raw counts for the comparison with the reference pictures; only when the variables are set
        [Fact]
        public void Dump_for_comparison()
        {
            var file = Environment.GetEnvironmentVariable("MSUGS_CADU");
            var outDir = Environment.GetEnvironmentVariable("MSUGS_OUT");
            if (file == null || outDir == null) return;
            Assert.True(ElektroMsuGs.Looks(file));
            void Dump(string name, ushort[]?[] rows, int width)
            {
                using var f = File.Create(Path.Combine(outDir, name + ".bin"));
                var empty = new ushort[width];
                foreach (var row in rows) f.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes((row ?? empty).AsSpan()));
            }
            var v = ElektroMsuGs.Visible(file, 2);
            Dump("vis1_a", v[0], ElektroMsuGs.VisWidth); Dump("vis1_b", v[1], ElektroMsuGs.VisWidth);
            var ir = ElektroMsuGs.Infrared(file);
            for (var c = 0; c < ElektroMsuGs.IrChannels; c++) Dump($"ir{c + 4}", ir[c], ElektroMsuGs.IrWidth);
        }
    }
}
