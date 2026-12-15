using System;
using System.Collections.Generic;

namespace SDRCrew.Web.Services.Tetra.Native
{
    public enum TetraMacType { Resource, FragEnd, Broadcast, Supplementary }

    /// <summary>The header of a downlink MAC PDU (EN 300 392-2 clause 21.4): enough to count traffic by address (SSI) and to see whether the content is encrypted.</summary>
    public sealed record TetraMacPdu(TetraMacType Type, int EncryptionMode, int AddressType, long Ssi, int LengthBits, bool NullPdu, int SduStartBit)
    {
        public bool Encrypted => EncryptionMode != 0;

        /// <summary>Reads the first PDU of a decoded MAC block (SCH/HD 124 bits, SCH/F 268 bits). Only the MAC-RESOURCE header is interpreted; other types are named.</summary>
        public static TetraMacPdu? Parse(byte[] b, int start = 0)
        {
            if (b.Length < start + 16) return null;
            var pos = start;
            int Get(int n) { var v = 0; for (var i = 0; i < n; i++) v = (v << 1) | b[pos++]; return v; }
            var t = Get(2);
            if (t == 2) return new TetraMacPdu(TetraMacType.Broadcast, 0, -1, 0, 0, false, pos);
            if (t == 3) return new TetraMacPdu(TetraMacType.Supplementary, 0, -1, 0, 0, false, pos);
            if (t == 1) return new TetraMacPdu(TetraMacType.FragEnd, 0, -1, 0, 0, false, pos);
            // MAC-RESOURCE (table 21.55)
            Get(1); Get(1);                                  // fill bit indication, position of grant
            var enc = Get(2); Get(1);                        // encryption mode, random access flag
            var li = Get(6); var addrType = Get(3);
            long ssi = 0; var needs = addrType switch { 1 or 3 or 4 => 24, 5 or 7 => 34, 6 => 30, 2 => 10, _ => 0 };
            if (pos + needs > b.Length) return null;
            if (addrType == 1 || addrType == 3 || addrType == 4) ssi = Get(24);
            else if (addrType == 5 || addrType == 7 || addrType == 6) { ssi = Get(24); pos += needs - 24; }
            else if (addrType == 2) Get(10);
            // length indication: octets for values up to 18, then 18 + (value - 18) * 2 (Y2 = 1, Z2 = 2 for pi/4-DQPSK, table 21.98)
            var octets = li == 0 ? 0 : li <= 18 ? li : li <= 58 ? 18 + (li - 18) * 2 : li == 63 ? -1 : li == 62 ? -2 : 0;
            return new TetraMacPdu(TetraMacType.Resource, enc, addrType, ssi, octets >= 0 ? octets * 8 : octets, addrType == 0, pos);
        }
    }
}
