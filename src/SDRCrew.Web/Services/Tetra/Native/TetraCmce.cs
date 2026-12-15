using System;

namespace SDRCrew.Web.Services.Tetra.Native
{
    /// <summary>
    /// One call-control event of the cell (CMCE, EN 300 392-2 clause 14): <see cref="Kind"/> is "setup", "connect", "tx-granted" or "release".
    /// <see cref="AddressedSsi"/> is the address of the MAC PDU that carried it: the called group (GSSI) for a group call, the called radio (ISSI) for an individual call.
    /// <see cref="CallingSsi"/> is the ISSI of the radio that calls (D-SETUP) or that is given the floor (D-TX-GRANTED); 0 when the PDU does not say.
    /// </summary>
    public sealed record TetraCallEvent(string Kind, int CallId, long CallingSsi, long AddressedSsi, bool Group, int CommunicationType, bool Encrypted);

    /// <summary>
    /// Reads the call set-up PDUs of the downlink: D-SETUP (type 7), D-CONNECT (2), D-TX-GRANTED (11), D-RELEASE (6). The field layout was read from the
    /// published ASN.1 description of the CMCE PDUs; every optional element is one presence bit, then its value. Nothing here is interpreted when the PDU is encrypted.
    /// </summary>
    public static class TetraCmce
    {
        private sealed class Bits
        {
            private readonly byte[] _b; private int _p; public Bits(byte[] b) { _b = b; }
            public long Get(int n) { long v = 0; for (var i = 0; i < n; i++) { if (_p >= _b.Length) throw new IndexOutOfRangeException(); v = (v << 1) | _b[_p++]; } return v; }
            public bool Flag() => Get(1) == 1;
        }

        /// <summary>The address part: type (2 bits) then a short number (8), an SSI (24), or an SSI and an extension (24+24).</summary>
        private static long Address(Bits r)
        {
            var t = (int)r.Get(2);
            if (t == 0) return r.Get(8);
            if (t == 1) return r.Get(24);
            if (t == 2) { var ssi = r.Get(24); r.Get(24); return ssi; }
            return 0;
        }

        public static TetraCallEvent? Parse(byte[] cmce, long addressedSsi, bool encrypted)
        {
            if (encrypted) return null;
            try
            {
                var r = new Bits(cmce); var type = (int)r.Get(5);
                switch (type)
                {
                    case 7:   // D-SETUP
                    {
                        var id = (int)r.Get(14); r.Get(4); r.Get(1); r.Get(1);              // call time-out, hook method, simplex/duplex
                        r.Get(3); var enc = r.Get(1) == 1; var comm = (int)r.Get(2); r.Get(2);   // basic service: circuit mode type, encryption flag, communication type, slots/codec
                        r.Get(2); r.Get(1); r.Get(4);                                          // transmission grant, request permission, call priority
                        long calling = 0;
                        if (r.Flag())
                        {
                            if (r.Flag()) r.Get(6);                                          // notification indicator
                            if (r.Flag()) r.Get(24);                                         // temporary address
                            if (r.Flag()) calling = Address(r);                              // calling party
                        }
                        return new TetraCallEvent("setup", id, calling, addressedSsi, comm != 0, comm, enc);
                    }
                    case 2:   // D-CONNECT
                        return new TetraCallEvent("connect", (int)r.Get(14), 0, addressedSsi, false, -1, false);
                    case 11:  // D-TX-GRANTED
                    {
                        var id = (int)r.Get(14); r.Get(2); r.Get(1); r.Get(1); r.Get(1);
                        long tx = 0;
                        if (r.Flag())
                        {
                            if (r.Flag()) r.Get(6);
                            if (r.Flag()) tx = Address(r);
                        }
                        return new TetraCallEvent("tx-granted", id, tx, addressedSsi, false, -1, false);
                    }
                    case 6:   // D-RELEASE
                        return new TetraCallEvent("release", (int)r.Get(14), 0, addressedSsi, false, -1, false);
                    default: return null;
                }
            }
            catch (IndexOutOfRangeException) { return null; }
        }
    }
}
