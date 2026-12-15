using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class Fy3SoundersTests
    {
        [Fact]
        public void A_packet_split_across_two_frames_is_rebuilt()
        {
            byte[] Frame(int count, int first)
            {
                var v = new byte[892];
                v[0] = 0x4C; v[1] = 0xCC; v[4] = (byte)count; v[8] = (byte)(first >> 8); v[9] = (byte)first;
                return v;
            }
            var a = Frame(1, 0); var b = Frame(2, 142);
            // one packet of 1024 bytes of APID 5: 882 in the first frame, 142 in the second
            a[10 + 1] = 5; a[10 + 4] = 0x03; a[10 + 5] = 0xF9; a[10 + 108] = 0x12; a[10 + 109] = 0x34;
            var p = Fy3Sounders.Packets(new[] { a, b }).First();
            Assert.Equal(1024, p.Length);
            Assert.Equal(0x1234, Fy3Sounders.Decode(new[] { a, b }).Erm[0][0]);
        }

        // Real FY-3C frames (Sat Archive, 2024-11-12, receiver emitter); the file is not in the repository
        [Fact]
        public void Real_frames_give_the_checked_counts()
        {
            var dir = AppContext.BaseDirectory;
            while (dir != null && !Directory.Exists(Path.Combine(dir, "research_notes"))) dir = Path.GetDirectoryName(dir);
            var file = dir == null ? null : Path.Combine(dir, "research_notes", "samples", "fy3", "fy3c.cadu");
            if (file == null || !File.Exists(file)) return;
            var r = Fy3Sounders.Decode(MetopMhs.ReadCadu(file));
            Assert.Equal(318, r.Mwhs.Count);
            Assert.Equal(211, r.Erm.Count);
            string Hash(System.Collections.Generic.IEnumerable<ushort[]> rows) => Convert.ToHexString(SHA256.HashData(rows.SelectMany(x => MemoryMarshal.AsBytes(x.AsSpan()).ToArray()).ToArray()));
            Assert.Equal("3AA08BEEBC1FB171DF78482F44D27566FA817A997302E2F7DBC9D234C784C8AF", Hash(Enumerable.Range(0, Fy3Sounders.MwhsChannels).SelectMany(c => r.Mwhs.Select(l => l[c]))));
            Assert.Equal("4F66A34D9C9E039E8849851C8DA7C15127F815D3E2963431C227722DA562B90B", Hash(r.Erm));
        }
    }
}
