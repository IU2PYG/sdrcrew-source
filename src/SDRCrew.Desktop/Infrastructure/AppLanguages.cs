using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using SDRCrew.Desktop.Views.Settings;

namespace SDRCrew.Desktop.Infrastructure
{
    /// <summary>The languages the user can pick. To publish a new one: add its Translations\&lt;code&gt;.json to SDRCrew.Web,
    /// its Resources\Strings.&lt;code&gt;.resx here, and list it below (the flag is already drawn).</summary>
    public static class AppLanguages
    {
        public sealed record Entry(string Code, string NativeName);

        public static readonly IReadOnlyList<Entry> All = new Entry[]
        {
            new("it", "Italiano"),
            new("en", "English"),
            new("fr", "Français"),
            new("de", "Deutsch"),
            new("es", "Español"),
            new("pt", "Português"),
        };

        public static bool IsKnown(string? code) => code != null && All.Any(l => l.Code == code);

        /// <summary>A 60x40 vector flag (wrap in a Viewbox). Drawn rather than using emoji: Windows renders flag emoji as two letters.</summary>
        public static UIElement Flag(string code) => code switch
        {
            "it" => new FlagItaly(),
            "en" => new FlagUkUs(),
            "fr" => Stripes(true, "#0055A4", "#FFFFFF", "#EF4135"),
            "de" => Stripes(false, "#000000", "#DD0000", "#FFCE00"),
            "es" => Spain(),
            "pt" => Portugal(),
            _ => new Canvas { Width = 60, Height = 40 },
        };

        private static Brush B(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;

        private static Canvas Stripes(bool vertical, string a, string b, string c)
        {
            var cv = new Canvas { Width = 60, Height = 40, ClipToBounds = true };
            var cols = new[] { a, b, c };
            for (int i = 0; i < 3; i++)
            {
                var r = new Rectangle { Fill = B(cols[i]), Width = vertical ? 20 : 60, Height = vertical ? 40 : 40.0 / 3 };
                Canvas.SetLeft(r, vertical ? i * 20 : 0);
                Canvas.SetTop(r, vertical ? 0 : i * 40.0 / 3);
                cv.Children.Add(r);
            }
            return cv;
        }

        private static Canvas Spain()
        {
            var cv = new Canvas { Width = 60, Height = 40, ClipToBounds = true };
            void Bar(double top, double h, string hex) { var r = new Rectangle { Width = 60, Height = h, Fill = B(hex) }; Canvas.SetTop(r, top); cv.Children.Add(r); }
            Bar(0, 10, "#AA151B"); Bar(10, 20, "#F1BF00"); Bar(30, 10, "#AA151B");
            return cv;
        }

        private static Canvas Portugal()
        {
            var cv = new Canvas { Width = 60, Height = 40, ClipToBounds = true };
            var g = new Rectangle { Width = 24, Height = 40, Fill = B("#006600") };
            var r = new Rectangle { Width = 36, Height = 40, Fill = B("#FF0000") };
            Canvas.SetLeft(r, 24); cv.Children.Add(g); cv.Children.Add(r);
            var dot = new Ellipse { Width = 14, Height = 14, Fill = B("#FFDF00") };
            Canvas.SetLeft(dot, 17); Canvas.SetTop(dot, 13); cv.Children.Add(dot);
            return cv;
        }
    }
}
