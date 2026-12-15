// SPDX-License-Identifier: GPL-3.0-or-later
// Tables ported from DSD-neo (https://github.com/arancormonk/dsd-neo): src/fec/p25p2_isch.c (ISC; the I-ISCH codewords are those of OP25) and
// src/protocol/p25/phase2/p25p2_frame.c (DUID table from OP25, deinterleave schedule), p25p2_mac_tables.c (GPL-3.0-or-later, Copyright (C) 2025 by arancormonk).

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    internal static class P25Phase2Tables
    {
        public static readonly ulong[] IschWords =
        {
            0x184229d461UL, 0x18761451f6UL, 0x181ae27e2fUL, 0x182edffbb8UL, 0x18df8a7510UL, 0x18ebb7f087UL, 0x188741df5eUL, 0x18b37c5ac9UL,
            0x1146a44f13UL, 0x117299ca84UL, 0x111e6fe55dUL, 0x112a5260caUL, 0x11db07ee62UL, 0x11ef3a6bf5UL, 0x1183cc442cUL, 0x11b7f1c1bbUL,
            0x1a4a2e239eUL, 0x1a7e13a609UL, 0x1a12e589d0UL, 0x1a26d80c47UL, 0x1ad78d82efUL, 0x1ae3b00778UL, 0x1a8f4628a1UL, 0x1abb7bad36UL,
            0x134ea3b8ecUL, 0x137a9e3d7bUL, 0x13166812a2UL, 0x1322559735UL, 0x13d300199dUL, 0x13e73d9c0aUL, 0x138bcbb3d3UL, 0x13bff63644UL,
            0x1442f705efUL, 0x1476ca8078UL, 0x141a3cafa1UL, 0x142e012a36UL, 0x14df54a49eUL, 0x14eb692109UL, 0x14879f0ed0UL, 0x14b3a28b47UL,
            0x1d467a9e9dUL, 0x1d72471b0aUL, 0x1d1eb134d3UL, 0x1d2a8cb144UL, 0x1ddbd93fecUL, 0x1defe4ba7bUL, 0x1d831295a2UL, 0x1db72f1035UL,
            0x164af0f210UL, 0x167ecd7787UL, 0x16123b585eUL, 0x162606ddc9UL, 0x16d7535361UL, 0x16e36ed6f6UL, 0x168f98f92fUL, 0x16bba57cb8UL,
            0x1f4e7d6962UL, 0x1f7a40ecf5UL, 0x1f16b6c32cUL, 0x1f228b46bbUL, 0x1fd3dec813UL, 0x1fe7e34d84UL, 0x1f8b15625dUL, 0x1fbf28e7caUL,
            0x084d62c339UL, 0x08795f46aeUL, 0x0815a96977UL, 0x082194ece0UL, 0x08d0c16248UL, 0x08e4fce7dfUL, 0x08880ac806UL, 0x08bc374d91UL,
            0x0149ef584bUL, 0x017dd2dddcUL, 0x011124f205UL, 0x0125197792UL, 0x01d44cf93aUL, 0x01e0717cadUL, 0x018c875374UL, 0x01b8bad6e3UL,
            0x0a456534c6UL, 0x0a7158b151UL, 0x0a1dae9e88UL, 0x0a29931b1fUL, 0x0ad8c695b7UL, 0x0aecfb1020UL, 0x0a800d3ff9UL, 0x0ab430ba6eUL,
            0x0341e8afb4UL, 0x0375d52a23UL, 0x03192305faUL, 0x032d1e806dUL, 0x03dc4b0ec5UL, 0x03e8768b52UL, 0x038480a48bUL, 0x03b0bd211cUL,
            0x044dbc12b7UL, 0x0479819720UL, 0x041577b8f9UL, 0x04214a3d6eUL, 0x04d01fb3c6UL, 0x04e4223651UL, 0x0488d41988UL, 0x04bce99c1fUL,
            0x0d493189c5UL, 0x0d7d0c0c52UL, 0x0d11fa238bUL, 0x0d25c7a61cUL, 0x0dd49228b4UL, 0x0de0afad23UL, 0x0d8c5982faUL, 0x0db864076dUL,
            0x0645bbe548UL, 0x06718660dfUL, 0x061d704f06UL, 0x06294dca91UL, 0x06d8184439UL, 0x06ec25c1aeUL, 0x0680d3ee77UL, 0x06b4ee6be0UL,
            0x0f41367e3aUL, 0x0f750bfbadUL, 0x0f19fdd474UL, 0x0f2dc051e3UL, 0x0fdc95df4bUL, 0x0fe8a85adcUL, 0x0f845e7505UL, 0x0fb063f092UL,
        };

        public static readonly sbyte[] Duid =
        {
            0, 0, 0, -1, 0, -1, -1, 1, 0, -1, -1, 4, -1, 8, 2, -1, 0, -1, -1, 1, -1, 1, 1, 1, -1, 3, 9, -1, 5, -1, -1, 1,
            0, -1, -1, 10, -1, 6, 2, -1, -1, 3, 2, -1, 2, -1, 2, 2, -1, 3, 7, -1, 11, -1, -1, 1, 3, 3, -1, 3, -1, 3, 2, -1,
            0, -1, -1, 4, -1, 6, 12, -1, -1, 4, 4, 4, 5, -1, -1, 4, -1, 13, 7, -1, 5, -1, -1, 1, 5, -1, -1, 4, 5, 5, 5, -1,
            -1, 6, 7, -1, 6, 6, -1, 6, 14, -1, -1, 4, -1, 6, 2, -1, 7, -1, 7, 7, -1, 6, 7, -1, -1, 3, 7, -1, 5, -1, -1, 15,
            -1, -1, -1, 10, -1, 8, 12, -1, -1, 8, 9, -1, 8, 8, -1, 8, -1, 13, 9, -1, 11, -1, -1, 1, 9, -1, 9, 9, -1, 8, 9, -1,
            -1, 10, 10, 10, 11, -1, -1, 10, 14, -1, -1, 10, -1, 8, 2, -1, 11, -1, -1, 10, 11, 11, 11, -1, -1, 3, 9, -1, 11, -1, -1, 15,
            -1, 13, 12, -1, 12, -1, 12, 12, 14, -1, -1, 4, -1, 8, 12, -1, 13, 13, -1, 13, -1, 13, 12, -1, -1, 13, 9, -1, 5, -1, -1, 15,
            14, -1, -1, 10, -1, 6, 12, -1, 14, 14, 14, -1, 14, -1, -1, 15, -1, 13, 7, -1, 11, -1, -1, 15, 14, -1, -1, 15, -1, 15, 15, 15,
        };

        public static readonly int[][] Schedule =
        {
            new[] { 23, 5, 22, 4, 21, 3, 20, 2, 19, 1, 18, 0, 17, 16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6 },
            new[] { 10, 9, 8, 7, 6, 5, 22, 4, 21, 3, 20, 2, 19, 1, 18, 0, 17, 16, 15, 14, 13, 12, 11 },
            new[] { 3, 2, 1, 0, 10, 9, 8, 7, 6, 5, 4 },
            new[] { 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0 },
        };

        public static readonly int[] Subset =
        {
            0, 0, 1, 2, 0, 0, 1, 2, 0, 0, 1, 2, 0, 0, 1, 2, 0, 0, 1, 3, 0, 0, 1, 3,
            0, 1, 1, 3, 0, 1, 1, 3, 0, 1, 1, 3, 0, 1, 1, 3, 0, 1, 1, 3, 0, 1, 2, 3,
            0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3,
        };

        public static readonly (int Opcode, int Length)[] Standard = { (0x01, 7), (0x02, 8), (0x03, 7), (0x05, 16), (0x21, 14), (0x22, 15), (0x25, 15), (0x30, 5), (0x31, 7), (0x40, 9), (0x41, 7), (0x42, 9), (0x43, 9), (0x44, 9), (0x45, 8), (0x46, 9), (0x48, 10), (0x49, 10), (0x4A, 9), (0x4C, 10), (0x52, 8), (0x53, 9), (0x54, 9), (0x55, 7), (0x58, 10), (0x5A, 7), (0x5C, 10), (0x5D, 8), (0x5E, 14), (0x5F, 7), (0x60, 9), (0x61, 9), (0x64, 9), (0x67, 9), (0x68, 10), (0x6A, 7), (0x6B, 10), (0x6C, 10), (0x6D, 7), (0x6F, 9), (0x70, 9), (0x71, 18), (0x72, 9), (0x73, 9), (0x74, 9), (0x75, 9), (0x76, 10), (0x77, 13), (0x78, 9), (0x79, 9), (0x7A, 9), (0x7B, 11), (0x7C, 9), (0x7D, 9), (0x88, 5), (0x90, 7), (0xC0, 11), (0xC3, 8), (0xC4, 15), (0xC5, 12), (0xC6, 15), (0xC7, 18), (0xC8, 12), (0xC9, 12), (0xCB, 18), (0xCC, 14), (0xCD, 18), (0xCE, 18), (0xCF, 18), (0xD6, 9), (0xD8, 14), (0xD9, 18), (0xDA, 11), (0xDB, 18), (0xDC, 14), (0xDE, 18), (0xDF, 11), (0xE0, 18), (0xE4, 17), (0xE5, 14), (0xE8, 16), (0xE9, 8), (0xEA, 11), (0xEC, 13), (0xF1, 18), (0xF2, 16), (0xF3, 14), (0xFA, 11), (0xFB, 13), (0xFC, 11), (0xFE, 15) };
        public static readonly (int Opcode, int Length)[] Motorola = { (0x80, 8), (0x81, 17), (0x83, 7), (0x84, 11), (0x85, 9), (0x89, 17), (0x91, 17), (0x95, 17), (0xA0, 16), (0xA3, 11), (0xA4, 13), (0xA5, 11), (0xA6, 11), (0xA7, 11), (0xA8, 10) };
        public static readonly (int Opcode, int Length)[] Harris = { (0xA0, 9), (0xAA, 17), (0xAC, 12) };
        public static readonly (int Opcode, int Length)[] Tait = { (0xB5, 5) };
    }
}
