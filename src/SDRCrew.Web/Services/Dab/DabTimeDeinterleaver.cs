namespace SDRCrew.Web.Services.Dab
{
    // MSC time interleaver (clause 12): each sub-channel's bits are convolutionally interleaved
    // across 16 CIFs (one CIF = 24ms), with a different delay (0-15 CIFs) per bit position within
    // the CIF, cycling through a fixed 16-entry permutation. One instance tracks the rolling state
    // for exactly one sub-channel's stream of incoming CIF fragments. Ported directly from
    // dab-cmdline's audio-backend.cpp (`processSegment`/`interleaveMap`), the same algorithm used
    // for both DAB and DAB+ sub-channels (the interleaver doesn't know or care what's inside).
    public class DabTimeDeinterleaver
    {
        private static readonly int[] InterleaveMap = { 0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15 };

        private readonly int _fragmentSize;
        private readonly sbyte[][] _history = new sbyte[16][];
        private int _index;
        private int _primed; // counts up to 16 before output is valid - first CIFs have no history yet

        public DabTimeDeinterleaver(int fragmentSize)
        {
            _fragmentSize = fragmentSize;
            for (var i = 0; i < 16; i++) _history[i] = new sbyte[fragmentSize];
        }

        // Feed one CIF's worth of soft bits for this sub-channel; returns the de-interleaved
        // output for that same position in the pipeline (delayed by up to 15 CIFs internally), or
        // null for the first 16 calls while the interleaver's own history buffer is still filling.
        public sbyte[]? Push(sbyte[] data)
        {
            var output = new sbyte[_fragmentSize];
            for (var i = 0; i < _fragmentSize; i++)
            {
                output[i] = _history[(_index + InterleaveMap[i & 0xF]) & 0xF][i];
                _history[_index][i] = data[i];
            }
            _index = (_index + 1) & 0xF;

            if (_primed <= 15)
            {
                _primed++;
                return null;
            }
            return output;
        }
    }
}
