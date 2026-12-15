using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class NoaaHirsTests
    {
        [Fact]
        public void Read_checks_the_numbers_and_applies_the_sign_rule()
        {
            var tip = new byte[104];
            tip[5] = 4;                  // minor frame 4 -> element 3
            tip[16] = 4;                 // encoder
            tip[22] = 1; tip[23] = 0x80; // element number 3 (5 bits of the third byte, 1 of the fourth)
            tip[26] = 0x20;              // bit 34..: inside the first channel word (bits 26..38)
            tip[93] = 2;                 // valid
            var r = NoaaHirs.Read(tip)!.Value;
            Assert.Equal(3, r.Number);
            Assert.Equal(20, r.Counts.Length);
            Assert.Equal(4096 - 16, r.Counts[0]);
            tip[16] = 156;               // calibration view
            Assert.Null(NoaaHirs.Read(tip));
        }

        [Fact]
        public void A_raw16_file_gives_the_avhrr_pictures()
        {
            // 40 empty frames with sync, spacecraft address of NOAA-19 and a running clock
            var words = new ushort[40 * NoaaHrpt.FrameWords];
            for (var f = 0; f < 40; f++)
            {
                var p = f * NoaaHrpt.FrameWords;
                new ushort[] { 0x284, 0x16F, 0x35C, 0x19D, 0x20F, 0x095 }.CopyTo(words, p);
                words[p + 6] = 15 << 3;
                var ms = 36_000_000 + f * 167;
                words[p + 8] = 336 << 1; words[p + 9] = (ushort)(ms >> 20); words[p + 10] = (ushort)((ms >> 10) & 0x3FF); words[p + 11] = (ushort)(ms & 0x3FF);
            }
            var outDir = Path.Combine(Path.GetTempPath(), "sdrcrew_noaa_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(outDir);
                var file = Path.Combine(outDir, "2024-12-01_synthetic.raw16");
                File.WriteAllBytes(file, MemoryMarshal.AsBytes(words.AsSpan()).ToArray());
                var r = NoaaHrpt.DecodeRaw16File(file, Path.Combine(outDir, "decoded"));
                Assert.Equal(new DateTime(2024, 12, 1, 10, 0, 0), r.Start);
                for (var c = 1; c <= 5; c++) Assert.Contains(r.Images, i => Path.GetFileName(i) == $"avhrr_ch{c}.png");
            }
            finally { if (Directory.Exists(outDir)) Directory.Delete(outDir, true); }
        }

        // Real NOAA-19 frames (Sat Archive, 2024-12-01, receiver Meti); the file is not in the repository
        [Fact]
        public void Real_frames_give_the_checked_counts()
        {
            var dir = AppContext.BaseDirectory;
            while (dir != null && !Directory.Exists(Path.Combine(dir, "research_notes"))) dir = Path.GetDirectoryName(dir);
            var file = dir == null ? null : Path.Combine(dir, "research_notes", "samples", "noaa19", "noaa_hrpt.raw16");
            if (file == null || !File.Exists(file)) return;
            var words = MemoryMarshal.Cast<byte, ushort>(File.ReadAllBytes(file)).ToArray();
            for (var i = 0; i < words.Length; i++) words[i] &= 0x3FF;
            // AMSU-A: every decoded line of the two units (checked against the reference pictures)
            var amsu = NoaaAmsuA.FromWords(words);
            string Hash(int first) => Convert.ToHexString(SHA256.HashData(amsu.Where(r => r.FirstChannel == first).SelectMany(r => r.Counts).SelectMany(c => MemoryMarshal.AsBytes(c.AsSpan()).ToArray()).ToArray()));
            Assert.Equal(91, amsu.Count(r => r.FirstChannel == 3));
            Assert.Equal(94, amsu.Count(r => r.FirstChannel == 1));
            Assert.Equal("1BB03DE630F2DCADC33B3DBBE1C64C60F67A8CC4C7AEE680D4A5BC1829FED132", Hash(3));
            Assert.Equal("5AA81C5B28DFCF0852198100884FC07220C99B9C2D86A8B7759700BEB3E4F785", Hash(1));
            // MHS: every line of the five channels, identical to the reference pictures
            var mhs = NoaaMhs.FromWords(words);
            Assert.Equal(303, mhs.Count);
            Assert.Equal("7359A073D10E921939C400C2B55E5CBA8E41BA383815686174CB104EA3BCCF47",
                Convert.ToHexString(SHA256.HashData(mhs.SelectMany(r => r).SelectMany(c => MemoryMarshal.AsBytes(c.AsSpan()).ToArray()).ToArray())));
            // SEM: the 62 channels one after the other (59 identical to the reference product, 3 one sample shorter at the end)
            var sem = NoaaSem.FromWords(words);
            Assert.Equal("15CCF14BE3C8939B77885F4D414853AAF61D88896830497AC65BE0FE93156F8C",
                Convert.ToHexString(SHA256.HashData(sem.OrderBy(s => s.Channel).Select(s => s.Value).ToArray())));
            Assert.Equal(new TimeSpan(0, 10, 6, 49, 121), sem.Where(s => s.Channel == 0).ElementAt(14).TimeOfDay);
            var e = NoaaHirs.FromWords(words);
            Assert.Equal(6386, e.Count);
            Assert.Equal("FB337B62422A776B82607F2F38511E1C98FC3E1EC5EAF64E4842E8DE34D8F7DD",
                Convert.ToHexString(SHA256.HashData(e.SelectMany(x => MemoryMarshal.AsBytes(x.Counts.AsSpan()).ToArray()).ToArray())));
        }
    }
}
