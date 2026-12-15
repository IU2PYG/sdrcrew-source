using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// DSB, the 137 MHz beacon of the NOAA POES satellites, from a .tip file: the 104-byte TIP frames one after the other, each starting with ED E2.
    /// They are the TIP frames of HRPT, so HIRS and the SEM particle monitor are read the same way. Compared on one public NOAA-19 recording with the
    /// Sat Archive's products: SEM 62 channels identical; HIRS 5810 of 5887 views identical on 19 channels (channel 9 not verified).
    /// Only from frame files: the radio signal itself is not demodulated here. Raw counts only.
    /// </summary>
    public static class NoaaDsb
    {
        public const int FrameBytes = 104;

        /// <summary>A .tip file of whole frames: the sync starts at least 15 of the first 20.</summary>
        public static bool Looks(string path)
        {
            if (!Path.GetExtension(path).Equals(".tip", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return false;
            var first = ReadFrames(path).Take(20).ToList();
            return first.Count == 20 && first.Count(f => f[0] == 0xED && f[1] == 0xE2) >= 15;
        }

        public static IEnumerable<byte[]> ReadFrames(string path)
        {
            using var f = File.OpenRead(path);
            while (true)
            {
                var b = new byte[FrameBytes];
                if (f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) != b.Length) yield break;
                yield return b;
            }
        }

        /// <summary>HIRS pictures and the SEM particle counts of a .tip file.</summary>
        public static IReadOnlyList<string> Decode(string path, string outDir, Action<string>? log = null)
        {
            Directory.CreateDirectory(outDir);
            var files = new List<string>(NoaaHirs.Save(NoaaHirs.FromFrames(ReadFrames(path)), outDir, log));
            if (NoaaSem.Save(NoaaSem.FromFrames(ReadFrames(path)), outDir, log) is { } csv) files.Add(csv);
            return files;
        }
    }
}
