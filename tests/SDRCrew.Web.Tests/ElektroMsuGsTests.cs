using System;
using System.IO;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class ElektroMsuGsTests
    {
        [Fact]
        public void Frames_start_on_the_pattern_and_a_new_pattern_cuts_a_short_line()
        {
            byte[] asm = { 0x02, 0x18, 0xA7, 0xA3, 0x92, 0xDD, 0x9A, 0xBF };
            var data = new System.Collections.Generic.List<byte> { 0x55, 0x55 };
            data.AddRange(asm); data.AddRange(new byte[] { 1, 2, 3, 4 });            // a whole line of 12 bytes
            var noisy = (byte[])asm.Clone(); noisy[0] ^= 0x1F;                        // five bits wrong: still a start
            data.AddRange(noisy); data.Add(9);                                       // cut short by the next one
            data.AddRange(asm); data.AddRange(new byte[] { 7, 7, 7, 7 });
            var frames = System.Linq.Enumerable.ToList(ElektroMsuGs.Frames(data.ToArray(), 12));
            Assert.Equal(3, frames.Count);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, frames[0][8..]);
            Assert.Equal(asm, frames[1][..8]);
            Assert.Equal(new byte[] { 7, 7, 7, 7 }, frames[2][8..]);
        }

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
            foreach (var (vc, ch) in new[] { (2, 1), (5, 2), (3, 3) })
            {
                var v = ElektroMsuGs.Visible(file, vc);
                Dump($"vis{ch}_a", v[0], ElektroMsuGs.VisWidth); Dump($"vis{ch}_b", v[1], ElektroMsuGs.VisWidth);
            }
            var ir = ElektroMsuGs.Infrared(file);
            for (var c = 0; c < ElektroMsuGs.IrChannels; c++) Dump($"ir{c + 4}", ir[c], ElektroMsuGs.IrWidth);
        }
    }
}
