using System;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class JpssViirsTests
    {
        // Dumps the raw counts for the comparison with the reference pictures; runs only when the two variables are set
        [Fact]
        public void Dump_for_comparison()
        {
            var file = Environment.GetEnvironmentVariable("VIIRS_CADU");
            var outDir = Environment.GetEnvironmentVariable("VIIRS_OUT");
            if (file == null || outDir == null) return;
            Assert.True(JpssViirs.Looks(file));
            foreach (var (name, rows) in JpssViirs.FromFile(file))
            {
                if (!rows.Any(r => r.Any(v => v != 0))) continue;
                using var f = File.Create(Path.Combine(outDir, $"{name}.bin"));
                foreach (var row in rows) f.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(row.AsSpan()));
            }
        }
    }
}
