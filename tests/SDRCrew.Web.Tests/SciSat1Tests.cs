using System.IO;
using System.Linq;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class SciSat1Tests
    {
        private static byte[] Frame(int vc, int counter, int fhp, byte[] data)
        {
            var f = new byte[1199]; f[0] = 0x1A; f[1] = 0xCF; f[2] = 0xFC; f[3] = 0x1D; f[5] = (byte)(vc << 1); f[7] = (byte)counter; f[8] = (byte)(fhp >> 8); f[9] = (byte)fhp;
            System.Array.Copy(data, 0, f, 17, System.Math.Min(data.Length, 1016)); return f;
        }

        [Fact]
        public void Packets_are_cut_from_a_1016_byte_data_zone_that_starts_at_byte_17()
        {
            // one packet of APID 102 with 1100 payload bytes: it starts at byte 10 of the first zone and goes on in the next frame
            var pk = new byte[6 + 1100]; pk[0] = 0x08; pk[1] = 0x66; pk[4] = (byte)(1099 >> 8); pk[5] = (byte)(1099 & 255); for (var i = 6; i < pk.Length; i++) pk[i] = (byte)i;
            var z1 = new byte[1016]; System.Array.Copy(pk, 0, z1, 10, 1006); var z2 = new byte[1016]; System.Array.Copy(pk, 1006, z2, 0, pk.Length - 1006);
            var path = Path.Combine(Path.GetTempPath(), "scisat_" + System.Guid.NewGuid().ToString("N") + ".cadu");
            File.WriteAllBytes(path, Frame(1, 5, 10, z1).Concat(Frame(1, 6, 100, z2)).Concat(Frame(0, 1, 0, new byte[1016])).ToArray());
            try
            {
                var got = SciSat1.Packets(path).ToList();
                var one = got[0]; Assert.Equal(1, one.Vc); Assert.Equal(pk, one.Packet);        // what follows is the empty rest of the second zone
            }
            finally { File.Delete(path); }
        }

        [Fact]
        public void Maestro_rows_go_to_the_mode_named_by_the_marker_word()
        {
            byte[] Row(int mode, int first) { var p = new byte[6 + 17450]; p[6 + 1003] = (byte)(mode >> 8); p[6 + 1004] = (byte)mode; p[6 + 1054] = (byte)(first >> 8); p[6 + 1055] = (byte)first; return p; }
            var (a, b) = SciSat1.Maestro(new[] { Row(0x18C1, 0x1234), Row(0, 0xABCD), Row(0x1111, 7), new byte[100] });
            Assert.Single(a); Assert.Single(b); Assert.Equal(0x1234, a[0][0]); Assert.Equal(0xABCD, b[0][0]); Assert.Equal(8196, a[0].Length);
        }
    }
}
