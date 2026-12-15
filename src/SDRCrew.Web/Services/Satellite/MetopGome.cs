using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// GOME-2, the ultraviolet/visible spectrometer (ozone and trace gases) of the MetOp satellites: virtual channel 24, APID 384, one 18738-byte space packet
    /// every 0.375 s. The four main detectors are 1024 big-endian 16-bit pixels each, starting at bytes 2338, 4388, 6438 and 8488; 0xFFFF marks a pixel not
    /// read out in that packet. Found by matching a public MetOp-B recording with its reference product (Sat Archive, whose "channels" are overlapping pieces
    /// of these four): 2013 of the 2035 packets could be compared and agree on detectors 2..4 and on the first 659 pixels of detector 1.
    /// Raw counts only: no wavelengths, no calibration, no ozone, no map; the two polarisation detectors are not extracted.
    /// </summary>
    public static class MetopGome
    {
        public const int Vc = 24, Apid = 384, PacketBytes = 18738, Detectors = 4, Pixels = 1024;
        private static readonly int[] Start = { 2338, 4388, 6438, 8488 };

        /// <summary>The four spectra of one packet, [detector][pixel]; null if it is not a GOME-2 science packet.</summary>
        public static ushort[][]? Row(ReadOnlySpan<byte> packet)
        {
            if (packet.Length != PacketBytes || (((packet[0] & 7) << 8) | packet[1]) != Apid) return null;
            var spectra = new ushort[Detectors][];
            for (var d = 0; d < Detectors; d++)
            {
                spectra[d] = new ushort[Pixels];
                for (var i = 0; i < Pixels; i++) spectra[d][i] = (ushort)((packet[Start[d] + 2 * i] << 8) | packet[Start[d] + 2 * i + 1]);
            }
            return spectra;
        }

        /// <summary>One PNG per detector (gome_1.png ... gome_4.png): wavelength pixels across, one line per packet, pixels not read out in black.</summary>
        public static IReadOnlyList<string> Save(IReadOnlyList<ushort[][]> rows, string outDir, Action<string>? log = null)
        {
            var files = new List<string>();
            if (rows.Count < 8) return files;
            for (var d = 0; d < Detectors; d++)
                files.Add(MetopMhs.SaveChannel(Path.Combine(outDir, $"gome_{d + 1}.png"), rows.Select(r => r[d].Select(v => v == ushort.MaxValue ? (ushort)0 : v).ToArray()).ToList()));
            log?.Invoke($"GOME-2: {rows.Count} spettri per rivelatore (conteggi grezzi)");
            return files;
        }
    }
}
