using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class MeteorMtvzaTests
    {
        [Fact]
        public void A_scan_closes_at_place_26_and_samples_are_offset()
        {
            var block = new byte[MeteorMtvza.BlockBytes];
            new byte[] { 0x38, 0xFB, 0x45, 0x6A, 26, 0xFF }.CopyTo(block, 0);
            block[8] = 0x80; block[9] = 7;       // first word of channel 1
            // spread the block over the frame positions
            var frames = new List<byte[]>();
            for (var i = 0; i < MeteorMtvza.BlockBytes; i += 32)
            {
                var f = new byte[1024];
                for (var k = 0; k < 32 && i + k < block.Length; k++) f[14 + 256 * (k / 8) + k % 8] = block[i + k];
                frames.Add(f);
            }
            var s = MeteorMtvza.Scans(frames);
            Assert.Single(s);
            Assert.Equal(7, s[0][0][24 * 8]);
        }

        // Real Meteor-M2-3 frames (Sat Archive, 2025-06-09, receiver Meti); the file is not in the repository
        [Fact]
        public void Real_frames_give_the_checked_counts()
        {
            var dir = AppContext.BaseDirectory;
            while (dir != null && !Directory.Exists(Path.Combine(dir, "research_notes"))) dir = Path.GetDirectoryName(dir);
            var file = dir == null ? null : Path.Combine(dir, "research_notes", "samples", "meteor", "meteor_hrpt.cadu");
            if (file == null || !File.Exists(file)) return;
            var s = MeteorMtvza.Scans(MeteorHrpt.ReadCadu(file));
            Assert.Equal(126, s.Count);
            // channel by channel, all scans: the full 200 samples (the first 100 are the checked ones)
            var bytes = Enumerable.Range(0, MeteorMtvza.Channels).SelectMany(c => s.SelectMany(x => MemoryMarshal.AsBytes(x[c].AsSpan()).ToArray())).ToArray();
            Assert.Equal("FD9961B82A8568159E40629631B3249D466CD9CB7F90BD8827F4048B549411FC", Convert.ToHexString(SHA256.HashData(bytes)));
        }
    }
}
