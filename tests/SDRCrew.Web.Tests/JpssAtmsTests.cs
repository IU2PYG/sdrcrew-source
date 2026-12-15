using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class JpssAtmsTests
    {
        [Fact]
        public void The_column_comes_from_the_scan_angle_and_calibration_views_are_left_out()
        {
            byte[] Packet(int angle, int ms, ushort count)
            {
                var p = new byte[62];
                p[0] = 0x0A; p[1] = 0x10; p[11] = (byte)ms; p[14] = (byte)(angle >> 8); p[15] = (byte)angle; p[18] = (byte)(count >> 8); p[19] = (byte)count;
                return p;
            }
            // views 0, 1, 2 (the first angle is 56030), then a cold calibration view
            var scans = JpssAtms.FromPackets(new[] { Packet(56030, 0, 10), Packet(56232, 18, 11), Packet(56434, 36, 12), Packet(14974, 200, 99) });
            Assert.Single(scans);
            Assert.Equal(new ushort[] { 12, 11, 10 }, scans[0][0].Skip(93).ToArray());
            Assert.DoesNotContain((ushort)99, scans[0][0]);
        }

        // Real Suomi NPP frames (Sat Archive, 2023-06-03, receiver lego11); the file is not in the repository
        [Fact]
        public void Real_frames_give_the_checked_counts()
        {
            var dir = AppContext.BaseDirectory;
            while (dir != null && !Directory.Exists(Path.Combine(dir, "research_notes"))) dir = Path.GetDirectoryName(dir);
            var file = dir == null ? null : Path.Combine(dir, "research_notes", "samples", "npp", "npp.cadu");
            if (file == null || !File.Exists(file)) return;
            var s = JpssAtms.Decode(MetopMhs.ReadCadu(file));
            Assert.Equal(141, s.Count);
            var bytes = Enumerable.Range(0, JpssAtms.Channels).SelectMany(c => s.SelectMany(x => MemoryMarshal.AsBytes(x[c].AsSpan()).ToArray())).ToArray();
            Assert.Equal("20DDE6A1305A38FA792E17A1E475624053F2F969BDAE0ECC7262E05277E5A684", Convert.ToHexString(SHA256.HashData(bytes)));
        }
    }
}
