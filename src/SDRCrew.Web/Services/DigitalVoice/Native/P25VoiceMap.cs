using System;
using System.Linq;

namespace SDRCrew.Web.Services.DigitalVoice.Native
{
    /// <summary>
    /// Where the nine 144-bit IMBE voice frames sit in a 1728-bit P25 LDU (bit positions, status symbols included) and in which order their bits form the code vectors c0..c7.
    /// The frame starts are 114 + 148 k (k = 0..8 with the low-speed data gaps: 114, 262, 452, 640, 830, 1020, 1208, 1398, 1578); each frame spans 148 positions of which 4 are status bits.
    /// The order inside the frame is a fixed permutation of the 144 non-status positions (the same for all nine frames), taken from the public description of the common air interface.
    /// </summary>
    public static class P25VoiceMap
    {
        private static readonly int[] Starts = { 114, 262, 452, 640, 830, 1020, 1208, 1398, 1578 };
        private static readonly int[] F0 = { 114, 121, 126, 133, 138, 147, 152, 159, 164, 171, 176, 183, 188, 195, 200, 207, 212, 221, 226, 233, 238, 245, 250, 257, 115, 120, 127, 132, 139, 146, 153, 158, 165, 170, 177, 182, 189, 194, 201, 206, 213, 220, 227, 232, 239, 244, 251, 256, 116, 123, 128, 135, 140, 149, 154, 161, 166, 173, 178, 185, 190, 197, 202, 209, 216, 223, 228, 235, 240, 247, 252, 259, 117, 122, 129, 134, 141, 148, 155, 160, 167, 172, 179, 184, 191, 196, 203, 208, 217, 222, 229, 234, 241, 246, 253, 258, 118, 125, 130, 137, 144, 151, 156, 163, 168, 175, 180, 187, 192, 199, 204, 211, 218, 225, 230, 237, 242, 249, 254, 261, 119, 124, 131, 136, 145, 150, 157, 162, 169, 174, 181, 186, 193, 198, 205, 210, 219, 224, 231, 236, 243, 248, 255, 260 };
        private static readonly int[][] Cache = Build();

        private static bool IsStatus(int bit) => ((bit / 2) % 36) == 35;

        private static int[][] Build()
        {
            var spans = new int[9][];
            for (var k = 0; k < 9; k++) spans[k] = Enumerable.Range(Starts[k], 148).Where(b => !IsStatus(b)).ToArray();     // sorted non-status positions of frame k
            if (spans.Any(x => x.Length != 144)) throw new InvalidOperationException("LDU voice frame spans");
            var rank = new int[148]; Array.Fill(rank, -1); for (var i = 0; i < 144; i++) rank[spans[0][i]-114] = i;
            var res = new int[9][];
            for (var k = 0; k < 9; k++) { res[k] = new int[144]; for (var j = 0; j < 144; j++) res[k][j] = spans[k][rank[F0[j] - 114]]; }
            return res;
        }

        /// <summary>Bit positions (0..1727) of the 144 bits of voice frame <paramref name="frame"/> (0..8), in code vector order.</summary>
        public static int[] Positions(int frame) => Cache[frame];
    }
}
