using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Xml.Linq;

namespace SDRCrew.Desktop.Infrastructure
{
    // The line/fill icons of the earlier 433/868 monitor (24x24 viewBox SVG fragments, original
    // hand-drawn art), rendered as WPF DrawingImages so the native view looks the same. The SVG
    // strings are kept verbatim and parsed at runtime; "currentColor" becomes the brush passed in.
    public static class CategoryIcons
    {
        private static readonly Dictionary<string, string> Icons = new()
        {
            ["temp-humidity"] = "<path d=\"M10.5 14.4V5.5a1.5 1.5 0 0 1 3 0v8.9a3 3 0 1 1-3 0Z\"/>",
            ["rain"] = "<path d=\"M7 14a4 4 0 0 1 .6-7.9 5 5 0 0 1 9.6 1.3A3.5 3.5 0 0 1 17 14H7Z\"/>"
                + "<rect x=\"8.2\" y=\"16\" width=\"1.6\" height=\"4\" rx=\"0.8\" transform=\"rotate(20 9 18)\"/>"
                + "<rect x=\"11.2\" y=\"16\" width=\"1.6\" height=\"4\" rx=\"0.8\" transform=\"rotate(20 12 18)\"/>"
                + "<rect x=\"14.2\" y=\"16\" width=\"1.6\" height=\"4\" rx=\"0.8\" transform=\"rotate(20 15 18)\"/>",
            ["motion"] = "<circle cx=\"12\" cy=\"15.2\" r=\"1.8\"/>"
                + "<path d=\"M8 12a5.7 5.7 0 0 1 8 0\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\" stroke-linecap=\"round\"/>"
                + "<path d=\"M5.3 8.7a9.5 9.5 0 0 1 13.4 0\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\" stroke-linecap=\"round\"/>",
            ["door"] = "<rect x=\"4.2\" y=\"3.5\" width=\"14\" height=\"17\" rx=\"1\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\"/>"
                + "<rect x=\"6.7\" y=\"6.2\" width=\"9\" height=\"11.6\" rx=\"0.6\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.2\"/>"
                + "<circle cx=\"14\" cy=\"12\" r=\"1\"/>",
            ["leak"] = "<path d=\"M12 3.2c3.2 4.3 6.2 8.3 6.2 11.4a6.2 6.2 0 1 1-12.4 0c0-3.1 3-7.1 6.2-11.4Z\"/>",
            ["water"] = "<circle cx=\"12\" cy=\"12\" r=\"7.6\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\"/>"
                + "<path d=\"M12 12 8.6 8.6\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.8\" stroke-linecap=\"round\"/>"
                + "<circle cx=\"12\" cy=\"12\" r=\"1.3\"/>",
            ["energy"] = "<path d=\"M13 2 5 13.5h5.2L10 22l8-11.5h-5.2L13 2Z\"/>",
            ["safety"] = "<path d=\"M12 2.5a1.2 1.2 0 0 1 1.2 1.2v.7a6.5 6.5 0 0 1 5.3 6.4v3.4l1.4 2.4a1 1 0 0 1-.9 1.5H5a1 1 0 0 1-.9-1.5l1.4-2.4V11a6.5 6.5 0 0 1 5.3-6.4v-.7A1.2 1.2 0 0 1 12 2.5Z\"/>"
                + "<path d=\"M9.5 19.5a2.5 2.5 0 0 0 5 0Z\"/>",
            ["tank"] = "<path d=\"M6 6c0-1.4 2.7-2.5 6-2.5S18 4.6 18 6v12c0 1.4-2.7 2.5-6 2.5S6 19.4 6 18V6Z\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\"/>"
                + "<path d=\"M6 6c0 1.4 2.7 2.5 6 2.5S18 7.4 18 6\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\"/>"
                + "<rect x=\"10.5\" y=\"10\" width=\"3\" height=\"6\" rx=\"0.6\"/>",
            ["remote"] = "<rect x=\"7\" y=\"2.5\" width=\"10\" height=\"19\" rx=\"3\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\"/>"
                + "<circle cx=\"12\" cy=\"8.3\" r=\"1.3\"/><circle cx=\"12\" cy=\"12.8\" r=\"1.3\"/><circle cx=\"12\" cy=\"17\" r=\"1\"/>",
            ["tpms"] = "<circle cx=\"12\" cy=\"12\" r=\"8.3\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.8\"/>"
                + "<circle cx=\"12\" cy=\"12\" r=\"2.8\"/>"
                + "<path d=\"M12 3.7v2.3M12 18v2.3M20.3 12h-2.3M6 12H3.7M17.8 6.2l-1.6 1.6M7.8 16.2l-1.6 1.6M17.8 17.8l-1.6-1.6M7.8 7.8 6.2 6.2\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.6\" stroke-linecap=\"round\"/>",
            ["scale"] = "<path d=\"M12 4v15M8 20.5h8\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.7\" stroke-linecap=\"round\"/>"
                + "<path d=\"M4 8h16\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.7\" stroke-linecap=\"round\"/>"
                + "<path d=\"M4 8 1.8 12.5a2.5 2.5 0 0 0 4.4 0L4 8ZM20 8l-2.2 4.5a2.5 2.5 0 0 0 4.4 0L20 8Z\"/>",
            ["pool"] = "<path d=\"M2.5 9c1.6 1.3 3.2 1.3 4.8 0s3.2-1.3 4.8 0 3.2 1.3 4.8 0 3.2-1.3 4.8 0\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.7\" stroke-linecap=\"round\"/>"
                + "<path d=\"M2.5 15c1.6 1.3 3.2 1.3 4.8 0s3.2-1.3 4.8 0 3.2 1.3 4.8 0 3.2-1.3 4.8 0\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.7\" stroke-linecap=\"round\"/>",
            ["air"] = "<path d=\"M3 8h10.5a2.5 2.5 0 1 0-2.2-3.7\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.7\" stroke-linecap=\"round\"/>"
                + "<path d=\"M3 12.5h14.5a2.5 2.5 0 1 1-2.2 3.7\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.7\" stroke-linecap=\"round\"/>"
                + "<path d=\"M3 17h8.5\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.7\" stroke-linecap=\"round\"/>",
            ["generic"] = "<circle cx=\"12\" cy=\"6\" r=\"1.6\"/>"
                + "<path d=\"M12 7.5V19M8.5 20h7\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.7\" stroke-linecap=\"round\"/>"
                + "<path d=\"M9 4.3a4.2 4.2 0 0 0 0 3.4M15 4.3a4.2 4.2 0 0 1 0 3.4\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.5\" stroke-linecap=\"round\"/>",
        };

        private static readonly Dictionary<string, string> MetricIcons = new()
        {
            ["temperature"] = Icons["temp-humidity"],
            ["humidity"] = Icons["leak"],
            ["pressure"] = Icons["water"],
            ["wind"] = Icons["air"],
            ["rain"] = Icons["rain"],
            ["battery"] = "<rect x=\"3.5\" y=\"8\" width=\"15\" height=\"9\" rx=\"2\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.7\"/>"
                + "<rect x=\"19\" y=\"10.5\" width=\"2\" height=\"4\" rx=\"1\"/>"
                + "<rect x=\"5.5\" y=\"10\" width=\"11\" height=\"5\" rx=\"1\"/>",
        };

        public static DrawingImage ForCategory(string? category, Brush brush) =>
            Build(Icons.TryGetValue(category ?? "", out var s) ? s : Icons["generic"], brush);

        public static DrawingImage ForMetric(string metric, Brush brush) =>
            Build(MetricIcons.TryGetValue(metric, out var s) ? s : MetricIcons["temperature"], brush);

        private static DrawingImage Build(string inner, Brush brush)
        {
            var doc = XDocument.Parse("<svg xmlns=\"http://www.w3.org/2000/svg\">" + inner + "</svg>");
            var group = new DrawingGroup();
            // Fixed 24x24 bounds so every icon scales identically inside an Image.
            group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 24, 24))));

            foreach (var el in doc.Root!.Elements())
            {
                Geometry? geometry = el.Name.LocalName switch
                {
                    "path" => Geometry.Parse(Attr(el, "d")),
                    "circle" => new EllipseGeometry(new Point(Num(el, "cx"), Num(el, "cy")), Num(el, "r"), Num(el, "r")),
                    "rect" => new RectangleGeometry(
                        new Rect(Num(el, "x"), Num(el, "y"), Num(el, "width"), Num(el, "height")), Num(el, "rx"), Num(el, "rx")),
                    _ => null,
                };
                if (geometry == null) continue;

                var transform = Attr(el, "transform");
                var m = Regex.Match(transform, @"rotate\(([-\d.]+)\s+([-\d.]+)\s+([-\d.]+)\)");
                if (m.Success)
                {
                    geometry = geometry.Clone();
                    geometry.Transform = new RotateTransform(Parse(m.Groups[1].Value), Parse(m.Groups[2].Value), Parse(m.Groups[3].Value));
                }

                var fillNone = Attr(el, "fill") == "none";
                Pen? pen = null;
                if (Attr(el, "stroke") == "currentColor")
                {
                    pen = new Pen(brush, el.Attribute("stroke-width") != null ? Num(el, "stroke-width") : 1)
                    {
                        StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round,
                    };
                }
                group.Children.Add(new GeometryDrawing(fillNone ? null : brush, pen, geometry));
            }

            group.Freeze();
            var image = new DrawingImage(group);
            image.Freeze();
            return image;
        }

        private static string Attr(XElement el, string name) => el.Attribute(name)?.Value ?? "";
        private static double Num(XElement el, string name) => Parse(Attr(el, name));
        private static double Parse(string s) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }
}
