using System;
using System.Collections.Generic;
using SDRCrew.Web.Models.Dab;

namespace SDRCrew.Web.Services.Dab
{
    // Turns the 9216 soft/hard bits recovered from one transmission frame's 3 FIC OFDM symbols
    // (Mode I: symbols l=2,3,4, 3072 bits each after QPSK demod - see clause 14.4.1.1) into FIBs,
    // and the FIBs into ensemble/service info. Pipeline per clause 11.2.1 + 10.2 + 5.2.1:
    //   depuncture -> Viterbi decode (768 bits = 3 FIBs) -> energy-dispersal descramble
    //   -> per-FIB CRC-16 check -> FIG parsing.
    public class DabFicDecoder
    {
        // Puncturing vectors from Table 13 (PI=16, PI=15) and the fixed tail vector VT, built by
        // repeating the documented 4-bit groups rather than hand-typing 32-char literals.
        private static readonly bool[] Pi16 = ParseVector(string.Concat(System.Linq.Enumerable.Repeat("1110", 8)));
        private static readonly bool[] Pi15 = ParseVector(string.Concat(System.Linq.Enumerable.Repeat("1110", 7)) + "1100");
        private static readonly bool[] Vt = ParseVector(string.Concat(System.Linq.Enumerable.Repeat("1100", 6)), 24);

        private static bool[] ParseVector(string s, int length = 32)
        {
            if (s.Length != length) throw new InvalidOperationException($"Puncturing vector length mismatch: expected {length}, got {s.Length}.");
            var v = new bool[length];
            for (var i = 0; i < length; i++) v[i] = s[i] == '1';
            return v;
        }

        public DabEnsembleInfo Ensemble { get; } = new();
        public Dictionary<uint, DabServiceInfo> Services { get; } = new();
        // FIG 0/1 (basic sub-channel organization) - where each sub-channel's bits live inside a
        // CIF and how they're convolutionally protected, needed by the MSC/audio extraction path.
        public Dictionary<int, DabSubChannelInfo> SubChannels { get; } = new();

        public int FibsOk { get; private set; }
        public int FibsFailed { get; private set; }

        // Called at the start of every session (DabEngine.StartAsync): without this, switching
        // channels (or restarting on the same one) kept showing the PREVIOUS channel's ensemble
        // and station list forever, since Ensemble/Services/FibsOk/FibsFailed are only ever added
        // to, never cleared, by ProcessFib - found live when the user changed the DAB channel and
        // the station table didn't update.
        public void Reset()
        {
            Ensemble.EId = 0;
            Ensemble.Label = null;
            Services.Clear();
            SubChannels.Clear();
            FibsOk = 0;
            FibsFailed = 0;
            Array.Clear(LastMetrics, 0, LastMetrics.Length);
        }

        // frameBits: the 9216 QPSK-demodulated SOFT values for one transmission frame's FIC
        // (symbols l=2,3,4 concatenated, each contributing p_l,0..p_l,3071 in that order - clause
        // 14.4.1.1 makes this a straight serial concatenation, no extra shuffling needed here).
        // Soft, not hard 0/1, since round 15 (README "Aggiornamento 15") - see
        // DabViterbiDecoder's SoftZero/SoftOne/Erased constants for the value convention.
        // Per-codeword Viterbi path metric from the most recent ProcessFrame call - lower is a
        // closer match (0 = a perfect, full-confidence decode); used as a rough SNR proxy when
        // debugging, independent of whether the CRC happens to pass or fail.
        public int[] LastMetrics { get; } = new int[4];

        public void ProcessFrame(sbyte[] frameBits)
        {
            for (var r = 0; r < 4; r++)
            {
                var codeword = new sbyte[2304];
                Array.Copy(frameBits, r * 2304, codeword, 0, 2304);
                var infoBits = DecodeCodeword(codeword, out var metric);
                LastMetrics[r] = metric;
                DabEnergyDispersal.Descramble(infoBits, 0, 768);

                for (var fib = 0; fib < 3; fib++)
                {
                    var fibBits = new byte[256];
                    Array.Copy(infoBits, fib * 256, fibBits, 0, 256);
                    ProcessFib(fibBits);
                }
            }
        }

        // Used by DabSelfTest's offline round-trip check: Viterbi metric for just the first
        // 2304-bit codeword of a candidate frame-bits array.
        public static int QuickMetric(sbyte[] frameBits)
        {
            var codeword = new sbyte[2304];
            Array.Copy(frameBits, 0, codeword, 0, 2304);
            DecodeCodeword(codeword, out var metric);
            return metric;
        }

        private static byte[] DecodeCodeword(sbyte[] received2304, out int metric)
        {
            // Reconstruct the 3096-bit (774-step) mother codeword with erasures at punctured
            // positions, then Viterbi-decode. See clause 11.1.2/11.2.1.
            var full = new sbyte[3096];
            var pos = 0; // index into received2304

            for (var block = 0; block < 24; block++)
            {
                var vector = block < 21 ? Pi16 : Pi15;
                for (var sub = 0; sub < 4; sub++)
                {
                    var baseIndex = block * 128 + sub * 32;
                    for (var i = 0; i < 32; i++)
                    {
                        full[baseIndex + i] = vector[i] ? received2304[pos++] : DabViterbiDecoder.Erased;
                    }
                }
            }

            for (var i = 0; i < 24; i++)
                full[3072 + i] = Vt[i] ? received2304[pos++] : DabViterbiDecoder.Erased;

            return DabViterbiDecoder.Decode(full, 774, out metric);
        }

        private void ProcessFib(byte[] fibBits)
        {
            var bytes = new byte[32];
            for (var i = 0; i < 256; i++)
                bytes[i / 8] |= (byte)(fibBits[i] << (7 - i % 8));

            var expected = (ushort)((bytes[30] << 8) | bytes[31]);
            var actual = DabCrc16.Compute(bytes.AsSpan(0, 30));
            if (actual != expected)
            {
                FibsFailed++;
                return;
            }
            FibsOk++;

            DabFigParser.ParseFib(bytes.AsSpan(0, 30), Ensemble, Services, SubChannels);
        }
    }
}
