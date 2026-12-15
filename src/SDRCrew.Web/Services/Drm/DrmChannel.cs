using System;
using System.Numerics;

namespace SDRCrew.Web.Services.Drm
{
    /// <summary>
    /// Channel estimate from the reference cells: every pilot gives the channel at its own place (received / known value); the pilots of the few symbols around the wanted one
    /// together are dense enough in frequency (the scattered pilots move by ScatFreqInt carriers from one symbol to the next) to be interpolated linearly across the carriers.
    /// </summary>
    internal static class DrmChannel
    {
        /// <summary>Symbols on each side of the wanted one whose pilots are averaged (0 = just enough to cover every carrier).</summary>
        public static int Span = 4;

        /// <summary>Weigh the soft values with the estimated noise power as well as with |H|^2.</summary>
        public static bool NoiseWeights = true;

        /// <summary>Channel at every carrier of symbol <paramref name="s"/> (row of <paramref name="y"/>), which is symbol <paramref name="fs"/> of its frame.</summary>
        public static Complex[] Estimate(Complex[][] y, DrmCellMap map, int shift, int s, int fs) => Estimate(y, map, shift, s, fs, out _);

        /// <summary>Same, also returning the noise power per cell estimated from how far the pilots of the window lie from the smoothed channel (leave-one-out residual).</summary>
        public static Complex[] Estimate(Complex[][] y, DrmCellMap map, int shift, int s, int fs, out double noise)
        {
            noise = 1;
            var nc = map.NumCarriers; var n = y[0].Length; var spf = map.SymbolsPerFrame; var t = map.ScatTimeInt;
            var h = new Complex[nc]; var wsum = new double[nc];
            var half = Math.Max(t / 2, Span);                                  // symbols on each side whose pilots are averaged in (the nearest ones count more)
            for (var d = -half; d <= half; d++)
            {
                var sy = s + d; if (sy < 0 || sy >= y.Length) continue;
                var f = (((fs + d) % spf) + spf) % spf; var row = map.Map[f]; var pil = map.Pilots[f]; var wt = 1.0 / (1 + Math.Abs(d) * Math.Abs(d));
                for (var c = 0; c < nc; c++)
                {
                    if (!DrmCellMap.IsPilot(row[c]) || (row[c] & DrmCellMap.DC) != 0) continue;
                    var b = ((c + map.Kmin + shift) % n + n) % n;
                    h[c] += y[sy][b] / pil[c] * wt; wsum[c] += wt;
                }
            }
            var dist = new int[nc]; for (var c = 0; c < nc; c++) { if (wsum[c] > 0) { h[c] /= wsum[c]; dist[c] = 0; } else dist[c] = int.MaxValue; }
            // linear interpolation between the known carriers, nearest value outside
            var first = -1; var prev = -1;
            for (var c = 0; c < nc; c++)
            {
                if (dist[c] == int.MaxValue) continue;
                if (first < 0) { first = c; for (var k = 0; k < c; k++) h[k] = h[c]; }
                else if (c - prev > 1) for (var k = prev + 1; k < c; k++) h[k] = h[prev] + (h[c] - h[prev]) * ((double)(k - prev) / (c - prev));
                prev = c;
            }
            if (first < 0) return h;
            for (var k = prev + 1; k < nc; k++) h[k] = h[prev];
            // noise: residual of every pilot against the smoothed value of its carrier, corrected for the pilot being part of that average
            double acc = 0, cnt = 0;
            for (var d = -half; d <= half; d++)
            {
                var sy = s + d; if (sy < 0 || sy >= y.Length) continue;
                var f = (((fs + d) % spf) + spf) % spf; var row = map.Map[f]; var pil = map.Pilots[f]; var wt = 1.0 / (1 + Math.Abs(d) * Math.Abs(d));
                for (var c = 0; c < nc; c++)
                {
                    if (!DrmCellMap.IsPilot(row[c]) || (row[c] & DrmCellMap.DC) != 0 || wsum[c] <= wt * 1.0001) continue;
                    var b = ((c + map.Kmin + shift) % n + n) % n; var r = (y[sy][b] / pil[c] - h[c]) * (wsum[c] / (wsum[c] - wt));
                    acc += r.Real * r.Real + r.Imaginary * r.Imaginary; cnt++;
                }
            }
            if (cnt > 0) noise = Math.Max(acc / cnt, 1e-12);
            return h;
        }
    }
}
