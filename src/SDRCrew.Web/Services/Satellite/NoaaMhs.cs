using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// MHS, the microwave humidity sounder of NOAA-19, from the AIP frames of HRPT. Byte 7 of an AIP frame is its place (0..79) in a cycle of 80, bytes 48..97
    /// carry the instrument interface unit data and bytes 98..101, when the place is a multiple of 20, the major cycle number. One cycle holds three scan
    /// lines in 1286-byte science packets, with 90 views of five 16-bit channels from byte 49 (12 bytes per view). Layout as documented by SatDump's reader.
    /// Verified on a public NOAA-19 recording against the Sat Archive's reference pictures: all 303 lines of the five channels are identical.
    /// Raw counts only.
    /// </summary>
    public static class NoaaMhs
    {
        private const int CycleFrames = 80, DataBytes = 50, PacketBytes = 1286;

        /// <summary>Scan lines in the same form as <see cref="MetopMhs.Row"/>: [channel][column], column 0 being the last view.</summary>
        public static List<ushort[][]> FromWords(ushort[] w) => FromFrames(NoaaHirs.InstrumentFrames(w, type: 3));

        /// <summary>The scan lines with the UTC of each (three per cycle of 80 frames, 8/3 s apart; the cycle start is the median over its frames of the minor frame time minus the place in the cycle times 0.1 s).</summary>
        public static List<(DateTime Utc, ushort[][] Line)> FromWordsTimed(ushort[] w, int year)
        {
            var frames = NoaaHirs.InstrumentFramesTimed(w, type: 3).ToList();
            var result = new List<(DateTime, ushort[][])>();
            var data = new byte[CycleFrames * DataBytes]; var starts = new List<double>();
            uint major = 0, last = 0;
            void Flush()
            {
                if (starts.Count == 0) { starts.Clear(); return; }
                var s0 = starts.OrderBy(x => x).ElementAt(starts.Count / 2);
                var t0 = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(s0);
                for (var p = 0; p < 3; p++) result.Add((t0.AddSeconds(p * 8.0 / 3), Line(data, p)));
                starts.Clear();
            }
            foreach (var (aip, day, ms) in frames)
            {
                var place = aip[7];
                if (place % 20 == 0) major = (uint)((aip[98] << 24) | (aip[99] << 16) | (aip[100] << 8) | aip[101]);
                if (major < last) last = major;
                if (major > last) { last = major; Flush(); Array.Clear(data); }
                if (place < CycleFrames)
                {
                    Array.Copy(aip, 48, data, place * DataBytes, DataBytes);
                    if (day >= 1 && day <= 366 && ms < 86_400_000) starts.Add((day - 1) * 86_400_000.0 + ms - place * 100.0);
                }
            }
            return result;
        }

        /// <summary>The raw science packets (three per cycle), with the UTC like <see cref="FromWordsTimed"/>.</summary>
        public static List<(DateTime Utc, byte[] Packet)> PacketsTimed(ushort[] w, int year)
        {
            var frames = NoaaHirs.InstrumentFramesTimed(w, type: 3).ToList();
            var result = new List<(DateTime, byte[])>();
            var data = new byte[CycleFrames * DataBytes]; var starts = new List<double>();
            uint major = 0, last = 0;
            void Flush()
            {
                if (starts.Count > 0)
                {
                    var t0 = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(starts.OrderBy(x => x).ElementAt(starts.Count / 2));
                    for (var p = 0; p < 3; p++) result.Add((t0.AddSeconds(p * 8.0 / 3), Packet(data, p)));
                }
                starts.Clear();
            }
            foreach (var (aip, day, ms) in frames)
            {
                var place = aip[7];
                if (place % 20 == 0) major = (uint)((aip[98] << 24) | (aip[99] << 16) | (aip[100] << 8) | aip[101]);
                if (major < last) last = major;
                if (major > last) { last = major; Flush(); Array.Clear(data); }
                if (place < CycleFrames)
                {
                    Array.Copy(aip, 48, data, place * DataBytes, DataBytes);
                    if (day >= 1 && day <= 366 && ms < 86_400_000) starts.Add((day - 1) * 86_400_000.0 + ms - place * 100.0);
                }
            }
            return result;
        }

        /// <summary>Maps of channels 1 and 2 (the window channels).</summary>
        public static IReadOnlyList<string> Maps(IReadOnlyList<(DateTime Utc, ushort[][] Line)> lines, string tle1, string tle2, string outDir, Action<string>? log = null, double dtSeconds = 0)
        {
            if (lines.Count < 20) return Array.Empty<string>();
            var times = JpssViirs.CleanTimes(lines.Select(l => l.Utc).ToList(), 8.0 / 3);
            return SwathGeo.MapChannels("mhs", times, Enumerable.Range(0, MetopMhs.Channels).Select(c => (IReadOnlyList<ushort[]>)lines.Select(l => l.Line[c]).ToList()).ToList(), new[] { 0, 1 }, 10.0 / 9, tle1, tle2, outDir, log, 1, 1, 0, null, null, dtSeconds);
        }

        public static List<ushort[][]> FromFrames(IEnumerable<byte[]> aips)
        {
            var lines = new List<ushort[][]>();
            var data = new byte[CycleFrames * DataBytes];
            uint major = 0, last = 0;
            foreach (var aip in aips)
            {
                var place = aip[7];
                if (place % 20 == 0) major = (uint)((aip[98] << 24) | (aip[99] << 16) | (aip[100] << 8) | aip[101]);
                if (major < last) last = major;
                if (major > last)
                {
                    // a new cycle begins: the three lines of the one just collected
                    last = major;
                    for (var p = 0; p < 3; p++) lines.Add(Line(data, p));
                    Array.Clear(data);
                }
                if (place < CycleFrames) Array.Copy(aip, 48, data, place * DataBytes, DataBytes);
            }
            return lines;
        }

        // where the n-th science packet of a cycle lies: first byte and length in the collected data (each frame contributes its 50 bytes in a row)
        private static ushort[][] Line(byte[] data, int n) => Views(Packet(data, n));

        /// <summary>The n-th (0..2) 1286-byte science packet of a cycle of 80 frames.</summary>
        internal static byte[] Packet(byte[] data, int n)
        {
            var (start, length) = n switch
            {
                0 => (0 * DataBytes + 48, 2 + 25 * DataBytes + 34),     // frame 0 byte 96 .. frame 26 byte 81
                1 => (27 * DataBytes + 32, 18 + 25 * DataBytes + 18),   // frame 27 byte 80 .. frame 53 byte 65
                _ => (54 * DataBytes + 14, 36 + 25 * DataBytes),        // frame 54 byte 62 .. frame 79 byte 97
            };
            var packet = new byte[PacketBytes];
            Array.Copy(data, start, packet, 0, Math.Min(length, PacketBytes));
            return packet;
        }

        private static ushort[][] Views(byte[] packet)
        {
            var line = new ushort[MetopMhs.Channels][];
            for (var c = 0; c < line.Length; c++)
            {
                line[c] = new ushort[MetopMhs.Views];
                for (var v = 0; v < MetopMhs.Views; v++)
                {
                    var at = 49 + 12 * v + 2 * (c + 1);
                    line[c][MetopMhs.Views - 1 - v] = (ushort)((packet[at] << 8) | packet[at + 1]);
                }
            }
            return line;
        }
    }
}
