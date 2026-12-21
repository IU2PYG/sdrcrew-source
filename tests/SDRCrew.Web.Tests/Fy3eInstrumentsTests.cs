using System.IO;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class Fy3eInstrumentsTests
    {
        /// <summary>A file of CADUs of FengYun-3E (spacecraft 56) whose virtual channel 5 carries one XEUVI frame (sync, then counter and a marker), spread over 74 frames.</summary>
        private static string Make(int[] vcs)
        {
            var path = Path.Combine(Path.GetTempPath(), "fy3e_test_" + System.Guid.NewGuid().ToString("N") + ".cadu");
            using var f = File.Create(path); var n = 0;
            foreach (var vc in vcs)
            {
                var b = new byte[1024]; b[0] = 0x1A; b[1] = 0xCF; b[2] = 0xFC; b[3] = 0x1D;
                b[4] = (byte)(56 >> 2); b[5] = (byte)(((56 & 3) << 6) | vc); n++; b[6] = (byte)(n >> 16); b[7] = (byte)(n >> 8); b[8] = (byte)n; f.Write(b);
            }
            return path;
        }

        [Fact]
        public void Recognises_fengyun_3e_by_its_spacecraft_and_virtual_channels()
        {
            var yes = Make(System.Linq.Enumerable.Repeat(5, 30).Concat(System.Linq.Enumerable.Repeat(10, 30)).ToArray());
            var no = Make(System.Linq.Enumerable.Repeat(3, 60).ToArray());
            try { Assert.True(Fy3eInstruments.Looks(yes)); Assert.False(Fy3eInstruments.Looks(no)); }
            finally { File.Delete(yes); File.Delete(no); }
        }
    }
}
