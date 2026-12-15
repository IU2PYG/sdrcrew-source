using System;

namespace SDRCrew.Web.Services.Tetra.Native
{
    /// <summary>SYNC PDU carried by the BSCH (EN 300 392-2 clause 21.4.4.2, table 21.76) with its D-MLE-SYNC part (clause 18.4.2.1, table 18.17): 60 bits.</summary>
    public sealed record TetraSyncPdu(int SystemCode, int ColourCode, int TimeSlot, int Frame, int Multiframe, int SharingMode, int TsReservedFrames,
        bool UPlaneDtx, bool Frame18Extension, int Mcc, int Mnc, int NeighbourCellBroadcast, int CellLoad, bool LateEntry)
    {
        public static TetraSyncPdu Parse(byte[] b)
        {
            var pos = 0;
            int Get(int n) { var v = 0; for (var i = 0; i < n; i++) v = (v << 1) | b[pos++]; return v; }
            var sys = Get(4); var cc = Get(6); var tn = Get(2) + 1; var fn = Get(5); var mn = Get(6); var share = Get(2); var res = Get(3);
            var dtx = Get(1) == 1; var f18 = Get(1) == 1; Get(1);
            var mcc = Get(10); var mnc = Get(14); var nb = Get(2); var load = Get(2); var late = Get(1) == 1;
            return new TetraSyncPdu(sys, cc, tn, fn, mn, share, res, dtx, f18, mcc, mnc, nb, load, late);
        }

        public byte[] ToBits()
        {
            var o = new byte[60]; var pos = 0;
            void Put(int v, int n) { for (var i = n - 1; i >= 0; i--) o[pos++] = (byte)((v >> i) & 1); }
            Put(SystemCode, 4); Put(ColourCode, 6); Put(TimeSlot - 1, 2); Put(Frame, 5); Put(Multiframe, 6); Put(SharingMode, 2); Put(TsReservedFrames, 3);
            Put(UPlaneDtx ? 1 : 0, 1); Put(Frame18Extension ? 1 : 0, 1); Put(0, 1); Put(Mcc, 10); Put(Mnc, 14); Put(NeighbourCellBroadcast, 2); Put(CellLoad, 2); Put(LateEntry ? 1 : 0, 1);
            return o;
        }

        public override string ToString() =>
            $"MCC {Mcc} MNC {Mnc} colour {ColourCode} TN{TimeSlot} FN{Frame} MN{Multiframe} system {SystemCode} sharing {SharingMode} load {CellLoad} lateEntry {LateEntry}";
    }
}
