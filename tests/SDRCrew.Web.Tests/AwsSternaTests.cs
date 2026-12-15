using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class AwsSternaTests
    {
        // Four built segments: the first value of the data is the last view of channel 1
        [Fact]
        public void Four_segments_make_a_line_and_a_lost_one_cuts_it()
        {
            var packets = Enumerable.Range(0, 4).Select(k =>
            {
                var p = new byte[k == 3 ? 1480 : 2073];
                p[2] = (byte)((k == 0 ? 1 : k == 3 ? 2 : 0) << 6);
                p[3] = (byte)(10 + k);
                return p;
            }).ToArray();
            packets[0][23 + 1799] = 0x34; packets[0][23 + 1800] = 0x12;
            packets[3][23 + 1799 + 144 * 40 - 3 * 2048] = 7;        // view 0 sits in the last segment
            var line = Assert.Single(AwsSterna.Lines(packets));
            Assert.Equal(0x1234, line[0][144]);
            Assert.Equal(7, line[0][0]);
            var cut = Assert.Single(AwsSterna.Lines(new[] { packets[0], packets[1], packets[3] }));
            Assert.Equal(0x1234, cut[0][144]);
            Assert.Equal(0, cut[0][0]);
            Assert.Empty(AwsSterna.Lines(packets.Skip(1)));
        }

        // Real frames (Sat Archive, 2024-11-16 20:59, receiver Meti); the file is not in the repository
        [Fact]
        public void Real_frames_give_the_checked_counts()
        {
            var dir = AppContext.BaseDirectory;
            while (dir != null && !Directory.Exists(Path.Combine(dir, "research_notes"))) dir = Path.GetDirectoryName(dir);
            var file = dir == null ? null : Path.Combine(dir, "research_notes", "samples", "aws", "aws_pfm.cadu");
            if (file == null || !File.Exists(file)) return;
            Assert.True(AwsSterna.Looks(file));
            var lines = AwsSterna.Lines(AwsSterna.Packets(AwsSterna.ReadFrames(file)));
            Assert.Equal(2674, lines.Count);
            var bytes = lines.SelectMany(x => x.SelectMany(c => MemoryMarshal.AsBytes(c.AsSpan()).ToArray())).ToArray();
            Assert.Equal("CE924DDC98EFA41480D19A9C0E9A3E79D4FAEC032330E89882F0E1C94943B98B", Convert.ToHexString(SHA256.HashData(bytes)));
        }
    }
}
