using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Tetra.Native
{
    public sealed record TetraNeighbourCell(int CellId, int ReselectionTypes, bool Synchronised, int CellLoad, int MainCarrier, long? FrequencyHz, int? Mcc, int? Mnc, int? LocationArea, int? ServiceDetails);

    /// <summary>D-NWRK-BROADCAST (EN 300 392-2 clause 18.4.1.4.1, table 18.2): what the cell says about itself and its neighbours.</summary>
    public sealed record TetraNetworkBroadcast(int CellReselectParameters, int CellLoad, DateTime? NetworkTimeUtc, int? LocalOffsetMinutes, IReadOnlyList<TetraNeighbourCell> Neighbours);

    /// <summary>Layer 2 (LLC) and layer 3 (MLE) unwrapping of a MAC-RESOURCE PDU, from EN 300 392-2 clauses 21.4.3.1, 22.2 and 18.4.</summary>
    public static class TetraMle
    {
        /// <summary>Start (bit index in the MAC block) of the TM-SDU of a MAC-RESOURCE PDU, after the optional power control, slot granting and channel allocation elements; null when a channel allocation is present (not interpreted).</summary>
        public static int? SduStart(byte[] mac, TetraMacPdu pdu)
        {
            var pos = pdu.SduStartBit;
            if (pos + 3 > mac.Length) return null;
            if (mac[pos++] == 1) pos += 4;                    // power control
            if (mac[pos++] == 1) pos += 8;                    // basic slot granting (pi/4-DQPSK)
            if (mac[pos++] == 1) return null;                 // channel allocation: not needed for the broadcast PDUs
            return pos;
        }

        /// <summary>Skips the LLC header (basic link PDUs, clause 22.2.1) and returns the start of the TL-SDU, or null for an LLC type that carries no data.</summary>
        public static int? LlcSdu(byte[] b, int pos)
        {
            if (pos + 4 > b.Length) return null;
            var t = (b[pos] << 3) | (b[pos + 1] << 2) | (b[pos + 2] << 1) | b[pos + 3];
            return (t & 7) switch { 0 => pos + 6, 1 => pos + 5, 2 => pos + 4, _ => null };    // BL-ADATA, BL-DATA, BL-UDATA (with or without FCS); BL-ACK has no SDU
        }

        public static TetraNetworkBroadcast? ParseNetworkBroadcast(byte[] mac, TetraMacPdu pdu, TetraSysinfo? serving)
        {
            if (pdu.Type != TetraMacType.Resource || pdu.NullPdu) return null;
            var s = SduStart(mac, pdu); if (s == null) return null;
            var sdu = new byte[mac.Length - s.Value]; Array.Copy(mac, s.Value, sdu, 0, sdu.Length);
            return ParseNetworkBroadcast(sdu, serving);
        }

        /// <summary>The same from a whole TM-SDU (starting at the LLC header).</summary>
        public static TetraNetworkBroadcast? ParseNetworkBroadcast(byte[] sdu, TetraSysinfo? serving)
        {
            try { return ParseNetworkBroadcastCore(sdu, serving); }
            catch (IndexOutOfRangeException) { return null; }      // a damaged or cut PDU: the fields run past the end of the block
        }

        /// <summary>Layer 3 of a TM-SDU: skips the LLC header and returns (protocol discriminator, bits after it), or null.</summary>
        public static (int discriminator, byte[] rest)? Layer3(byte[] sdu)
        {
            var l = LlcSdu(sdu, 0); if (l == null || l.Value + 3 > sdu.Length) return null;
            var pd = (sdu[l.Value] << 2) | (sdu[l.Value + 1] << 1) | sdu[l.Value + 2];
            var rest = new byte[sdu.Length - l.Value - 3]; Array.Copy(sdu, l.Value + 3, rest, 0, rest.Length);
            return (pd, rest);
        }

        private static TetraNetworkBroadcast? ParseNetworkBroadcastCore(byte[] mac, TetraSysinfo? serving)
        {
            var pos = 0;
            int Get(int n) { var v = 0; for (var i = 0; i < n; i++) v = (v << 1) | mac[pos++]; return v; }
            var l = LlcSdu(mac, 0); if (l == null) return null;
            pos = l.Value;
            if (pos + 3 + 3 > mac.Length) return null;
            if (Get(3) != 5) return null;                      // protocol discriminator: MLE
            if (Get(3) != 2) return null;                      // PDU type: D-NWRK-BROADCAST
            var end = mac.Length;
            if (pos + 18 > end) return null;
            var resel = Get(16); var load = Get(2);
            DateTime? time = null; int? offMin = null;
            if (Get(1) == 0) return new TetraNetworkBroadcast(resel, load, null, null, new List<TetraNeighbourCell>());   // O-bit: no optional elements
            if (Get(1) == 1)                                   // P-bit: network time present
            {
                var secs2 = Get(24); var neg = Get(1) == 1; var off = Get(6); var year = Get(6); Get(11);
                offMin = (neg ? -1 : 1) * off * 15;
                if (secs2 < 0xF142FF) time = new DateTime(2000 + year, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(secs2 * 2.0);
            }
            var n = 0;
            if (Get(1) == 1) n = Get(3);                       // number of CA neighbour cells
            var list = new List<TetraNeighbourCell>();
            for (var k = 0; k < n; k++)
            {
                if (pos + 22 > end) break;
                var id = Get(5); var types = Get(2); var sync = Get(1) == 1; var cl = Get(2); var carrier = Get(12);
                int? band = null, offset = null; int? mcc = null, mnc = null, la = null, svc = null;
                if (Get(1) == 1)                               // O-bit of the element: any optional field present
                {
                    if (Get(1) == 1) { band = Get(4); offset = Get(2); Get(3); Get(1); }
                    if (Get(1) == 1) mcc = Get(10);
                    if (Get(1) == 1) mnc = Get(14);
                    if (Get(1) == 1) la = Get(14);
                    if (Get(1) == 1) Get(3);                       // maximum MS transmit power
                    if (Get(1) == 1) Get(4);                       // minimum RX access level
                    if (Get(1) == 1) Get(16);                      // subscriber class
                    if (Get(1) == 1) svc = Get(12);                // BS service details
                    if (Get(1) == 1) Get(5);                       // timeshare cell information or security parameters
                    if (Get(1) == 1) Get(6);                       // TDMA frame offset
                }
                long? freq = null;
                var b = band ?? serving?.FrequencyBand; var o = offset ?? serving?.Offset ?? 0;
                if (b != null)
                {
                    var offHz = o switch { 1 => 6250, 2 => -6250, 3 => 12500, _ => 0 };
                    freq = b.Value * 100_000_000L + carrier * 25_000L + offHz;
                }
                list.Add(new TetraNeighbourCell(id, types, sync, cl, carrier, freq, mcc, mnc, la, svc));
            }
            return new TetraNetworkBroadcast(resel, load, time, offMin, list);
        }
    }
}
