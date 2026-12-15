using System;
using System.Numerics;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// USP, the "Unified SPUTNIX Protocol" of the SPUTNIX-platform cubesats (GMSK 2400/4800/9600), written from the public description,
    /// revision 1.04 (sputnix.ru): 64-bit sync, 64-symbol PLS code, then a frame that was Reed-Solomon coded (CCSDS (255,223), dual basis,
    /// shortened by virtual fill), scrambled with the CCSDS sequence and convolutionally coded (K=7, r=1/2, G2 inverted). The data block is a
    /// two-byte type followed, for AX.25 (EtherType 0xFF08, low byte first), by a little-endian length and the AX.25 packet without flags or CRC.
    /// A frame is reported only when the Reed-Solomon code checks.
    /// </summary>
    public sealed class UspDeframer
    {
        public const ulong Sync = 0x5072F64B2D90B1F5UL;
        private const ulong PlsScramble = 0x719D83C953422DFAUL;
        private const int MaxSyncErrors = 12;                    // the spec allows 13

        // The two PLS words in use (values 0 and 1). The description gives them a 223 and a 48 byte data block, but the satellites
        // recorded send long blocks with the second word, so the word does not choose the length: both are tried, the code decides.
        private static readonly ulong[] PlsWords = { PlsScramble, PlsScramble ^ 0x5555555555555555UL };
        private const int ShortData = 48, LongData = 223;

        private readonly Ccsds.ReedSolomon _rs = new();
        private ulong _sr, _pls;
        private int _state, _got;                                // 0 searching, 1 PLS, 2 frame
        private readonly float[] _soft = new float[(LongData + 32) * 16];
        private bool _inverted;

        /// <summary>The packet carried (the AX.25 frame for type FF08, otherwise the whole data block) and the bytes the Reed-Solomon corrected.</summary>
        public Action<byte[], int>? OnFrame;
        public int FramesGood, FramesBad, SyncHits;

        public void PushSoft(float s)
        {
            var bit = s > 0 ? 1UL : 0UL;
            switch (_state)
            {
                case 0:
                    {
                        _sr = (_sr << 1) | bit;
                        var d = BitOperations.PopCount(_sr ^ Sync);
                        if (d <= MaxSyncErrors || 64 - d <= MaxSyncErrors) { _inverted = d > 32; _state = 1; _got = 0; _pls = 0; SyncHits++; }
                        break;
                    }
                case 1:
                    {
                        _pls = (_pls << 1) | (_inverted ? bit ^ 1 : bit);
                        if (++_got < 64) break;
                        var known = false;
                        foreach (var word in PlsWords) known |= BitOperations.PopCount(_pls ^ word) <= 15;   // code distance 32
                        if (!known) { _state = 0; _sr = 0; break; }
                        _state = 2; _got = 0;
                        break;
                    }
                default:
                    _soft[_got++] = _inverted ? -s : s;
                    if (_got == (ShortData + 32) * 16 && TryFinish(ShortData)) { _state = 0; _sr = 0; }
                    else if (_got == _soft.Length)
                    {
                        if (!TryFinish(LongData)) FramesBad++;
                        _state = 0; _sr = 0;
                    }
                    break;
            }
        }

        private bool TryFinish(int k)
        {
            // The description sends G1 first and G2 inverted second, Ccsds.Conv expects (G2, inverted G1): each pair is swapped and negated
            // (checked on real recordings: the frames come out identical to the ones published by SatNOGS).
            var pairs = new float[(k + 32) * 16];
            for (var i = 0; i + 1 < pairs.Length; i += 2) { pairs[i] = -_soft[i + 1]; pairs[i + 1] = -_soft[i]; }
            var bits = Ccsds.Conv.Decode(pairs);
            var coded = new byte[k + 32];
            for (var i = 0; i < coded.Length * 8; i++) coded[i >> 3] |= (byte)(bits[i] << (7 - (i & 7)));
            Ccsds.Randomize(coded);

            var pad = 223 - k;                                   // virtual fill, restored in front
            var full = new byte[255];
            Array.Copy(coded, 0, full, pad, coded.Length);
            var conventional = _rs.ToConventional(full);
            var n = _rs.Decode(conventional);
            if (n < 0) return false;
            var fixedFull = _rs.ToDual(conventional);
            if (!Ax100Deframer.PaddingIntact(fixedFull, pad)) return false;
            FramesGood++;
            var data = new byte[k];
            Array.Copy(fixedFull, pad, data, 0, k);
            OnFrame?.Invoke(Payload(data), n);
            return true;
        }

        /// <summary>The AX.25 packet of a data block of type FF08, or the block itself for any other type.</summary>
        public static byte[] Payload(byte[] data)
        {
            if (data.Length > 4 && data[0] == 0x08 && data[1] == 0xFF)
            {
                var len = data[2] | (data[3] << 8);
                if (len > 0 && len <= data.Length - 4) return data[4..(4 + len)];
            }
            return data;
        }
    }
}
