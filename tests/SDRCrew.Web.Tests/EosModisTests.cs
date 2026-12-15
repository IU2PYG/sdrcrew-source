using System;
using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class EosModisTests
    {
        [Fact]
        public void A_day_packet_lands_on_its_lines()
        {
            var p = new byte[642];
            p[1] = 64; p[2] = 0x40;                                  // APID 64, first packet of the pair
            p[6 + 9] = 0; p[6 + 10] = 3 << 4;                        // earth frame 3: column 2
            // word 332 (first 1 km pixel row, band 1, sample 0, row 0) = 0xABC, and the checksum
            p[18 + 332 * 3 / 2] = 0xAB; p[18 + 332 * 3 / 2 + 1] = 0xC0;
            var check = 0xABC >> 4;
            p[18 + 415 * 3 / 2] = (byte)(p[18 + 415 * 3 / 2] | (check >> 8)); p[18 + 415 * 3 / 2 + 1] = (byte)check;
            var images = EosModis.FromPackets(new[] { p });
            Assert.Equal(40, images[0].Count);
            Assert.Equal(0xABC, images[0][5 * 4 + 3][2 * 4]);
            p[18] ^= 0x10;   // damaged (the check ignores the lowest bits of the sum): dropped
            Assert.Empty(EosModis.FromPackets(new[] { p })[0]);
        }

        [Fact]
        public void Bow_tie_takes_rows_from_other_detectors_at_the_edges()
        {
            var rows = Enumerable.Range(0, 10).Select(i => Enumerable.Repeat((ushort)(i + 1), EosModis.Width).ToArray()).ToList();
            var fixedRows = EosModis.BowTie(rows);
            Assert.Equal(10, fixedRows.Count);
            Assert.Equal(new ushort[] { 3, 3, 4, 4, 5, 5, 6, 6, 7, 7 }, fixedRows.Select(r => r[0]).ToArray());
            Assert.Equal(Enumerable.Range(1, 10).Select(i => (ushort)i).ToArray(), fixedRows.Select(r => r[700]).ToArray());
        }

        // Dumps the raw counts for the comparison with the reference pictures; runs only when the two variables are set
        [Fact]
        public void Dump_for_comparison()
        {
            var file = Environment.GetEnvironmentVariable("MODIS_CADU");
            var outDir = Environment.GetEnvironmentVariable("MODIS_OUT");
            if (file == null || outDir == null) return;
            Assert.True(EosModis.Looks(file));
            Assert.Equal(38, EosModis.Decode(file, Path.Combine(outDir, "png")).Count);
            var images = EosModis.FromFile(file);
            for (var c = 7; c < EosModis.Channels; c++) images[c] = EosModis.BowTie(images[c]);
            for (var c = 0; c < EosModis.Channels; c++)
            {
                using var f = File.Create(Path.Combine(outDir, $"ch{EosModis.Names[c]}.bin"));
                foreach (var row in images[c]) f.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(row.AsSpan()));
            }
        }
    }
}
