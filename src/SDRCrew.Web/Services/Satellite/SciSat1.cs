using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// SciSat-1 S-band dump: the MAESTRO spectrometer (virtual channel 1, APID 102: lines of 8196 16-bit words, two modes told apart by a marker word). Ported from SatDump's
    /// <c>scisat1</c> plugin (<c>maestro_reader</c>; GPL-3, credited in the program). Raw counts: no calibration. The FTS interferometer (virtual channel 0, APID 101) is NOT
    /// shown: SatDump reads its packets as 8-bit I/Q samples and plots the FFT, but on the real packets that gives a saturated image and the packets look bit-packed, so the
    /// archive's FTS picture cannot be reproduced and we do not guess.
    /// </summary>
    public static class SciSat1
    {
        private const int MaestroWidth = 8196;

        /// <summary>MAESTRO: packets of at least 17 450 payload bytes carry one row of 8196 big-endian words from payload byte 1054; the word at payload byte 1003 is 0x18C1 for the first mode and 0 for the second.</summary>
        public static (List<ushort[]> Mode1, List<ushort[]> Mode2) Maestro(IEnumerable<byte[]> packets)
        {
            var m1 = new List<ushort[]>(); var m2 = new List<ushort[]>();
            foreach (var p in packets)
            {
                if (p.Length - 6 < 17450) continue;
                var mode = (p[6 + 1003] << 8) | p[6 + 1004]; if (mode != 0x18C1 && mode != 0) continue;
                var row = new ushort[MaestroWidth]; for (var i = 0; i < MaestroWidth; i++) row[i] = (ushort)((p[6 + 1054 + i * 2] << 8) | p[6 + 1054 + i * 2 + 1]);
                (mode == 0x18C1 ? m1 : m2).Add(row);
            }
            return (m1, m2);
        }

        /// <summary>The space packets of virtual channel 1 of a file of 1199-byte telemetry frames (sync marker 1ACFFC1D first): the packet data zone is 1016 bytes starting at byte 17 of the frame, the first header pointer sits in bytes 8-9 (as SatDump's demultiplexer reads this link). Gives (virtual channel, packet) pairs.</summary>
        public static IEnumerable<(int Vc, byte[] Packet)> Packets(string path)
        {
            const int Frame = 1199, DataAt = 17, DataLen = 1016;
            var buf = new Dictionary<int, List<byte>>(); var last = new Dictionary<int, int>(); var synced = new HashSet<int>();
            using var f = new BufferedStream(File.OpenRead(path), 1 << 20); var b = new byte[Frame];
            while (f.ReadAtLeast(b, Frame, throwOnEndOfStream: false) == Frame)
            {
                if (b[0] != 0x1A || b[1] != 0xCF || b[2] != 0xFC || b[3] != 0x1D) continue;
                var vc = (b[5] >> 1) & 7; if (vc != 1) continue;
                var fhp = ((b[8] & 7) << 8) | b[9]; var count = b[7];
                if (!buf.TryGetValue(vc, out var bf)) { buf[vc] = bf = new List<byte>(); last[vc] = -1; }
                if (last[vc] >= 0 && count != ((last[vc] + 1) & 255)) { bf.Clear(); synced.Remove(vc); }
                last[vc] = count;
                if (fhp == 2046) continue;
                if (!synced.Contains(vc)) { if (fhp >= DataLen) continue; bf.Clear(); for (var i = fhp; i < DataLen; i++) bf.Add(b[DataAt + i]); synced.Add(vc); }
                else for (var i = 0; i < DataLen; i++) bf.Add(b[DataAt + i]);
                var at = 0;
                while (bf.Count - at >= 6)
                {
                    var len = 7 + ((bf[at + 4] << 8) | bf[at + 5]); if (bf.Count - at < len) break;
                    yield return (vc, bf.GetRange(at, len).ToArray()); at += len;
                }
                bf.RemoveRange(0, at);
            }
        }

        /// <summary>MAESTRO pictures from a file of SciSat-1 frames.</summary>
        public static IReadOnlyList<string> Decode(string path, string outDir, Action<string>? log = null)
        {
            var files = new List<string>(); Directory.CreateDirectory(outDir);
            var all = Packets(path).ToList();
            var mae = all.Where(q => q.Vc == 1 && (((q.Packet[0] & 7) << 8) | q.Packet[1]) == 102).Select(q => q.Packet).ToList();
            if (mae.Count > 0)
                try
                {
                    var (a, b) = Maestro(mae);
                    if (a.Count >= 4) files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, "maestro_1.png"), a));
                    if (b.Count >= 4) files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, "maestro_2.png"), b));
                    log?.Invoke($"MAESTRO: {a.Count} + {b.Count} righe");
                }
                catch (Exception ex) { log?.Invoke("MAESTRO non riuscito: " + ex.Message); }
            return files;
        }
    }
}
