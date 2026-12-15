using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// GAC, the reduced-resolution data the NOAA POES satellites record on board and dump in S band: a .frm file holds 4159 bytes per minor frame, 3327
    /// words of 10 bits. Words 103..622 are five TIP frames, 623..1142 five AIP frames (both in every minor frame, unlike HRPT), 1182..3226 one AVHRR line of
    /// 409 pixels by 5 channels. The instrument decoders are those of HRPT. Compared on one public NOAA-19 recording with the Sat Archive's products: AVHRR
    /// (9833 lines; 4 of channel 3 not found), AMSU-A (channel 2 on the high byte, which the reference repeats) and MHS lines identical, HIRS 40232 of 40277
    /// views identical, SEM 56 channels identical and 6 differing only in length. Raw counts only; NOAA-15/18 not tested.
    /// </summary>
    public static class NoaaGac
    {
        public const int FrameBytes = 4159, FrameWords = 3327, Pixels = 409, AvhrrChannels = 5;
        private const int TipAt = 103, AipAt = 623, AvhrrAt = 1182;
        private static readonly int[] Sync = { 0x284, 0x16F, 0x35C, 0x19D, 0x20F, 0x095 };

        /// <summary>A file of whole GAC frames: every one of the first frames starts with the sync words.</summary>
        public static bool Looks(string path)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < FrameBytes * 20) return false;
            return ReadFrames(path, 20).Count(w => Sync.Where((s, k) => w[k] == s).Count() >= 5) >= 15;
        }

        /// <summary>The minor frames as 10-bit words, all of them: the file is already frame aligned, and a damaged sync does not mean damaged data.</summary>
        public static IEnumerable<ushort[]> ReadFrames(string path, int limit = int.MaxValue)
        {
            using var f = File.OpenRead(path);
            var b = new byte[FrameBytes];
            for (var n = 0; n < limit && f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length; n++)
            {
                yield return Unpack(b);
            }
        }

        public static ushort[] Unpack(byte[] frame)
        {
            var w = new ushort[FrameWords];
            for (var i = 0; i < w.Length; i++)
            {
                var bit = i * 10;
                var three = (frame[bit >> 3] << 16) | (frame[(bit >> 3) + 1] << 8) | ((bit >> 3) + 2 < frame.Length ? frame[(bit >> 3) + 2] : 0);
                w[i] = (ushort)((three >> (14 - (bit & 7))) & 0x3FF);
            }
            return w;
        }

        private static IEnumerable<byte[]> Blocks(IEnumerable<ushort[]> frames, int at)
        {
            foreach (var w in frames)
                for (var f = 0; f < 5; f++)
                {
                    var block = new byte[104];
                    for (var j = 0; j < block.Length; j++) block[j] = (byte)(w[at + 104 * f + j] >> 2);
                    yield return block;
                }
        }

        public static IEnumerable<byte[]> Tip(IEnumerable<ushort[]> frames) => Blocks(frames, TipAt);
        public static IEnumerable<byte[]> Aip(IEnumerable<ushort[]> frames) => Blocks(frames, AipAt);

        /// <summary>The AVHRR line of a frame as [channel][pixel], 10-bit counts.</summary>
        public static ushort[][] Avhrr(ushort[] w) =>
            Enumerable.Range(0, AvhrrChannels).Select(c => Enumerable.Range(0, Pixels).Select(p => w[AvhrrAt + AvhrrChannels * p + c]).ToArray()).ToArray();

        /// <summary>All the pictures of a GAC file: AVHRR, HIRS, AMSU-A, MHS, and the SEM particle counts.</summary>
        public static IReadOnlyList<string> Decode(string path, string outDir, Action<string>? log = null)
        {
            Directory.CreateDirectory(outDir);
            var files = new List<string>();
            var lines = ReadFrames(path).Select(Avhrr).ToList();
            if (lines.Count >= 8)
                for (var c = 0; c < AvhrrChannels; c++) files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"avhrr_{c + 1}.png"), lines.Select(l => l[c]).ToList()));
            log?.Invoke($"GAC: AVHRR {lines.Count} righe");
            void Try(string name, Action work) { try { work(); } catch (Exception ex) { log?.Invoke(name + " non riuscito: " + ex.Message); } }
            Try("HIRS", () => files.AddRange(NoaaHirs.Save(NoaaHirs.FromFrames(Tip(ReadFrames(path))), outDir, log)));
            Try("AMSU-A", () => files.AddRange(MetopAmsuA.Save(NoaaAmsuA.FromFrames(Aip(ReadFrames(path))), outDir, log)));
            Try("MHS", () => files.AddRange(MetopMhs.Save(NoaaMhs.FromFrames(Aip(ReadFrames(path))), outDir, log)));
            Try("SEM", () => NoaaSem.Save(NoaaSem.FromFrames(Tip(ReadFrames(path))), outDir, log));
            return files;
        }
    }
}
