using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// SEM, the charged-particle monitor of the MetOp satellites: virtual channel 3, APID 37, one 662-byte space packet every 32 s with 16 readings 2 s apart,
    /// each of 40 one-byte channels from byte 21, sent bit-inverted. Time of the first reading from the packet header (days since 2000 and milliseconds).
    /// Found by matching a public MetOp-B recording with its reference product (Sat Archive): all 384 x 40 counts identical.
    /// Raw counts only, channels numbered as in the packet: no particle energies, fluxes or map.
    /// </summary>
    public static class MetopSem
    {
        public const int Vc = 3, Apid = 37, PacketBytes = 662, Readings = 16, Channels = 40;
        private const int Start = 21;

        public sealed record Reading(DateTime TimeUtc, byte[] Counts);

        /// <summary>The 16 readings of one packet; null if it is not a SEM science packet.</summary>
        public static Reading[]? Packet(ReadOnlySpan<byte> packet)
        {
            if (packet.Length != PacketBytes || (((packet[0] & 7) << 8) | packet[1]) != Apid) return null;
            var days = (packet[6] << 8) | packet[7];
            var ms = (uint)((packet[8] << 24) | (packet[9] << 16) | (packet[10] << 8) | packet[11]);
            if (ms >= 86_401_000) return null;
            var first = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(days).AddMilliseconds(ms);
            var readings = new Reading[Readings];
            for (var n = 0; n < Readings; n++)
            {
                var counts = new byte[Channels];
                for (var c = 0; c < Channels; c++) counts[c] = (byte)~packet[Start + n * Channels + c];
                readings[n] = new Reading(first.AddSeconds(2 * n), counts);
            }
            return readings;
        }

        /// <summary>Writes sem.csv (one line per reading: UTC time and the 40 counts); null if there is nothing to write.</summary>
        public static string? Save(IReadOnlyList<Reading> readings, string outDir, Action<string>? log = null)
        {
            if (readings.Count == 0) return null;
            var csv = new StringBuilder("utc");
            for (var c = 1; c <= Channels; c++) csv.Append(";ch").Append(c);
            csv.AppendLine();
            foreach (var r in readings)
            {
                csv.Append(r.TimeUtc.ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
                foreach (var v in r.Counts) csv.Append(';').Append(v);
                csv.AppendLine();
            }
            Directory.CreateDirectory(outDir);
            var path = Path.Combine(outDir, "sem.csv");
            File.WriteAllText(path, csv.ToString());
            log?.Invoke($"SEM: {readings.Count} letture di particelle in sem.csv (conteggi grezzi)");
            return path;
        }
    }
}
