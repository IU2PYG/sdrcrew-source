using System.Collections.Generic;

namespace SDRCrew.Web.Models.Dab
{
    // Band III VHF channel raster used by terrestrial DAB/DAB+ everywhere in Europe (CEPT/
    // WorldDAB frequency plan) - 1.712MHz spacing, channels 5A through 13F. The user picks one
    // of these from the UI since we have no way to know which multiplex is local to them.
    public static class DabChannelTable
    {
        public static readonly IReadOnlyList<(string Label, long FrequencyHz)> BandIII = new (string, long)[]
        {
            ("5A", 174_928_000), ("5B", 176_640_000), ("5C", 178_352_000), ("5D", 180_064_000),
            ("6A", 181_936_000), ("6B", 183_648_000), ("6C", 185_360_000), ("6D", 187_072_000),
            ("7A", 188_928_000), ("7B", 190_640_000), ("7C", 192_352_000), ("7D", 194_064_000),
            ("8A", 195_936_000), ("8B", 197_648_000), ("8C", 199_360_000), ("8D", 201_072_000),
            ("9A", 202_928_000), ("9B", 204_640_000), ("9C", 206_352_000), ("9D", 208_064_000),
            ("10A", 209_936_000), ("10B", 211_648_000), ("10C", 213_360_000), ("10D", 215_072_000),
            ("11A", 216_928_000), ("11B", 218_640_000), ("11C", 220_352_000), ("11D", 222_064_000),
            ("12A", 223_936_000), ("12B", 225_648_000), ("12C", 227_360_000), ("12D", 229_072_000),
            ("13A", 230_784_000), ("13B", 232_496_000), ("13C", 234_208_000), ("13D", 235_776_000),
            ("13E", 237_488_000), ("13F", 239_200_000),
        };
    }

    // One entry per service (station) found in the FIC, keyed by SId. Label arrives via FIG 1/1
    // (or FIG 2/1) separately from the rest of the service description (FIG 0/2), so this is
    // built up incrementally as FIGs are parsed - hence everything nullable/mutable.
    public class DabServiceInfo
    {
        public uint SId { get; set; }
        public string? Label { get; set; }
        public int? PrimarySubChannelId { get; set; }
        public bool IsDataService { get; set; }
        // Audio Service Component Type (FIG 0/2, clause 6.3.1): 0 = MPEG Layer II ("classic" DAB),
        // 63 (0x3F) = DAB+ (HE-AACv2 in an RS-protected superframe, TS 102 563) - the value
        // dab-cmdline's own audio-backend.cpp checks (`d->ASCTy == 077`) to pick an MP2 vs AAC
        // backend. Null until a component for this service has actually been seen.
        public int? AudioServiceComponentType { get; set; }
        /// <summary>Programme type (FIG 0/17, international table 1); null until seen.</summary>
        public int? ProgrammeType { get; set; }
    }

    public class DabEnsembleInfo
    {
        public int EId { get; set; }
        public string? Label { get; set; }
        public int Ecc { get; set; }
        /// <summary>Date and time sent by the network (FIG 0/10); null until seen.</summary>
        public System.DateTime? UtcTime { get; set; }
        public int LocalOffsetMinutes { get; set; }
        /// <summary>Other places on the air (FIG 0/21): identifier (EId, or SId/PI for FM), whether it is FM, kHz.</summary>
        public System.Collections.Generic.HashSet<(int Id, bool Fm, int Khz)> Frequencies { get; } = new();
        /// <summary>Data carried in packet mode (FIG 0/3): sub-channel, packet address, data service component type (60 = MOT).</summary>
        public System.Collections.Generic.HashSet<(int SubChId, int Address, int Dscty)> PacketComponents { get; } = new();
    }

    // One entry per sub-channel found via FIG 0/1 (Basic sub-channel organization, clause 6.2.1) -
    // gives everything needed to locate a service's bits inside each CIF and reverse its
    // convolutional protection: where in the 55296-bit CIF space it starts and how big it is (both
    // in 64-bit Capacity Units), and which UEP/EEP puncturing profile protects it.
    public class DabSubChannelInfo
    {
        public int SubChId { get; set; }
        public int StartAddrCu { get; set; }
        public int LengthCu { get; set; } // a.k.a. "Length"/"subChanSize" in the standard/dab-cmdline
        public bool ShortForm { get; set; } // true = UEP (table-driven), false = EEP (option A/B)
        // Short form (UEP): a direct index 0..63 into the fixed ProtLevel[64] table (gives Length/
        // protLevel/BitRate together, table index taken from the FIG itself - kept separately from
        // ProtLevel so the UEP protection-profile lookup, keyed by (BitRate, ProtLevel), has both).
        // Long form (EEP): protLevel is 0-3 (option A, clause 11.3.2 table 8) or 4-7 (option B,
        // table 9, i.e. optionBRaw + 4) - matches dab-cmdline's own `protLevel + (1<<2)` encoding.
        public int ProtLevel { get; set; }
        public int BitRateKbps { get; set; }
        public bool InUse { get; set; }
    }
}
