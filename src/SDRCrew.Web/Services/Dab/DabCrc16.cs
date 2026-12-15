using System;

namespace SDRCrew.Web.Services.Dab
{
    // FIB/FIG CRC per ETSI EN 300 401 Annex E: G(x) = x^16+x^12+x^5+1, MSb-first, all shift
    // register stages initialised to "1" (i.e. 0xFFFF), and the result complemented (1's
    // complement) before transmission - so a receiver just recomputes over the data bytes,
    // complements, and compares against the trailing 16-bit field bit-for-bit.
    public static class DabCrc16
    {
        private static readonly ushort[] Table = BuildTable();

        private static ushort[] BuildTable()
        {
            var table = new ushort[256];
            for (var i = 0; i < 256; i++)
            {
                var crc = (ushort)(i << 8);
                for (var b = 0; b < 8; b++)
                    crc = (ushort)((crc & 0x8000) != 0 ? (crc << 1) ^ 0x1021 : crc << 1);
                table[i] = crc;
            }
            return table;
        }

        // data: MSb-first bytes to check (CRC computed over these). Returns the complemented CRC.
        public static ushort Compute(ReadOnlySpan<byte> data)
        {
            ushort crc = 0xFFFF;
            foreach (var b in data)
                crc = (ushort)((crc << 8) ^ Table[((crc >> 8) ^ b) & 0xFF]);
            return (ushort)~crc;
        }
    }
}
