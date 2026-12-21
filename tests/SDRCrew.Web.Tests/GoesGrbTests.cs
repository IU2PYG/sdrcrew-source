using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class GoesGrbTests
    {
        private static uint Crc(byte[] b, int n) { var c = 0xFFFFFFFFu; for (var i = 0; i < n; i++) { c ^= b[i]; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; } return ~c; }

        // one unsegmented packet: 6-byte header, 8-byte secondary header (variant 0), data, CRC-32
        private static byte[] Packet(int apid, byte[] data)
        {
            var n = 8 + data.Length + 4; var p = new byte[6 + n];
            p[0] = (byte)(apid >> 8); p[1] = (byte)apid; p[2] = 0xC0; p[4] = (byte)((n - 1) >> 8); p[5] = (byte)(n - 1);
            Array.Copy(data, 0, p, 14, data.Length); var c = Crc(p, p.Length - 4);
            p[^4] = (byte)(c >> 24); p[^3] = (byte)(c >> 16); p[^2] = (byte)(c >> 8); p[^1] = (byte)c; return p;
        }

        private static byte[] Frame(int vc, int counter, int fhp, byte[]? zone)
        {
            var f = new byte[2048]; f[0] = 0x1A; f[1] = 0xCF; f[2] = 0xFC; f[3] = 0x1D; f[4] = 0x40; f[5] = (byte)vc; f[6] = (byte)(counter >> 16); f[7] = (byte)(counter >> 8); f[8] = (byte)counter;
            f[10] = (byte)(fhp >> 8); f[11] = (byte)fhp; for (var i = 12; i < 2046; i++) f[i] = 0xFF; if (zone != null) Array.Copy(zone, 0, f, 12, zone.Length); return f;
        }

        [Fact]
        public void Glm_flashes_are_read_and_the_file_is_recognised()
        {
            // the generic payload header is 21 bytes: codec, seconds, microseconds, 8 reserved, 4 sequence; then the number of flashes (8 bytes) and 24 bytes per flash
            var d = new byte[21 + 8 + 48]; var seconds = 700_000_000u; d[1] = (byte)(seconds >> 24); d[2] = (byte)(seconds >> 16); d[3] = (byte)(seconds >> 8); d[4] = (byte)seconds;
            d[21] = 2; void Flash(int at, ushort id, float lat, float lon) { BitConverter.GetBytes(id).CopyTo(d, at); BitConverter.GetBytes(lat).CopyTo(d, at + 10); BitConverter.GetBytes(lon).CopyTo(d, at + 14); }
            Flash(29, 7, 12.5f, -60.25f); Flash(53, 8, -3.5f, 10f);
            var zone = Packet(0x302, d).Concat(Packet(0x302, d)).ToArray();
            var path = Path.Combine(Path.GetTempPath(), "grb_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); var file = Path.Combine(path, "grb.cadu");
            using (var o = File.Create(file)) { o.Write(Frame(5, 0, 0, zone)); for (var i = 1; i < 64; i++) o.Write(Frame(5, i, 2046, null)); }
            try
            {
                Assert.True(GoesGrb.Looks(file));
                var r = GoesGrb.Decode(file, Path.Combine(path, "out"));
                Assert.True(r.Payloads >= 1);
                var stamp = DateTimeOffset.FromUnixTimeSeconds(946728000L + seconds).UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'");
                var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(path, "out", "GLM", "Flash", stamp + ".json"))).RootElement;
                Assert.Equal(2, json.GetProperty("number_of_flashes").GetInt32());
                var fl = json.GetProperty("flashes"); Assert.Equal(12.5, fl[0].GetProperty("flash_lat").GetDouble()); Assert.Equal(10.0, fl[1].GetProperty("flash_lon").GetDouble()); Assert.Equal(7, fl[0].GetProperty("flash_id").GetInt32());
            }
            finally { Directory.Delete(path, true); }
        }

        [Fact]
        public void A_packet_with_a_wrong_check_is_discarded()
        {
            var d = new byte[21 + 8]; var bad = Packet(0x302, d); bad[20] ^= 0xFF;
            var path = Path.Combine(Path.GetTempPath(), "grb_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); var file = Path.Combine(path, "grb.cadu");
            using (var o = File.Create(file)) { o.Write(Frame(5, 0, 0, bad.Concat(bad).ToArray())); for (var i = 1; i < 64; i++) o.Write(Frame(5, i, 2046, null)); }
            try { var r = GoesGrb.Decode(file, Path.Combine(path, "out")); Assert.Empty(r.Files); Assert.True(r.BadCrc >= 1); }
            finally { Directory.Delete(path, true); }
        }
    }
}
