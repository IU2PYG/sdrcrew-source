using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SDRCrew.Web.Services.Satellite;
using Xunit;

namespace SDRCrew.Web.Tests
{
    public class BroadcastFilesTests
    {
        private static void Section(Stream ts, int pid, byte[] fazzt)
        {
            var section = new byte[40 + fazzt.Length];
            fazzt.CopyTo(section, 40);
            for (var at = 0; at < section.Length;)
            {
                var t = new byte[188];
                t[0] = 0x47; t[1] = (byte)(pid >> 8); t[2] = (byte)pid; t[3] = 0x10;
                var from = 4;
                if (at == 0) { t[1] |= 0x40; t[4] = 0; from = 5; }
                var n = Math.Min(188 - from, section.Length - at);
                Array.Copy(section, at, t, from, n);
                at += n;
                ts.Write(t);
            }
        }

        private static byte[] Head(uint id, string name, int parts, int size)
        {
            var p = new byte[400];
            p[1] = 3; p[2] = 144; p[3] = 1;
            BitConverter.GetBytes(id).CopyTo(p, 4);
            p[72] = (byte)parts;
            Encoding.ASCII.GetBytes(name).CopyTo(p, 84);
            BitConverter.GetBytes(size).CopyTo(p, 84 + name.Length + 56);
            return p;
        }

        [Fact]
        public void Geonetcast_file_from_the_transport_stream()
        {
            var dir = Path.Combine(Path.GetTempPath(), "geonet_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var content = Enumerable.Range(0, 2000).Select(i => (byte)(i * 3)).ToArray();
                var path = Path.Combine(dir, "a.ts");
                using (var ts = File.Create(path))
                {
                    Section(ts, 4201, Head(9, "product.bin" + new string('x', 45), 2, content.Length));
                    for (var part = 0; part < 2; part++)
                    {
                        var n = Math.Min(1408, content.Length - part * 1408);
                        var p = new byte[16 + n];
                        p[1] = 1; p[2] = (byte)p.Length; p[3] = (byte)(p.Length >> 8); p[4] = 9; p[8] = (byte)part;
                        Array.Copy(content, part * 1408, p, 16, n);
                        Section(ts, 4201, p);
                    }
                    var tail = new byte[16]; tail[1] = 0xFF; tail[2] = 16; tail[4] = 9;
                    Section(ts, 4201, tail);
                }
                Assert.True(BroadcastFiles.Looks(path));
                var files = BroadcastFiles.Process(path, Path.Combine(dir, "out"));
                var file = Assert.Single(files);
                Assert.Equal("product.bin", Path.GetFileName(file));
                Assert.Equal("COMPLETE", Path.GetFileName(Path.GetDirectoryName(file)));
                Assert.Equal(content, File.ReadAllBytes(file));
            }
            finally { Directory.Delete(dir, true); }
        }
    }
}
