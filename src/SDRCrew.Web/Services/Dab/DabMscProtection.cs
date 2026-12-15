using System;

namespace SDRCrew.Web.Services.Dab
{
    // Builds the puncturing pattern for one MSC sub-channel's protection profile (EEP or UEP,
    // clause 11.3) and runs it through the same rate-1/4 Viterbi decoder already used for FIC
    // (DabViterbiDecoder is generic in step count, so no separate decoder is needed here) - ported
    // directly from dab-cmdline's eep-protection.cpp/uep-protection.cpp construction logic, the
    // same reference this project's FIC path was cross-validated against.
    public static class DabMscProtection
    {
        // One "run": apply PI[j % 32] puncturing for `Length` groups of 128 positions.
        private readonly struct Run
        {
            public readonly int Length;
            public readonly bool[] Pi;
            public Run(int length, bool[] pi) { Length = length; Pi = pi; }
        }

        // EEP (long form), clause 11.3.2 table 8/9. `protLevel` uses dab-cmdline's own encoding:
        // 0-3 = option A levels 1-4, 4-7 (i.e. +4) = option B levels 1-4 - matches
        // DabSubChannelInfo.ProtLevel as filled in by DabFigParser's FIG 0/1 parsing.
        public static bool[] BuildEepIndexTable(int bitRate, int protLevel, out int infoBits)
        {
            int l1, l2;
            bool[] pi1, pi2;
            var pcodes = DabProtectionTables.PCodes;

            if ((protLevel & 4) == 0) // option A
            {
                switch (protLevel & 3)
                {
                    case 0: // level 1
                        l1 = 6 * bitRate / 8 - 3; l2 = 3;
                        pi1 = pcodes[24 - 1]; pi2 = pcodes[23 - 1];
                        break;
                    case 1: // level 2
                        if (bitRate == 8) { l1 = 5; l2 = 1; pi1 = pcodes[13 - 1]; pi2 = pcodes[12 - 1]; }
                        else { l1 = 2 * bitRate / 8 - 3; l2 = 4 * bitRate / 8 + 3; pi1 = pcodes[14 - 1]; pi2 = pcodes[13 - 1]; }
                        break;
                    case 2: // level 3
                        l1 = 6 * bitRate / 8 - 3; l2 = 3;
                        pi1 = pcodes[8 - 1]; pi2 = pcodes[7 - 1];
                        break;
                    default: // level 4
                        l1 = 4 * bitRate / 8 - 3; l2 = 2 * bitRate / 8 + 3;
                        pi1 = pcodes[3 - 1]; pi2 = pcodes[2 - 1];
                        break;
                }
            }
            else // option B
            {
                l1 = 24 * bitRate / 32 - 3; l2 = 3;
                (pi1, pi2) = (protLevel & 3) switch
                {
                    3 => (pcodes[2 - 1], pcodes[1 - 1]), // level 4
                    2 => (pcodes[4 - 1], pcodes[3 - 1]), // level 3
                    1 => (pcodes[6 - 1], pcodes[5 - 1]), // level 2
                    _ => (pcodes[10 - 1], pcodes[9 - 1]), // level 1
                };
            }

            infoBits = 24 * bitRate; // "outSize" in dab-cmdline
            return BuildIndexTable(new[] { new Run(l1, pi1), new Run(l2, pi2) }, pcodes[8 - 1]);
        }

        // UEP (short form), clause 11.3.2 table 9: profile looked up by (bitRate, protLevel) from
        // DabProtectionTables.UepProfiles. protLevel here is 1-5 as broadcast in the sub-channel's
        // short-form FIG 0/1 entry (DabProtectionTables.UepProtLevelTable's own ProtLevel column).
        public static bool[]? BuildUepIndexTable(int bitRate, int protLevel, out int infoBits)
        {
            infoBits = 0;
            var pcodes = DabProtectionTables.PCodes;
            foreach (var (rate, level, l1, l2, l3, l4, piIdx1, piIdx2, piIdx3, piIdx4) in DabProtectionTables.UepProfiles)
            {
                if (rate != bitRate || level != protLevel) continue;

                var runs = new System.Collections.Generic.List<Run>
                {
                    new(l1, pcodes[piIdx1 - 1]),
                    new(l2, pcodes[piIdx2 - 1]),
                    new(l3, pcodes[piIdx3 - 1]),
                };
                if (piIdx4 - 1 >= 0) runs.Add(new Run(l4, pcodes[piIdx4 - 1]));

                infoBits = 24 * bitRate;
                return BuildIndexTable(runs.ToArray(), pcodes[8 - 1]);
            }
            return null; // no matching (bitRate, protLevel) profile - malformed/unsupported FIG 0/1
        }

        private static bool[] BuildIndexTable(Run[] runs, bool[] tailPi)
        {
            // Total encoded-bit positions = sum(run.Length * 128) + 24 (6-step tail at rate 1/4).
            var total = 24;
            foreach (var r in runs) total += r.Length * 128;
            var table = new bool[total];

            var pos = 0;
            foreach (var r in runs)
                for (var i = 0; i < r.Length; i++)
                    for (var j = 0; j < 128; j++)
                        table[pos++] = r.Pi[j % 32];

            for (var i = 0; i < 24; i++) table[pos++] = tailPi[i];
            return table;
        }

        // Places `softBits` (one soft value per KEPT position in `indexTable`, in order) back into
        // the full rate-1/4 punctured stream (Erased at punctured positions) and Viterbi-decodes
        // it - same soft-decision convention as DabFicDecoder (SoftZero/SoftOne/Erased).
        public static byte[] Deconvolve(sbyte[] softBits, bool[] indexTable, int infoBits, out int metric)
        {
            var viterbiBlock = new sbyte[indexTable.Length];
            Array.Fill(viterbiBlock, DabViterbiDecoder.Erased);
            var inputCounter = 0;
            for (var i = 0; i < indexTable.Length; i++)
                if (indexTable[i])
                    viterbiBlock[i] = softBits[inputCounter++];

            var stepCount = indexTable.Length / 4; // infoBits + 6 tail steps
            return DabViterbiDecoder.Decode(viterbiBlock, stepCount, out metric);
        }
    }
}
