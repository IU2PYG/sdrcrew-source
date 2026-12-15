using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// SEM-2, the charged-particle monitor of the NOAA POES satellites, from the TIP frames of HRPT: bytes 20 and 21 of every TIP frame, bit-inverted, shared among
    /// 62 channels according to the minor frame number (0..319, one every 0.1 s). Channel map as documented by SatDump's reader, channel names as in its products.
    /// Verified on a public NOAA-19 recording against the Sat Archive's reference product: 59 channels identical, the other 3 identical except that the
    /// reference holds one more sample at the end. Raw bytes (or 4-bit values) only: no fluxes.
    /// </summary>
    public static class NoaaSem
    {
        public const int Channels = 62;
        public static readonly string[] Names =
        {
            "0P1","0P2","0P3","0P4","0P5","0P6","0E1","0E2","0E3","9P1","9P2","9P3","9P4","9P5","9P6","9E1","9E2","9E3","P6","P7","P8","P9",
            "0DE1","0DE2","0DE3","0DE4","3DE1","3DE2","3DE3","3DE4","0DP1","0DP2","0DP3","0DP4","3DP1","3DP2","3DP3","3DP4",
            "0EFL","3EFL","0PFL","3PFL","0EFH","3EFH","0PFH","3PFH","0EM","3EM","0PM","3PM","0DEM","3DEM","0DPM","3DPM",
            "0PBKL","0PBKH","3PBKL","3PBKH","0EBKL","0EBKH","3EBKL","3EBKH",
        };

        /// <summary>One reading; DayOfYear and TimeOfDay are null until a frame carrying the clock has been seen.</summary>
        public sealed record Sample(int Channel, byte Value, int? DayOfYear, TimeSpan? TimeOfDay);

        public static List<Sample> FromWords(ushort[] w) => FromFrames(NoaaHirs.InstrumentFrames(w, type: 1));

        public static List<Sample> FromFrames(IEnumerable<byte[]> tips)
        {
            var samples = new List<Sample>();
            int? day = null; long clock = 0;
            foreach (var tip in tips)
            {
                var mf = ((tip[4] & 1) << 8) | tip[5];
                if (mf > 319) continue;
                if (mf == 0)
                {
                    day = (tip[8] << 1) | (tip[9] >> 7);
                    clock = ((long)(tip[9] & 7) << 24) | ((long)tip[10] << 16) | ((long)tip[11] << 8) | tip[12];
                }
                TimeSpan? time = day == null || clock >= 86_400_000 ? null : TimeSpan.FromMilliseconds(clock + mf * 100);
                void Put(int channel, int value) => samples.Add(new Sample(channel, (byte)value, day, time));
                int a = (byte)~tip[20], b = (byte)~tip[21], m = mf % 20;

                // particle counters
                if (m == 0) Put(0, b);
                else if (m < 10) { Put(2 * m - 1, a); Put(2 * m, b); }
                else if (m == 10) { Put(19, a); Put((mf + 10) % 40 == 0 ? 20 : 21, b); }
                // electron spectra
                else if (m is 11 or 12 && mf / 20 < 14) { var n = ((m - 11) * 2 + 4 * mf / 20) % 16 + 22; Put(n, a); Put(n + 1, b); }
                // total flux: only at the start of a major frame
                else if (m > 12 && mf < 17) { var n = 2 * (m - 13) + 38; Put(n, a); Put(n + 1, b); }
                else if (m == 17) { Put(46, a >> 4); Put(48, a & 15); Put(50, b); }
                else if (m == 18) { Put(52, a); Put(47, b >> 4); Put(49, b & 15); }
                else if (m == 19) { Put(51, a); Put(53, b); }
                // backgrounds, once per major frame
                switch (mf)
                {
                    case 292: Put(54, a); Put(55, b); break;
                    case 311 or 312: Put(mf - 255, b); break;
                    case 291: Put(58, a); Put(60, b); break;
                    case 280: Put(59, a); break;
                    case 300: Put(61, a); break;
                }
            }
            return samples;
        }

        /// <summary>Writes noaa_sem.csv (day of year, UTC time, channel, value); null if there is nothing to write.</summary>
        public static string? Save(IReadOnlyList<Sample> samples, string outDir, Action<string>? log = null)
        {
            if (samples.Count == 0) return null;
            var csv = new StringBuilder("day;utc;channel;value").AppendLine();
            foreach (var s in samples)
                csv.Append(s.DayOfYear).Append(';').Append(s.TimeOfDay?.ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture)).Append(';').Append(Names[s.Channel]).Append(';').Append(s.Value).AppendLine();
            Directory.CreateDirectory(outDir);
            var path = Path.Combine(outDir, "noaa_sem.csv");
            File.WriteAllText(path, csv.ToString());
            log?.Invoke($"SEM: {samples.Count} letture di particelle in noaa_sem.csv (valori grezzi)");
            return path;
        }
    }
}
