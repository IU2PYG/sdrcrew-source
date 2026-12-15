using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// MWHS-2 (microwave humidity sounder, 15 channels of 98 views) and ERM (Earth radiation instrument, 151 values a line) of FengYun-3C, from the
    /// AHRPT frames: space packets of virtual channel 12, APID 16 and APID 5, one line per packet time. Layout as documented by SatDump's readers.
    /// Compared on one public FY-3C recording with the Sat Archive's pictures: ERM and MWHS-2 channels 1-3 identical on every line we rebuild, the other
    /// channels identical except for a few lines (at most 7 of 318); the reference holds one more line at the end. Raw counts only; FY-3D not tested.
    /// </summary>
    public static class Fy3Sounders
    {
        public const int MwhsChannels = 15, MwhsWidth = 98, ErmWidth = 151, VirtualChannel = 12;
        private const int VcduBytes = 892;

        public sealed record Result(List<ushort[][]> Mwhs, List<ushort[]> Erm);

        /// <summary>Spacecraft id of a VCDU (50 = FY-3B, 51 = FY-3C, 52 = FY-3D).</summary>
        public static int SpacecraftId(byte[] vcdu) => ((vcdu[0] & 0x3F) << 2) | (vcdu[1] >> 6);

        public static bool Looks(IEnumerable<byte[]> vcdus) => vcdus.Count(v => (v[1] & 0x3F) == VirtualChannel && SpacecraftId(v) is 51 or 52) >= 20;

        /// <summary>The space packets of virtual channel 12 of FY-3C/D.</summary>
        public static IEnumerable<byte[]> Packets(IEnumerable<byte[]> vcdus) =>
            SpacePackets.Read(vcdus.Where(v => v.Length >= VcduBytes && SpacecraftId(v) is 51 or 52), VirtualChannel, headerAt: 8, zoneStart: 10);

        public static Result Decode(IEnumerable<byte[]> vcdus)
        {
            var mwhs = new SortedDictionary<ulong, ushort[][]>();
            var erm = new SortedDictionary<ulong, ushort[]>();
            ulong line = 0;
            foreach (var p in Packets(vcdus))
            {
                if (p.Length < 1024) continue;
                var apid = ((p[0] & 7) << 8) | p[1];
                if (apid is not (5 or 16)) continue;
                ulong time = 0;
                for (var i = 6; i < 14; i++) time = (time << 8) | p[i];
                if (apid == 5) { erm[time] = Words(p, 108, ErmWidth); continue; }

                // the marker says which four channels (three in the last) the packet carries; only the first opens a line
                var marker = (p[41] >> 2) & 3;
                if (marker == 0) { if (!mwhs.ContainsKey(time)) mwhs[time] = Enumerable.Range(0, MwhsChannels).Select(_ => new ushort[MwhsWidth]).ToArray(); line = time; }
                if (!mwhs.TryGetValue(time, out var rows) && !mwhs.TryGetValue(line, out rows)) continue;
                for (var c = 0; c < (marker < 3 ? 4 : 3); c++) rows[4 * marker + c] = Words(p, 56 + 2 * 106 * c, MwhsWidth);
            }
            return new Result(mwhs.Values.ToList(), erm.Values.ToList());
        }

        private static ushort[] Words(byte[] p, int at, int n)
        {
            var w = new ushort[n];
            for (var i = 0; i < n; i++) w[i] = (ushort)((p[at + 2 * i] << 8) | p[at + 2 * i + 1]);
            return w;
        }

        /// <summary>One PNG per MWHS-2 channel (mwhs2_01.png ... mwhs2_15.png) and erm.png.</summary>
        public static IReadOnlyList<string> Save(Result r, string outDir, Action<string>? log = null)
        {
            var files = new List<string>();
            if (r.Mwhs.Count < 8 && r.Erm.Count < 8) return files;
            Directory.CreateDirectory(outDir);
            if (r.Mwhs.Count >= 8)
                for (var c = 0; c < MwhsChannels; c++)
                    files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"mwhs2_{c + 1:00}.png"), r.Mwhs.Select(l => l[c]).ToList(), zeroIsMissing: true));
            if (r.Erm.Count >= 8) files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, "erm.png"), r.Erm, zeroIsMissing: true));
            log?.Invoke($"FY-3: MWHS-2 {r.Mwhs.Count} righe, ERM {r.Erm.Count} righe (conteggi grezzi)");
            return files;
        }
    }
}
