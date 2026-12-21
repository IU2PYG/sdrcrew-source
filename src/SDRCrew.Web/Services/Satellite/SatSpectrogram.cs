using System;
using System.IO;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>A picture of a whole IQ recording: frequency across, time downwards, power as colour. Made when a recording is decoded, so a pass can be looked at afterwards.</summary>
    public static class SatSpectrogram
    {
        public const int Columns = 512, MaxRows = 600, Fft = 1024;

        /// <summary>Power per picture row and column in dB (rows over the length of the file, the centre frequency in the middle column). Empty when the file is too short.</summary>
        public static double[][] Compute(string cu8, int rows = MaxRows)
        {
            using var fs = File.OpenRead(cu8);
            var samples = fs.Length / 2; var blocks = samples / Fft;
            if (blocks < 4) return Array.Empty<double[]>();
            rows = (int)Math.Min(rows, blocks);
            var result = new double[rows][];
            var raw = new byte[Fft * 2]; var re = new double[Fft]; var im = new double[Fft];
            var win = new double[Fft]; for (var i = 0; i < Fft; i++) win[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / Fft);
            // every row averages up to 8 consecutive blocks taken at the start of its share of the file
            var per = Math.Max(1, (int)Math.Min(8, blocks / rows));
            for (var r = 0; r < rows; r++)
            {
                var acc = new double[Fft]; var n = 0;
                fs.Position = (long)((double)r / rows * blocks) * Fft * 2;
                for (var k = 0; k < per && fs.Read(raw, 0, raw.Length) == raw.Length; k++)
                {
                    for (var i = 0; i < Fft; i++) { re[i] = (raw[i * 2] - 127.5) / 127.5 * win[i]; im[i] = (raw[i * 2 + 1] - 127.5) / 127.5 * win[i]; }
                    SatIqPostDecoder.Fft(re, im);
                    for (var i = 0; i < Fft; i++) acc[i] += re[i] * re[i] + im[i] * im[i];
                    n++;
                }
                var row = new double[Columns];
                for (var c = 0; c < Columns; c++)
                {
                    // two FFT bins per column, the negative frequencies first so that the centre is in the middle
                    var b0 = (c * 2 + Fft / 2) % Fft; var p = (acc[b0] + acc[(b0 + 1) % Fft]) / Math.Max(1, n);
                    row[c] = 10 * Math.Log10(p + 1e-12);
                }
                result[r] = row;
            }
            return result;
        }

        /// <summary>Writes the picture as a PNG; false when the file is too short for one.</summary>
        public static bool Render(string cu8, string pngPath)
        {
            var db = Compute(cu8); if (db.Length == 0) return false;
            var all = new double[db.Length * Columns]; for (var r = 0; r < db.Length; r++) Array.Copy(db[r], 0, all, r * Columns, Columns);
            Array.Sort(all);
            var floor = all[all.Length / 4]; var top = Math.Max(floor + 10, all[(int)(all.Length * 0.9995)]);     // the noise floor is dark, the strongest carriers saturate
            var rgb = new byte[Columns * db.Length * 3];
            for (var r = 0; r < db.Length; r++)
                for (var c = 0; c < Columns; c++)
                {
                    var t = Math.Clamp((db[r][c] - floor) / (top - floor), 0, 1);
                    var (R, G, B) = Colour(t); var o = (r * Columns + c) * 3; rgb[o] = R; rgb[o + 1] = G; rgb[o + 2] = B;
                }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(pngPath))!);
            PngEncoder.Write(pngPath, Columns, db.Length, rgb);
            return true;
        }

        /// <summary>Dark blue, cyan, yellow, white.</summary>
        public static (byte R, byte G, byte B) Colour(double t)
        {
            t = Math.Clamp(t, 0, 1);
            byte L(double a, double b, double f) => (byte)Math.Round(a + (b - a) * f);
            if (t < 0.4) { var f = t / 0.4; return (L(0, 0, f), L(0, 160, f), L(40, 220, f)); }
            if (t < 0.8) { var f = (t - 0.4) / 0.4; return (L(0, 255, f), L(160, 230, f), L(220, 40, f)); }
            var g = (t - 0.8) / 0.2; return (255, L(230, 255, g), L(40, 255, g));
        }
    }
}
