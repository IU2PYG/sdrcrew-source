using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// AMSU-A, the microwave temperature sounder of the NOAA POES satellites, from the AIP frames of HRPT. Bytes 8..33 of every AIP frame carry unit A1
    /// (channels 3..15) and bytes 34..47 unit A2 (channels 1 and 2), as byte pairs; a pair with an odd second byte (other than FFFF) is filler. Each unit's
    /// pairs form a stream of fixed-length blocks starting with FFFFFF (1240 and 312 bytes) with 30 views. Layout as documented by SatDump's reader.
    /// Verified on a public NOAA-19 recording against the Sat Archive's reference pictures: every decoded line is identical (91 of A1, 94 of A2),
    /// except that the reference's channel 2 repeats the high byte of our word. Raw counts only.
    /// </summary>
    public static class NoaaAmsuA
    {
        private const int Views = MetopAmsuA.Views;

        /// <summary>Lines in the same form as <see cref="MetopAmsuA.Row"/>: first channel number and [channel][column], column 0 being the last view.</summary>
        public static List<(int FirstChannel, ushort[][] Counts)> FromWords(ushort[] w) => FromFrames(NoaaHirs.InstrumentFrames(w, type: 3));

        /// <summary>The lines with the UTC of the minor frame that carried the middle of each block.</summary>
        public static List<(DateTime Utc, int FirstChannel, ushort[][] Counts)> FromWordsTimed(ushort[] w, int year)
        {
            var a1 = new List<byte>(); var a2 = new List<byte>(); var t1 = new List<double>(); var t2 = new List<double>();
            foreach (var (aip, day, ms) in NoaaHirs.InstrumentFramesTimed(w, type: 3))
            {
                var t = day >= 1 && day <= 366 && ms < 86_400_000 ? (day - 1) * 86_400_000.0 + ms : double.NaN;
                var n1 = a1.Count; Pairs(aip, 8, 26, a1); for (var i = n1; i < a1.Count; i++) t1.Add(t);
                var n2 = a2.Count; Pairs(aip, 34, 14, a2); for (var i = n2; i < a2.Count; i++) t2.Add(t);
            }
            var res = new List<(DateTime, int, ushort[][])>();
            foreach (var (stream, times, size, first, channels, start, stride) in new[] { (a1, t1, 1240, 3, 13, 16, 34), (a2, t2, 312, 1, 2, 12, 8) })
            {
                var rows = new List<(int, ushort[][])>(); var at = new List<int>();
                for (var p = 0; p + size <= stream.Count;)
                {
                    if (stream[p] != 0xFF || stream[p + 1] != 0xFF || stream[p + 2] != 0xFF) { p++; continue; }
                    at.Add(p); p += size;
                }
                var one = new List<(int, ushort[][])>(); Blocks(stream, size, first, channels, start, stride, one);
                for (var i = 0; i < one.Count && i < at.Count; i++)
                {
                    var tm = times.Skip(at[i]).Take(size).Where(x => !double.IsNaN(x)).OrderBy(x => x).ToList();
                    if (tm.Count == 0) continue;
                    res.Add((new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(tm[tm.Count / 2]), one[i].Item1, one[i].Item2));
                }
            }
            return res.OrderBy(r => r.Item1).ToList();
        }

        /// <summary>Seconds added to the time of the middle of a block to get the time of the nadir view: found by maximising the coast score on one NOAA-19 pass (best between -4 and -6), not calibrated.</summary>
        public const double DefaultDelay = -4.5;

        /// <summary>Maps of the window channels: unit A2 channels 1-2 and unit A1 channel 15 (89 GHz).</summary>
        public static IReadOnlyList<string> Maps(IReadOnlyList<(DateTime Utc, int FirstChannel, ushort[][] Counts)> rows, string tle1, string tle2, string outDir, Action<string>? log = null, double dtSeconds = DefaultDelay)
        {
            var files = new List<string>();
            foreach (var unit in rows.GroupBy(r => r.FirstChannel))
            {
                var l = unit.OrderBy(r => r.Utc).ToList(); if (l.Count < 20) continue;
                var times = JpssViirs.CleanTimes(l.Select(r => r.Utc).ToList(), 8.0);
                var nch = l[0].Counts.Length; var wanted = unit.Key == 1 ? new[] { 0, 1 } : new[] { nch - 1, 0 };
                files.AddRange(SwathGeo.MapChannels(unit.Key == 1 ? "amsu_a2" : "amsu_a1", times, Enumerable.Range(0, nch).Select(c => (IReadOnlyList<ushort[]>)l.Select(r => r.Counts[c]).ToList()).ToList(), wanted, 10.0 / 3, tle1, tle2, outDir, log, unit.Key, 1, 0, null, null, dtSeconds));
            }
            return files;
        }

        public static List<(int FirstChannel, ushort[][] Counts)> FromFrames(IEnumerable<byte[]> aips)
        {
            var a1 = new List<byte>(); var a2 = new List<byte>();
            foreach (var aip in aips)
            {
                Pairs(aip, 8, 26, a1);
                Pairs(aip, 34, 14, a2);
            }
            var rows = new List<(int FirstChannel, ushort[][] Counts)>();
            Blocks(a1, 1240, first: 3, channels: 13, start: 16, stride: 34, rows);
            Blocks(a2, 312, first: 1, channels: 2, start: 12, stride: 8, rows);
            return rows;
        }

        internal static void Pairs(byte[] aip, int from, int count, List<byte> stream)
        {
            for (var i = from; i < from + count; i += 2)
            {
                byte high = aip[i], low = aip[i + 1];
                if ((low & 1) == 0 || high == 0xFF || low == 0xFF) { stream.Add(high); stream.Add(low); }
            }
        }

        private static void Blocks(List<byte> s, int size, int first, int channels, int start, int stride, List<(int, ushort[][])> rows)
        {
            for (var p = 0; p + size <= s.Count;)
            {
                if (s[p] != 0xFF || s[p + 1] != 0xFF || s[p + 2] != 0xFF) { p++; continue; }
                var counts = new ushort[channels][];
                for (var c = 0; c < channels; c++)
                {
                    counts[c] = new ushort[Views];
                    for (var v = 0; v < Views; v++)
                    {
                        var at = p + start + stride * v + 2 * c;
                        counts[c][Views - 1 - v] = (ushort)((s[at] << 8) | s[at + 1]);
                    }
                }
                rows.Add((first, counts));
                p += size;
            }
        }
    }
}
