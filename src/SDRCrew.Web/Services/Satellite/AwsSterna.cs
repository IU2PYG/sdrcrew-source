using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// The microwave radiometer (19 channels, 145 views per line) of the Arctic Weather Satellite, from its L-band direct broadcast frames:
    /// 1279-byte CADUs (1115-byte TM transfer frames), spacecraft 104, virtual channel 2, APID 100. A line is one packet cut in four segments;
    /// views are 40 bytes apart, last view first, 19 little-endian counts each. The layout was worked out from a public recording and checked against
    /// the Sat Archive's pictures of it
    /// (2561 complete lines identical, 112 partial ones equal where received, 1 partial one wrong; the reference has some 90 lines more). Raw counts only: no calibration, no geolocation, no navigation telemetry.
    /// </summary>
    public static class AwsSterna
    {
        public const int CaduBytes = 1279, FrameBytes = 1115, Channels = 19, Views = 145;
        private const int Apid = 100, HeaderBytes = 23, SegmentBytes = 2048, FirstValue = 1799, ViewBytes = 40;
        private static readonly byte[] Marker = { 0x1A, 0xCF, 0xFC, 0x1D };

        public static bool Looks(string path)
        {
            if (!File.Exists(path)) return false;
            using var f = File.OpenRead(path);
            var b = new byte[CaduBytes + 4];
            return f.ReadAtLeast(b, b.Length, throwOnEndOfStream: false) == b.Length && b.AsSpan(0, 4).SequenceEqual(Marker) && b.AsSpan(CaduBytes, 4).SequenceEqual(Marker)
                && (((b[4] << 8 | b[5]) >> 4) & 0x3FF) == 104;      // the spacecraft: CryoSat sends frames of the same length
        }

        /// <summary>The transfer frames of a file of CADUs; where the marker is not at the expected place it is searched for.</summary>
        public static IEnumerable<byte[]> ReadFrames(string path)
        {
            using var f = new BufferedStream(File.OpenRead(path), 1 << 20);
            uint window = 0;
            int c;
            while ((c = f.ReadByte()) >= 0)
            {
                window = (window << 8) | (uint)c;
                if (window != 0x1ACFFC1D) continue;
                var frame = new byte[FrameBytes];
                if (f.ReadAtLeast(frame, FrameBytes, throwOnEndOfStream: false) != FrameBytes) yield break;
                window = 0;
                yield return frame;
                f.Seek(CaduBytes - 4 - FrameBytes, SeekOrigin.Current);          // the check symbols
            }
        }

        /// <summary>The science packets of a series of transfer frames.</summary>
        public static IEnumerable<byte[]> Packets(IEnumerable<byte[]> frames)
        {
            var buffer = new List<byte>();
            var open = false;
            var last = -1;
            var done = new List<byte[]>();
            void Take()
            {
                var at = 0;
                while (buffer.Count - at >= 6)
                {
                    var n = 7 + ((buffer[at + 4] << 8) | buffer[at + 5]);
                    if (buffer.Count - at < n) break;
                    if ((((buffer[at] & 7) << 8) | buffer[at + 1]) == Apid) done.Add(buffer.GetRange(at, n).ToArray());
                    at += n;
                }
                buffer.RemoveRange(0, at);
            }
            foreach (var f in frames)
            {
                if ((((f[0] << 8 | f[1]) >> 4) & 0x3FF) != 104 || ((f[1] >> 1) & 7) != 2) continue;
                if (last >= 0 && f[3] != ((last + 1) & 0xFF)) { buffer.Clear(); open = false; }
                last = f[3];
                var first = ((f[4] << 8) | f[5]) & 0x7FF;
                if (first == 0x7FE) continue;                                      // idle
                var zone = new ArraySegment<byte>(f, 6, FrameBytes - 6);
                if (first < zone.Count)
                {
                    if (open) { buffer.AddRange(zone.Slice(0, first)); Take(); }
                    buffer.Clear(); buffer.AddRange(zone.Slice(first)); open = true; Take();
                }
                else if (open) { buffer.AddRange(zone); Take(); }
                foreach (var p in done) yield return p;
                done.Clear();
            }
        }

        /// <summary>The lines as [channel][view]. A line begins with its first segment (as the reference does); views after a lost segment stay 0.</summary>
        public static List<ushort[][]> Lines(IEnumerable<byte[]> packets)
        {
            var list = packets.Where(p => p.Length > HeaderBytes).ToList();
            static int Sequence(byte[] p) => ((p[2] & 0x3F) << 8) | p[3];
            static int Flags(byte[] p) => p[2] >> 6;                              // 1 first segment, 0 middle, 2 last

            var lines = new List<ushort[][]>();
            var segments = new byte[]?[4];
            var count = 0;                                                        // segments of the line in progress, from the first one on
            int Byte(int at)
            {
                var i = HeaderBytes + at % SegmentBytes;
                return at / SegmentBytes < count && i < segments[at / SegmentBytes]!.Length ? segments[at / SegmentBytes]![i] : -1;
            }
            void Close()
            {
                if (count == 0) return;
                var line = Enumerable.Range(0, Channels).Select(_ => new ushort[Views]).ToArray();
                for (var view = 0; view < Views; view++)
                    for (var channel = 0; channel < Channels; channel++)
                    {
                        var at = FirstValue + (Views - 1 - view) * ViewBytes + 2 * channel;
                        int low = Byte(at), high = Byte(at + 1);
                        if (low >= 0 && high >= 0) line[channel][view] = (ushort)(low | high << 8);
                    }
                lines.Add(line); count = 0;
            }

            foreach (var p in list)
            {
                if (Flags(p) == 1) { Close(); segments[0] = p; count = 1; }
                else if (count is > 0 and < 4 && Sequence(p) == ((Sequence(segments[count - 1]!) + 1) & 0x3FFF)) { segments[count++] = p; if (Flags(p) == 2) Close(); }
                else Close();
            }
            Close();
            return lines;
        }

        /// <summary>One PNG per channel (sterna_01.png ... sterna_19.png).</summary>
        public static IReadOnlyList<string> Decode(string path, string outDir, Action<string>? log = null)
        {
            var files = new List<string>();
            var lines = Lines(Packets(ReadFrames(path)));
            if (lines.Count < 8) return files;
            Directory.CreateDirectory(outDir);
            for (var c = 0; c < Channels; c++)
                files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"sterna_{c + 1:00}.png"), lines.Select(l => l[c]).ToList(), zeroIsMissing: true));
            log?.Invoke($"Radiometro a microonde: {lines.Count} righe, {Channels} canali (conteggi grezzi)");
            return files;
        }
    }
}
