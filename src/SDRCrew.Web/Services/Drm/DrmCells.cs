using System;
using System.Collections.Generic;
using System.Numerics;

namespace SDRCrew.Web.Services.Drm
{
    /// <summary>Picks the cells of one logical channel (FAC, SDC) out of the demodulated symbols, equalised and weighted with the channel (cell * conj(H) / |H|^2).</summary>
    internal static class DrmCells
    {
        /// <summary>Cells flagged <paramref name="flag"/> in the first <paramref name="symbols"/> symbols of the frame starting at row <paramref name="s0"/>; null if the frame is not completely inside the buffer or the count is wrong.</summary>
        public static Complex[]? Frame(Complex[][] y, DrmCellMap map, int shift, int s0, int flag, int symbols, int expected) => Frame(y, map, shift, s0, flag, symbols, expected, out _);

        /// <summary>Same, also returning |H|^2 of every cell (the reliability of its soft bits).</summary>
        public static Complex[]? Frame(Complex[][] y, DrmCellMap map, int shift, int s0, int flag, int symbols, int expected, out double[] weights)
        {
            var cells = new List<Complex>(); var ws = new List<double>(); var n = y[0].Length; weights = Array.Empty<double>();
            if (s0 < 3 || s0 + symbols + 3 > y.Length) return null;
            for (var fs = 0; fs < symbols; fs++)
            {
                var s = s0 + fs; var h = DrmChannel.Estimate(y, map, shift, s, fs, out var nz); if (!DrmChannel.NoiseWeights) nz = 1;
                for (var c = 0; c < map.NumCarriers; c++)
                {
                    if ((map.Map[fs][c] & flag) == 0) continue;
                    var b = ((c + map.Kmin + shift) % n + n) % n; var p = Math.Max(1e-12, h[c].Magnitude * h[c].Magnitude);
                    cells.Add(y[s][b] * Complex.Conjugate(h[c]) / p); ws.Add(p / nz);
                }
            }
            weights = ws.ToArray();
            return cells.Count == expected ? cells.ToArray() : null;
        }

        /// <summary>The MSC cells of the superframe that starts at row <paramref name="s0"/>, as three logical frames of NumMscCellsPerFrame cells (the dummy cells at the end are dropped); w = |H|^2 of each cell.</summary>
        public static bool Msc(Complex[][] y, DrmCellMap map, int shift, int s0, out Complex[][] z, out double[][] w)
        {
            var nf = map.NumMscCellsPerFrame; var n = y[0].Length; z = new Complex[3][]; w = new double[3][];
            var all = new List<Complex>(); var aw = new List<double>(); var spf = map.SymbolsPerFrame;
            if (s0 < 3 || s0 + 3 * spf + 3 > y.Length) return false;
            for (var row = 0; row < 3 * spf; row++)
            {
                var s = s0 + row; var h = DrmChannel.Estimate(y, map, shift, s, row % spf);
                for (var c = 0; c < map.NumCarriers; c++)
                {
                    if ((map.Map[row][c] & DrmCellMap.Msc) == 0) continue;
                    var b = ((c + map.Kmin + shift) % n + n) % n; var p = Math.Max(1e-12, h[c].Magnitude * h[c].Magnitude);
                    all.Add(y[s][b] * Complex.Conjugate(h[c]) / p); aw.Add(p);
                }
            }
            if (all.Count < 3 * nf) return false;
            for (var f = 0; f < 3; f++) { z[f] = all.GetRange(f * nf, nf).ToArray(); w[f] = aw.GetRange(f * nf, nf).ToArray(); }
            return true;
        }

        /// <summary>The MSC cells (and |H|^2) of the transmission frame number <paramref name="frameInSuper"/> (0..2) of a superframe, the frame starting at row <paramref name="s0"/> of <paramref name="y"/>.</summary>
        public static bool MscFrame(Complex[][] y, DrmCellMap map, int shift, int s0, int frameInSuper, out Complex[] z, out double[] w)
        {
            var spf = map.SymbolsPerFrame; var n = y[0].Length; var zs = new List<Complex>(); var ws = new List<double>(); z = Array.Empty<Complex>(); w = Array.Empty<double>();
            if (s0 < 3 || s0 + spf + 3 > y.Length) return false;
            for (var fs = 0; fs < spf; fs++)
            {
                var s = s0 + fs; var h = DrmChannel.Estimate(y, map, shift, s, fs, out var nz); if (!DrmChannel.NoiseWeights) nz = 1; var row = map.Map[frameInSuper * spf + fs];
                for (var c = 0; c < map.NumCarriers; c++)
                {
                    if ((row[c] & DrmCellMap.Msc) == 0) continue;
                    var b = ((c + map.Kmin + shift) % n + n) % n; var p = Math.Max(1e-12, h[c].Magnitude * h[c].Magnitude);
                    zs.Add(y[s][b] * Complex.Conjugate(h[c]) / p); ws.Add(p / nz);
                }
            }
            z = zs.ToArray(); w = ws.ToArray(); return true;
        }

        /// <summary>Row of the first frame start in a buffer whose frame phase (symbols from a frame start to row 0) is known.</summary>
        public static int FirstFrame(DrmCellMap map, int framePhase) => (map.SymbolsPerFrame - framePhase) % map.SymbolsPerFrame;

        /// <summary>The spectrum occupancy (0..5) is not known before the first FAC: try all six and keep the one whose FAC blocks pass the CRC.</summary>
        public static int FindOccupancy(Complex[][] y, DrmMode mode, int rate, int shift, int framePhase, out int validFac)
        {
            var best = -1; validFac = 0;
            for (var occ = 0; occ < 6; occ++)
            {
                DrmCellMap map;
                try { map = new DrmCellMap(mode, occ, rate); } catch { continue; }
                if (map.NumCarriers + 2 > y[0].Length) continue;
                var first = FirstFrame(map, framePhase); var ok = 0;
                for (var s0 = first; s0 + map.SymbolsPerFrame <= y.Length; s0 += map.SymbolsPerFrame)
                {
                    var c = Frame(y, map, shift, s0, DrmCellMap.Fac, map.SymbolsPerFrame, DrmCellMap.NumFacCells);
                    if (c != null && DrmFac.TryDecode(c, out var info, out _) && info!.Occupancy == occ) ok++;
                }
                if (ok > validFac) { validFac = ok; best = occ; }
            }
            return best;
        }
    }
}
