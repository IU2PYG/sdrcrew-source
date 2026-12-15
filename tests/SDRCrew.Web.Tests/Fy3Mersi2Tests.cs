using System;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class Fy3Mersi2Tests
    {
        // Dumps the raw counts for the comparison with the reference pictures; runs only when the two variables are set
        [Fact]
        public void Dump_for_comparison()
        {
            var file = Environment.GetEnvironmentVariable("MERSI_CADU");
            var outDir = Environment.GetEnvironmentVariable("MERSI_OUT");
            if (file == null || outDir == null) return;
            Assert.True(Fy3Mersi2.Looks(file));
            var images = Fy3Mersi2.FromFile(file);
            for (var c = 0; c < Fy3Mersi2.Channels; c++)
            {
                using var f = File.Create(Path.Combine(outDir, $"ch{c + 1}.bin"));
                foreach (var row in images[c]) f.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(row.AsSpan()));
            }
        }
    }
}
