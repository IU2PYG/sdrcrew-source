using System;
using SDRCrew.Web;

namespace SDRCrew.Desktop.Controls
{
    /// <summary>The 16 colour palettes of the waterfall / 3D waterfall (256 steps from the noise floor to the hottest signal).</summary>
    public static class PanPalettes
    {
        public const int Count = 16;

        public static string[] Names() => new[]
        {
            Loc.T("Arcobaleno", "Rainbow"), Loc.T("Fuoco", "Fire"), Loc.T("Ghiaccio", "Ice"), Loc.T("Grigi", "Grey"),
            "Yaesu 3DSS", Loc.T("Verde fosforo", "Phosphor green"), Loc.T("Ambra", "Amber"), "Viridis",
            "Magma", "Inferno", "Plasma", "Turbo",
            Loc.T("Blu e bianco", "Blue and white"), "Jet", Loc.T("Oceano", "Ocean"), Loc.T("Tramonto", "Sunset"),
        };

        private static readonly (double T, int R, int G, int B)[][] Stops =
        {
            Array.Empty<(double, int, int, int)>(),                                                                         // 0: rainbow, computed
            new[] { (0.0, 0, 0, 0), (0.3, 140, 0, 0), (0.6, 255, 120, 0), (0.85, 255, 230, 60), (1.0, 255, 255, 255) },
            new[] { (0.0, 0, 0, 10), (0.35, 0, 40, 160), (0.65, 0, 170, 255), (1.0, 255, 255, 255) },
            new[] { (0.0, 0, 0, 0), (1.0, 255, 255, 255) },
            new[] { (0.0, 0, 10, 70), (0.3, 0, 60, 220), (0.55, 0, 200, 255), (0.8, 255, 80, 60), (1.0, 255, 40, 40) },
            new[] { (0.0, 0, 8, 0), (0.5, 0, 150, 30), (1.0, 190, 255, 190) },
            new[] { (0.0, 10, 4, 0), (0.5, 190, 90, 0), (1.0, 255, 220, 120) },
            new[] { (0.0, 68, 1, 84), (0.25, 59, 82, 139), (0.5, 33, 145, 140), (0.75, 94, 201, 98), (1.0, 253, 231, 37) },
            new[] { (0.0, 0, 0, 4), (0.25, 81, 18, 124), (0.5, 183, 55, 121), (0.75, 252, 137, 97), (1.0, 252, 253, 191) },
            new[] { (0.0, 0, 0, 4), (0.25, 87, 16, 110), (0.5, 188, 55, 84), (0.75, 249, 142, 9), (1.0, 252, 255, 164) },
            new[] { (0.0, 13, 8, 135), (0.25, 126, 3, 168), (0.5, 204, 71, 120), (0.75, 248, 149, 64), (1.0, 240, 249, 33) },
            new[] { (0.0, 48, 18, 59), (0.2, 70, 130, 240), (0.4, 30, 220, 170), (0.6, 160, 250, 60), (0.8, 250, 170, 40), (1.0, 122, 4, 3) },
            new[] { (0.0, 2, 4, 24), (0.25, 8, 20, 90), (0.5, 40, 70, 200), (0.72, 140, 170, 255), (0.88, 255, 255, 255), (1.0, 255, 235, 130) },
            new[] { (0.0, 0, 0, 128), (0.125, 0, 0, 255), (0.375, 0, 255, 255), (0.625, 255, 255, 0), (0.875, 255, 0, 0), (1.0, 128, 0, 0) },
            new[] { (0.0, 0, 5, 15), (0.4, 0, 70, 110), (0.7, 0, 190, 190), (1.0, 230, 255, 255) },
            new[] { (0.0, 10, 0, 30), (0.3, 90, 0, 120), (0.6, 230, 60, 60), (0.85, 255, 170, 0), (1.0, 255, 250, 150) },
        };

        public static uint[] Build(int index)
        {
            index = Math.Clamp(index, 0, Count - 1);
            var p = new uint[256];
            for (var i = 0; i < 256; i++)
            {
                var t = i / 255.0;
                int r, g, b;
                if (Stops[index].Length == 0) (r, g, b) = Hsl(240 - t * 240, 0.9, (20 + t * 40) / 100.0);
                else
                {
                    var st = Stops[index];
                    var k = 1;
                    while (k < st.Length - 1 && t > st[k].T) k++;
                    var a = st[k - 1]; var c = st[k];
                    var u = Math.Clamp((t - a.T) / (c.T - a.T), 0, 1);
                    r = (int)Math.Round(a.R + (c.R - a.R) * u); g = (int)Math.Round(a.G + (c.G - a.G) * u); b = (int)Math.Round(a.B + (c.B - a.B) * u);
                }
                p[i] = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
            }
            return p;
        }

        private static (int R, int G, int B) Hsl(double h, double s, double l)
        {
            var c = (1 - Math.Abs(2 * l - 1)) * s;
            var x = c * (1 - Math.Abs(h / 60 % 2 - 1));
            var m = l - c / 2;
            double r, g, b;
            if (h < 60) (r, g, b) = (c, x, 0);
            else if (h < 120) (r, g, b) = (x, c, 0);
            else if (h < 180) (r, g, b) = (0, c, x);
            else if (h < 240) (r, g, b) = (0, x, c);
            else if (h < 300) (r, g, b) = (x, 0, c);
            else (r, g, b) = (c, 0, x);
            return ((int)Math.Round((r + m) * 255), (int)Math.Round((g + m) * 255), (int)Math.Round((b + m) * 255));
        }
    }
}
