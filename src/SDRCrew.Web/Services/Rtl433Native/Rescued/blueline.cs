// Hand port of rtl_433 src/devices/blueline.c (Justin Brzozoski, GPL-2.0-or-later). The monitor's messages other than its ID are offset by the
// transmitter ID, which the original needs as a command line argument or in "auto" mode; this port always runs in "auto" mode (learns the ID
// from the ID message sent at power-on / button press, or by brute force on the CRC), and a fixed ID can be set with Dev_blueline.FixedId.
using System;
using System.Collections.Generic;
using static SDRCrew.Web.Services.Rtl433Native.CHelpers;

namespace SDRCrew.Web.Services.Rtl433Native.Auto
{
    internal static class Dev_blueline
    {
        /// <summary>0 = learn the ID by itself ("auto"); otherwise the monitor's ID.</summary>
        public static ushort FixedId;
        private const int BITLEN = 32, STARTBYTE = 0xFE, POLY = 0x07, INIT = 0x00, CRC_LEN = 2, STEP = 4, MAX_IDS = 65536 / STEP, GUESS_THRESHOLD = 4;

        private sealed class State { public readonly uint[] Hits = new uint[MAX_IDS]; public ushort Id; public bool Searching = true; }
        private static readonly State _st = new();

        private static byte rev_crc8(byte[] msg, int n, int poly, int remainder)
        {
            poly = (poly >> 1) | 0x80;
            var by = n;
            while (by-- > 0)
            {
                var bit = 8;
                while (bit-- > 0) remainder = (remainder & 1) != 0 ? (remainder >> 1) ^ poly : remainder >> 1;
                remainder ^= msg[by];
            }
            return (byte)remainder;
        }

        private static ushort guess_id(State st, byte[] row)
        {
            var start = (ushort)((row[2] << 8) | row[1]); var recv = row[3]; var type = row[1] & 3;
            var wb = new byte[2]; wb[0] = INIT; wb[1] = row[2];
            uint bestHits = 0; ushort bestId = 0; uint numAtBest = 0;
            for (var steps = 0; steps < 256; steps++)
            {
                var rev = rev_crc8(wb, CRC_LEN, POLY, recv);
                if ((rev & 3) == type)
                {
                    var w = (ushort)(start - (ushort)((wb[1] << 8) | rev));
                    var idx = w / STEP;
                    st.Hits[idx]++;
                    if (st.Hits[idx] >= bestHits)
                    {
                        if (st.Hits[idx] > bestHits) { bestHits = st.Hits[idx]; bestId = w; numAtBest = 1; } else numAtBest++;
                    }
                }
                wb[1]++;
            }
            return (bestHits >= GUESS_THRESHOLD && numAtBest == 1) ? bestId : (ushort)0;
        }

        private static int decode(BitBuffer bb)
        {
            var st = _st; if (FixedId != 0) { st.Id = FixedId; st.Searching = false; }
            var decoded = 0; var worst = 0;
            bb.Invert();
            for (var r = 0; r < bb.NumRows; r++)
            {
                var row = bb.Bb[r];
                if (bb.BitsPerRow[r] != BITLEN || row[0] != STARTBYTE) { if (DECODE_ABORT_LENGTH < worst) worst = DECODE_ABORT_LENGTH; continue; }
                var type = row[1] & 3; var recv = row[3];
                int offset16 = 0; var off8 = new byte[2]; byte calc;
                if (type == 0) calc = crc8(new[] { row[1], row[2] }, CRC_LEN, POLY, INIT);
                else
                {
                    offset16 = (ushort)(((row[2] << 8) | row[1]) - st.Id);
                    off8[0] = (byte)(offset16 & 0xFF); off8[1] = (byte)(offset16 >> 8);
                    calc = crc8(off8, CRC_LEN, POLY, INIT);
                }
                if (calc != recv)
                {
                    if (st.Searching && type != 0) { var g = guess_id(st, row); if (g != 0) { st.Id = g; st.Searching = false; } }
                    if (DECODE_FAIL_MIC < worst) worst = DECODE_FAIL_MIC;
                    continue;
                }
                if (type == 0)
                {
                    var rid = (ushort)((row[2] << 8) | row[1]);
                    Emit(new Rtl433Message().A("model", "Blueline-PowerCost").A("id", (int)rid).A("mic", "CRC")); decoded++;
                    if (st.Searching) { st.Id = rid; st.Searching = false; }
                }
                else if (type == 1) { Emit(new Rtl433Message().A("model", "Blueline-PowerCost").A("id", (int)st.Id).A("gap", offset16).A("mic", "CRC")); decoded++; }
                else if (type == 2)
                {
                    int temperature = off8[1]; var flags = off8[0] >> 2; var battery = (flags & 0x20) >> 5;
                    var t = (0.436f * temperature) - 30.36f;
                    Emit(new Rtl433Message().A("model", "Blueline-PowerCost").A("id", (int)st.Id).A("flags", flags).A("battery_ok", battery == 0 ? 1 : 0).A("temperature_C", t).A("mic", "CRC")); decoded++;
                }
                else { Emit(new Rtl433Message().A("model", "Blueline-PowerCost").A("id", (int)st.Id).A("impulses", offset16).A("mic", "CRC")); decoded++; }
            }
            return decoded > 0 ? decoded : worst;
        }

        internal static void Register(List<DeviceDef> l)
        {
            l.Add(new DeviceDef { Name = "BlueLine Innovations Power Cost Monitor, Black & Decker EM100B", Modulation = Modulation.OokPpm, Short = 500, Long = 1000, Gap = 2000, Reset = 8000, Decode = bb => Run(bb, decode) });
        }
    }
}
