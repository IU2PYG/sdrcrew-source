using System;
using System.IO;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class MeteorKmssTests
    {
        [Fact]
        public void Samples_are_ten_bits_msb_first()
        {
            // 0x3FF then 0x001 then 0x200 -> bits 1111111111 0000000001 1000000000 ...
            var b = new byte[16];
            b[0] = 0xFF; b[1] = 0xC0; b[2] = 0x10; b[3] = 0x00;
            var m = typeof(MeteorKmss).GetMethod("Sample", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            Assert.Equal(0x3FF, (int)m.Invoke(null, new object[] { b, 0, 0 })!);
            Assert.Equal(0x001, (int)m.Invoke(null, new object[] { b, 0, 1 })!);
        }

        // Dumps the first lines of the first product for the comparison with the reference; only when the variables are set
        [Fact]
        public void Dump_for_comparison()
        {
            var file = Environment.GetEnvironmentVariable("KMSS_FRM");
            var outDir = Environment.GetEnvironmentVariable("KMSS_OUT");
            if (file == null || outDir == null) return;
            Assert.True(MeteorKmss.Looks(file));
            var png = Environment.GetEnvironmentVariable("KMSS_PNG");
            if (png != null) Assert.Equal(6, MeteorKmss.Decode(file, png).Count);
            var img = MeteorKmss.Read(file, 2400);
            for (var p = 0; p < 2; p++)
                for (var c = 0; c < MeteorKmss.Channels; c++)
                {
                    using var f = File.Create(Path.Combine(outDir, $"k{p + 1}_{c + 1}.bin"));
                    foreach (var row in img[p][c]) f.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(row.AsSpan()));
                }
        }
    }
}
