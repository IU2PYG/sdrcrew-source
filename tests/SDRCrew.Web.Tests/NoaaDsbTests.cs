using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class NoaaDsbTests
    {
        [Fact]
        public void A_tip_file_is_recognised_by_its_sync()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".tip");
            var b = new byte[NoaaDsb.FrameBytes * 20];
            try
            {
                File.WriteAllBytes(path, b);
                Assert.False(NoaaDsb.Looks(path));
                for (var i = 0; i < b.Length; i += NoaaDsb.FrameBytes) { b[i] = 0xED; b[i + 1] = 0xE2; }
                File.WriteAllBytes(path, b);
                Assert.True(NoaaDsb.Looks(path));
            }
            finally { File.Delete(path); }
        }

        // Real NOAA-19 DSB recording (Sat Archive, 2024-11-30, receiver Meti); the file is not in the repository
        [Fact]
        public void Real_frames_give_the_checked_counts()
        {
            var dir = AppContext.BaseDirectory;
            while (dir != null && !Directory.Exists(Path.Combine(dir, "research_notes"))) dir = Path.GetDirectoryName(dir);
            var file = dir == null ? null : Path.Combine(dir, "research_notes", "samples", "dsb", "noaa_dsb.tip");
            if (file == null || !File.Exists(file)) return;
            var hirs = NoaaHirs.FromFrames(NoaaDsb.ReadFrames(file)).SelectMany(e => MemoryMarshal.AsBytes(e.Counts.AsSpan()).ToArray()).ToArray();
            Assert.Equal("CBB55B1308FDAA766AED76B3F855F002BD97155E651F3B3D002068B3025D6333", Convert.ToHexString(SHA256.HashData(hirs)));
            var sem = NoaaSem.FromFrames(NoaaDsb.ReadFrames(file)).Select(s => s.Value).ToArray();
            Assert.Equal("B524621FBEE6A30DDF4902FCF1A9A8022BA8157E7CA7510E7DF24E75644572E0", Convert.ToHexString(SHA256.HashData(sem)));
        }
    }
}
