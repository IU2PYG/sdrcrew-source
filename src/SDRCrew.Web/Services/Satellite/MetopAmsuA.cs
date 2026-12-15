using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// AMSU-A, the microwave temperature sounder of the MetOp satellites: virtual channel 3, one space packet every 8 s from each of its two units,
    /// APID 39 (A1, channels 3..15) and APID 40 (A2, channels 1 and 2). From byte 28 the packet is a run of big-endian 16-bit words in which the value
    /// 0x0001 is filler. Without it there are 30 views per line: in A2 after 2 words, 4 words per view (channel 1, channel 2, two more); in A1 after
    /// 4 words, 17 words per view (13 channels, then four more). Found by matching a public MetOp-B recording with its reference product (Sat Archive):
    /// every line is identical, except that the reference's channel 2 repeats the high byte of our word. Raw counts only.
    /// </summary>
    public static class MetopAmsuA
    {
        public const int Vc = 3, ApidA1 = 39, ApidA2 = 40, Views = 30, Channels = 15;
        private const int A1Bytes = 2102, A2Bytes = 1142, FirstWord = 28;
        public const int A1Words = 617, A2Words = 153;
        // words left after removing the filler in an undamaged packet: with fewer, a real word was lost and the views would slide

        /// <summary>One line of one unit: the first channel number it holds (1 or 3) and [channel][column], column 0 being the last view of the scan.</summary>
        public static (int FirstChannel, ushort[][] Counts)? Row(ReadOnlySpan<byte> packet)
        {
            if (Words(packet) is not { } words) return null;
            var a1 = words.Length == A1Words;
            int skip = a1 ? 4 : 2, stride = a1 ? 17 : 4, channels = a1 ? 13 : 2;
            var counts = new ushort[channels][];
            for (var c = 0; c < channels; c++)
            {
                counts[c] = new ushort[Views];
                for (var v = 0; v < Views; v++) counts[c][Views - 1 - v] = words[skip + v * stride + c];
            }
            return (a1 ? 3 : 1, counts);
        }

        /// <summary>
        /// The data words of a packet of the right APID and length without the filler (0x0001): <see cref="A1Words"/> for A1 (more are cut to that), <see cref="A2Words"/> for A2; null if the packet is not
        /// one of these or lost a word. After the views: cold space views, the PRT temperature sensors, the warm target views and a check word (see <see cref="MetopAmsuCalibration"/>).
        /// </summary>
        public static ushort[]? Words(ReadOnlySpan<byte> packet)
        {
            if (packet.Length < 2) return null;
            var apid = ((packet[0] & 7) << 8) | packet[1];
            var a1 = apid == ApidA1 && packet.Length == A1Bytes;
            if (!a1 && !(apid == ApidA2 && packet.Length == A2Bytes)) return null;
            var words = new List<ushort>(packet.Length / 2);
            for (var i = FirstWord; i + 1 < packet.Length; i += 2)
            {
                var w = (ushort)((packet[i] << 8) | packet[i + 1]);
                if (w != 1) words.Add(w);
            }
            if (words.Count < (a1 ? A1Words : A2Words)) return null;
            return words.Take(a1 ? A1Words : A2Words).ToArray();
        }

        /// <summary>One PNG per channel (amsu_a_01.png ... amsu_a_15.png).</summary>
        public static IReadOnlyList<string> Save(IReadOnlyList<(int FirstChannel, ushort[][] Counts)> rows, string outDir, Action<string>? log = null)
        {
            var files = new List<string>();
            foreach (var unit in rows.GroupBy(r => r.FirstChannel).OrderBy(g => g.Key))
            {
                var lines = unit.ToList();
                if (lines.Count < 4) continue;
                for (var c = 0; c < lines[0].Counts.Length; c++)
                    files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"amsu_a_{unit.Key + c:00}.png"), lines.Select(l => l.Counts[c]).ToList()));
                log?.Invoke($"AMSU-A{(unit.Key == 1 ? 2 : 1)}: {lines.Count} righe, {lines[0].Counts.Length} canali (conteggi grezzi)");
            }
            return files;
        }
    }
}
