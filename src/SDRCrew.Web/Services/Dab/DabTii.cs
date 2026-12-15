using System;
using System.Collections.Generic;
using System.Numerics;

namespace SDRCrew.Web.Services.Dab
{
    /// <summary>One transmitter heard: main identifier (the pattern, 0-69), sub identifier (the comb, 0-23) and how far it stands out of the noise.</summary>
    public readonly record struct DabTransmitter(int MainId, int SubId, double StrengthDb);

    /// <summary>
    /// Transmitter Identification Information (ETSI EN 300 401 clause 14.8), transmission mode I. In every other null symbol each transmitter of the
    /// network switches on a few carriers of its own, in pairs with the same phase: the comb says which sub identifier, the four groups used say which
    /// main identifier. The pairing and the four repetitions across the band follow tii-decoder.cpp of welle.io
    /// (Copyright (C) 2018 Matthias P. Braendli, GPL-2.0-or-later). Here the pair products are summed over many frames, which keeps the signal and
    /// averages the noise away, and the threshold is taken from the noise floor of the sum itself.
    /// </summary>
    public sealed class DabTii
    {
        private const int Fft = 2048;
        private static readonly int[] Starts = { Fft - 768, Fft - 384, 1, 385 };
        // the 70 patterns of four groups out of eight, in the order of the standard: ascending as 8-bit numbers with the first group as the top bit
        private static readonly int[] Patterns = BuildPatterns();
        private static int[] BuildPatterns()
        {
            var list = new List<int>(70);
            for (var v = 0; v < 256; v++) if (BitOperations.PopCount((uint)v) == 4) list.Add(v);
            return list.ToArray();
        }

        private readonly Complex[] _sum = new Complex[192];
        private int _frames;
        public int Frames => _frames;

        public void Reset() { Array.Clear(_sum); _frames = 0; }

        /// <summary>Adds the spectrum (2048 bins, frequency corrected so that bin 0 is the centre carrier) of one null symbol.</summary>
        public void Add(Complex[] nullFft)
        {
            foreach (var start in Starts)
                for (var i = 0; i < 192; i++)
                    _sum[i] += nullFft[start + 2 * i] * Complex.Conjugate(nullFft[start + 2 * i + 1]);
            _frames++;
        }

        public IReadOnlyList<DabTransmitter> Detect(int max = 6)
        {
            var result = new List<DabTransmitter>();
            if (_frames < 10) return result;
            var mag = new double[192];
            for (var i = 0; i < 192; i++) mag[i] = _sum[i].Magnitude;
            var sorted = (double[])mag.Clone();
            Array.Sort(sorted);
            var floor = sorted[96]; // the median: a handful of transmitters light only a few of the 192 pairs
            if (floor <= 0) return result;

            var group = new (double m, int b)[8];
            for (var comb = 0; comb < 24; comb++)
            {
                for (var b = 0; b < 8; b++) group[b] = (mag[comb + 24 * b], b);
                Array.Sort(group, (x, y) => y.m.CompareTo(x.m));
                // four groups well above the noise and clearly above the other four
                if (group[3].m < 6 * floor || group[3].m < 2 * group[4].m) continue;
                var bits = 0;
                for (var k = 0; k < 4; k++) bits |= 0x80 >> group[k].b;
                var mean = (group[0].m + group[1].m + group[2].m + group[3].m) / 4;
                result.Add(new DabTransmitter(Array.IndexOf(Patterns, bits), comb, 10 * Math.Log10(mean / floor)));
            }
            result.Sort((x, y) => y.StrengthDb.CompareTo(x.StrengthDb));
            if (result.Count > max) result.RemoveRange(max, result.Count - max);
            return result;
        }
    }
}
