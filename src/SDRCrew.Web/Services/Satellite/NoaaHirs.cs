using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// HIRS/4, the infrared sounder of the NOAA POES satellites, from the HRPT minor frames: when the ID word says TIP (bits 7-8 = 1), words 104..623 are five
    /// 104-byte TIP frames (the upper 8 bits of each word). 36 bytes of a TIP frame are one HIRS element: encoder position, element number and 20 channels of
    /// 13 bits from bit 26. Byte positions, channel order and the sign rule as documented by SatDump's reader.
    /// Verified on a public NOAA-19 recording against the Sat Archive's reference pictures: 6344 of the 6386 earth elements are identical on 19 channels;
    /// channel 9 is empty in the reference, so it is not verified. Raw counts only: no radiances, temperatures or map.
    /// </summary>
    public static class NoaaHirs
    {
        public const int Channels = 20, Elements = 56;
        private static readonly int[] Position = { 16, 17, 22, 23, 26, 27, 30, 31, 34, 35, 38, 39, 42, 43, 54, 55, 58, 59, 62, 63, 66, 67, 70, 71, 74, 75, 78, 79, 82, 83, 84, 85, 88, 89, 92, 93 };
        // the n-th 13-bit word of an element belongs to this channel (0 = channel 1)
        private static readonly int[] ChannelOfWord = { 0, 16, 1, 2, 12, 3, 17, 10, 18, 6, 7, 19, 9, 13, 5, 4, 14, 11, 15, 8 };
        private static readonly int[] Sync = { 0x284, 0x16F, 0x35C, 0x19D, 0x20F, 0x095 };

        /// <summary>One earth view: element 0..55 along the scan and its 20 counts, indexed by channel.</summary>
        public sealed record Element(int Line, int Number, ushort[] Counts, DateTime? Time = null);

        /// <summary>The element of a 104-byte TIP frame; null for calibration views and frames whose numbers do not agree.</summary>
        public static (int Number, ushort[] Counts)? Read(ReadOnlySpan<byte> tip)
        {
            Span<byte> e = stackalloc byte[36];
            for (var i = 0; i < e.Length; i++) e[i] = tip[Position[i]];
            var number = ((e[2] & 31) << 1) | (e[3] >> 7);
            var minorFrame = ((tip[4] & 1) << 8) | tip[5];
            // an earth view: valid flag, encoder one step ahead of the element, element in step with the TIP minor frame counter
            if (number >= Elements || (e[35] & 2) == 0 || e[0] != number + 1 || number != minorFrame % 64 - 1) return null;
            var counts = new ushort[Channels];
            for (var w = 0; w < Channels; w++)
            {
                var value = 0;
                for (var bit = 26 + 13 * w; bit < 39 + 13 * w; bit++) value = (value << 1) | ((e[bit >> 3] >> (7 - (bit & 7))) & 1);
                var magnitude = value & 0x0FFF;
                counts[ChannelOfWord[w]] = (ushort)((value >> 12) == 1 ? magnitude + 4095 : 4096 - magnitude);
            }
            return (number, counts);
        }

        /// <summary>The 104-byte instrument frames of a stream of HRPT 10-bit words: type 1 = TIP, type 3 = AIP (bits 7-8 of the ID word).</summary>
        public static IEnumerable<byte[]> InstrumentFrames(ushort[] w, int type) => InstrumentFramesTimed(w, type).Select(f => f.Frame);

        /// <summary>Like <see cref="InstrumentFrames"/>, with the day of the year and millisecond of the minor frame that carried each instrument frame (words 9-12).</summary>
        public static IEnumerable<(byte[] Frame, int Day, long Ms)> InstrumentFramesTimed(ushort[] w, int type)
        {
            var pos = 0;
            while (pos + NoaaHrpt.FrameWords <= w.Length)
            {
                var match = 0;
                for (var k = 0; k < Sync.Length; k++) if (w[pos + k] == Sync[k]) match++;
                if (match < 5) { pos++; continue; }
                if (((w[pos + 6] >> 7) & 3) == type)
                {
                    var day = w[pos + 8] >> 1; var ms = ((long)(w[pos + 9] & 0x7F) << 20) | ((long)w[pos + 10] << 10) | w[pos + 11];
                    for (var f = 0; f < 5; f++)
                    {
                        var frame = new byte[104];
                        for (var j = 0; j < frame.Length; j++) frame[j] = (byte)(w[pos + 103 + 104 * f + j] >> 2);
                        yield return (frame, day, ms);
                    }
                }
                pos += NoaaHrpt.FrameWords;
            }
        }

        /// <summary>The earth views of a stream of HRPT 10-bit words.</summary>
        public static List<Element> FromWords(ushort[] w) => FromFrames(InstrumentFrames(w, type: 1));

        /// <summary>The earth views with the UTC of the minor frame that carried them (the year is not in the frame).</summary>
        public static List<Element> FromWordsTimed(ushort[] w, int year)
        {
            var elements = new List<Element>(); int line = 0, last = -1;
            foreach (var (tip, day, ms) in InstrumentFramesTimed(w, 1))
            {
                if (Read(tip) is not { } view) continue;
                if (view.Number <= last) line++;
                last = view.Number;
                DateTime? t = day >= 1 && day <= 366 && ms < 86_400_000 ? new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(day - 1).AddMilliseconds(ms) : null;
                elements.Add(new Element(line, view.Number, view.Counts, t));
            }
            return elements;
        }

        /// <summary>
        /// Maps of some channels. A scan takes 6.4 s and its 56 earth views 0.1 s each; the time of a scan is the median over its views of (frame time - the view's offset from the middle one),
        /// so a few damaged time codes do not matter. Channel 8 (11.1 micron window) and channel 20 (visible) by default.
        /// </summary>
        public static IReadOnlyList<string> Maps(IReadOnlyList<Element> elements, string tle1, string tle2, string outDir, Action<string>? log = null, int[]? channels = null)
        {
            var files = new List<string>(); if (elements.Count < Elements * 8) return files;
            const double ViewSeconds = 0.1; var lines = elements[^1].Line + 1;
            var times = new List<DateTime>(); var rows = Enumerable.Range(0, Channels).Select(_ => new List<ushort[]>()).ToArray();
            for (var l = 0; l < lines; l++)
            {
                var views = elements.Where(e => e.Line == l).ToList();
                var offs = views.Where(e => e.Time != null).Select(e => e.Time!.Value.AddSeconds(-(e.Number - 27.5) * ViewSeconds)).OrderBy(t => t).ToList();
                if (views.Count < 20 || offs.Count == 0) continue;
                times.Add(offs[offs.Count / 2]);
                for (var c = 0; c < Channels; c++) { var r = new ushort[Elements]; foreach (var e in views) r[Elements - 1 - e.Number] = e.Counts[c]; rows[c].Add(r); }
            }
            times = JpssViirs.CleanTimes(times, 6.4);
            var dt = Enumerable.Range(0, Elements).Select(k => (27.5 - k) * ViewSeconds).ToArray();      // column k = element 55 - k
            return SwathGeo.MapChannels("hirs", times, rows.Select(r => (IReadOnlyList<ushort[]>)r).ToList(), channels ?? new[] { 7, 19 }, 1.8, tle1, tle2, outDir, log, 1, 1, 0, null, dt);
        }

        /// <summary>The earth views of a series of TIP frames.</summary>
        public static List<Element> FromFrames(IEnumerable<byte[]> tips)
        {
            var elements = new List<Element>();
            int line = 0, last = -1;
            foreach (var tip in tips)
            {
                if (Read(tip) is not { } view) continue;
                if (view.Number <= last) line++;
                last = view.Number;
                elements.Add(new Element(line, view.Number, view.Counts));
            }
            return elements;
        }

        /// <summary>One PNG per channel (hirs_01.png ... hirs_20.png), 56 pixels across; views not received and calibration scans stay black or are left out.</summary>
        public static IReadOnlyList<string> Save(IReadOnlyList<Element> elements, string outDir, Action<string>? log = null)
        {
            var files = new List<string>();
            if (elements.Count < Elements * 4) return files;
            var lines = elements[^1].Line + 1;
            for (var c = 0; c < Channels; c++)
            {
                var rows = Enumerable.Range(0, lines).Select(_ => new ushort[Elements]).ToList();
                foreach (var e in elements) rows[e.Line][Elements - 1 - e.Number] = e.Counts[c];
                files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"hirs_{c + 1:00}.png"), rows, zeroIsMissing: true));
            }
            log?.Invoke($"HIRS: {lines} scansioni, {elements.Count} viste della Terra su 20 canali (conteggi grezzi)");
            return files;
        }
    }
}
