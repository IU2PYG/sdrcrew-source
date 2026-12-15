using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Brightness temperature of the MSU-MR infrared channels 4, 5 and 6 (3.7, 10.8 and 11.9 um). Every HRPT line carries what each detector read on a cold and on a hot black body and,
    /// every few lines, the temperatures of the two bodies: radiance is linear between them. Layout and wavenumbers are the publicly documented ones (facts only, no code taken).
    /// </summary>
    public static class MeteorMsuCalibration
    {
        private const double C1 = 1.1910427e-5, C2 = 1.4387752;                          // Planck constants for radiance per wavenumber (cm-1)
        private static readonly double[] Wavenumber = { 2695.9743, 925.4075, 839.8979 };

        /// <summary>The scale of the pictures: white at the coldest, black at the warmest.</summary>
        public const double ColdestC = -70, WarmestC = 50;

        private static double Radiance(double kelvin, double v) => C1 * v * v * v / (Math.Exp(C2 * v / kelvin) - 1);
        private static double Kelvin(double radiance, double v) => C2 * v / Math.Log(C1 * v * v * v / radiance + 1);

        /// <summary>Temperatures (kelvin) of the cold and hot bodies over the pass, or null when no line carries them.</summary>
        public static (double Cold, double Hot)? Bodies(IReadOnlyList<MeteorHrpt.Line> lines)
        {
            var cold = new List<double>(); var hot = new List<double>();
            foreach (var l in lines)
            {
                if (l.Head is not { Length: >= 50 } h || h[13] != 0x0F) continue;          // only these lines carry the analogue telemetry
                double T(int i) => -(sbyte)h[14 + i] * 0.5 + 273.15;
                var extra = h[12] >> 4 == 2 ? 40 : 0;                                      // Meteor-M N2-2 reports the cold body 40 degrees low
                var c = (T(9) + T(10)) / 2 + extra; var w = (T(12) + T(13)) / 2;
                if (c is > 200 and < 300 && w is > 280 and < 340 && w - c > 20) { cold.Add(c); hot.Add(w); }
            }
            if (cold.Count == 0) return null;
            cold.Sort(); hot.Sort(); return (cold[cold.Count / 2], hot[hot.Count / 2]);
        }

        /// <summary>The two black body readings of a channel (3..5) in one line, in counts.</summary>
        private static (int Cold, int Hot) Views(byte[] head, int channel)
        {
            int Word(int i)
            {
                var p = 35 + i / 4 * 5; ulong w = 0; for (var k = 0; k < 5; k++) w = w << 8 | head[p + k];
                return (int)(w >> (30 - 10 * (i % 4)) & 0x3FF);
            }
            return (Word(channel * 2), Word(channel * 2 + 1));
        }

        /// <summary>Brightness temperature in kelvin of every pixel of channel 3, 4 or 5 (index of the six), NaN where it cannot be told; null without calibration data.</summary>
        public static float[]? Temperatures(IReadOnlyList<MeteorHrpt.Line> lines, int channel)
        {
            if (channel is < 3 or > 5 || Bodies(lines) is not { } bodies) return null;
            var v = Wavenumber[channel - 3]; double lo = Radiance(bodies.Cold, v), hi = Radiance(bodies.Hot, v);
            var views = lines.Select(l => l.Head is { Length: >= 50 } h ? Views(h, channel) : (Cold: 0, Hot: 0)).ToArray();
            var result = new float[lines.Count * MeteorHrpt.Pixels]; Array.Fill(result, float.NaN);
            for (var r = 0; r < lines.Count; r++)
            {
                // the readings are noisy and a line can be damaged: the median of the neighbouring lines
                var near = views.Skip(Math.Max(0, r - 25)).Take(51).Where(x => x.Cold > 0 && x.Hot > 0).ToArray();
                if (near.Length < 5) continue;
                var cold = near.Select(x => x.Cold).OrderBy(x => x).ElementAt(near.Length / 2); var hot = near.Select(x => x.Hot).OrderBy(x => x).ElementAt(near.Length / 2);
                if (hot == cold) continue;
                for (var x = 0; x < MeteorHrpt.Pixels; x++)
                {
                    var count = lines[r].Channels[channel][x]; if (count == 0) continue;
                    var rad = lo + (count - cold) * (hi - lo) / (hot - cold);
                    if (rad > 0) result[r * MeteorHrpt.Pixels + x] = (float)Kelvin(rad, v);
                }
            }
            return result;
        }

        /// <summary>The picture of a channel's temperatures on the fixed scale (black where unknown).</summary>
        public static byte[] Picture(float[] kelvin)
        {
            var px = new byte[kelvin.Length];
            for (var i = 0; i < px.Length; i++)
                if (!float.IsNaN(kelvin[i])) px[i] = (byte)Math.Clamp((WarmestC - (kelvin[i] - 273.15)) / (WarmestC - ColdestC) * 255, 1, 255);
            return px;
        }

        /// <summary>The temperature pictures of the infrared channels that are transmitted, with their name ("temp5") for files and maps.</summary>
        public static List<(string Name, byte[] Image)> Pictures(IReadOnlyList<MeteorHrpt.Line> lines, Action<string>? log = null)
        {
            var res = new List<(string, byte[])>();
            for (var c = 3; c < 6; c++)
            {
                if (lines.Count(l => l.Channels[c].Any(x => x > 0)) < lines.Count / 2 || Temperatures(lines, c) is not { } t) continue;
                var sorted = t.Where(x => !float.IsNaN(x)).OrderBy(x => x).ToArray(); if (sorted.Length == 0) continue;
                log?.Invoke($"MSU-MR canale {c + 1}: temperature da {sorted[sorted.Length / 100] - 273.15:0} a {sorted[sorted.Length * 99 / 100] - 273.15:0} gradi (mediana {sorted[sorted.Length / 2] - 273.15:0}); nelle immagini bianco = {ColdestC:0}, nero = {WarmestC:0}");
                res.Add(($"temp{c + 1}", Picture(t)));
            }
            return res;
        }
    }
}
