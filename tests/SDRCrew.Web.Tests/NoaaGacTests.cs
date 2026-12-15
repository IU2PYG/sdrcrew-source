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
    public class NoaaGacTests
    {
        [Fact]
        public void Ten_bit_words_are_unpacked()
        {
            var b = new byte[NoaaGac.FrameBytes];
            new byte[] { 0xA1, 0x16, 0xFD, 0x71 }.CopyTo(b, 0);
            Assert.Equal(new ushort[] { 0x284, 0x16F, 0x35C }, NoaaGac.Unpack(b).Take(3).ToArray());
        }

        // Real NOAA-19 GAC dump (Sat Archive, 2025-02-03, receiver that-zbychu); the file is not in the repository
        [Fact]
        public void Real_dump_gives_the_checked_counts()
        {
            var dir = AppContext.BaseDirectory;
            while (dir != null && !Directory.Exists(Path.Combine(dir, "research_notes"))) dir = Path.GetDirectoryName(dir);
            var file = dir == null ? null : Path.Combine(dir, "research_notes", "samples", "gac", "noaa_gac.frm");
            if (file == null || !File.Exists(file)) return;
            Assert.True(NoaaGac.Looks(file));
            var frames = NoaaGac.ReadFrames(file).ToList();
            string Hash(IEnumerable<ushort[]> rows) => Convert.ToHexString(SHA256.HashData(rows.SelectMany(x => MemoryMarshal.AsBytes(x.AsSpan()).ToArray()).ToArray()));

            Assert.Equal("48548540E899B6757E2DBDD7870450E07430D77C6D76015C2A2F286C4A98ADB1", Hash(Enumerable.Range(0, 5).SelectMany(c => frames.Select(w => NoaaGac.Avhrr(w)[c]))));

            var hirs = NoaaHirs.FromFrames(NoaaGac.Tip(frames));
            Assert.Equal("FF9596EAA30BDE1F9A1ADEF4C77CB757A9E810E58A95058B5687326BD38B790C", Hash(Enumerable.Range(0, 20).SelectMany(c =>
            {
                var rows = Enumerable.Range(0, hirs[^1].Line + 1).Select(_ => new ushort[56]).ToList();
                foreach (var e in hirs) rows[e.Line][55 - e.Number] = e.Counts[c];
                return rows;
            })));

            // AMSU-A lines carry their first channel: 1 (two channels) or 3 (thirteen)
            var amsu = NoaaAmsuA.FromFrames(NoaaGac.Aip(frames));
            Assert.Equal("E3A0DB67F7B722D0A5415DC8EF6D15D268DD52594C8312EE13FFE33728677B76", Hash(Enumerable.Range(1, 15).SelectMany(ch =>
            {
                var first = ch < 3 ? 1 : 3;
                return amsu.Where(r => r.FirstChannel == first).Select(r => r.Counts[ch - first]);
            })));

            var mhs = NoaaMhs.FromFrames(NoaaGac.Aip(frames));
            Assert.Equal("1C360D358DDCCE1D282852FDAD89C7BE07B394A8EE01E4E97174CA2ADD28CEAE", Hash(Enumerable.Range(0, 5).SelectMany(c => mhs.Select(r => r[c]))));
        }
    }
}
