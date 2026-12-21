using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Calibration tables that travel with the geostationary pictures, read as SatDump's xRIT processor does (GPL-3): GOES, Himawari and GK-2A put a text
    /// table "count:=value" in the image data function header (type 3) of each picture; Elektro-L sends one binary table for the ten MSU-GS channels in its
    /// PRO file.
    /// </summary>
    public sealed class XritCalibration
    {
        private readonly int[] _counts;
        private readonly double[] _values;
        public bool IsTemperature { get; }

        private XritCalibration(IEnumerable<KeyValuePair<int, double>> table, bool temperature)
        {
            var list = table.ToList();
            _counts = list.Select(p => p.Key).ToArray(); _values = list.Select(p => p.Value).ToArray(); IsTemperature = temperature;
        }

        /// <summary>The table of an image data function header; null when it is not a calibration (no albedo or temperature table).</summary>
        public static XritCalibration? Parse(string text)
        {
            var lines = text.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length < 4 || !lines[0].Contains("HALFTONE:=")) return null;
            var head = lines[1] + "\n" + lines[2];
            var temperature = head.Contains("brightness_temperature") || head.Contains("_UNIT:=KELVIN");
            var percent = head.Contains("_UNIT:=PERCENT") || head.Contains("_UNIT:=ALBEDO(%)");
            if (!temperature && !percent && !head.Contains("albedo")) return null;
            var table = new SortedDictionary<int, double>();
            foreach (var line in lines.Skip(3))
            {
                var at = line.IndexOf(":=", StringComparison.Ordinal);
                if (at > 0 && int.TryParse(line.AsSpan(0, at), out var count) && count >= 0
                    && double.TryParse(line.AsSpan(at + 2), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                    table[count] = percent ? value / 100 : value;
            }
            return table.Count < 2 ? null : new XritCalibration(table, temperature);
        }

        /// <summary>The ten tables of an Elektro-L PRO file (its data field): channels 1-3 albedo, 4-10 brightness temperature; null when the file has none.</summary>
        public static XritCalibration[]? ElektroTables(ReadOnlySpan<byte> data)
        {
            const int start = 612;
            if (data.Length < start + 10 * 1024 * 4) return null;
            var tables = new XritCalibration[10];
            for (var c = 0; c < 10; c++)
            {
                var table = new SortedDictionary<int, double>();
                for (var i = 0; i < 1024; i++)
                    table[i] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(start + (c * 1024 + i) * 4)) / 1000.0;
                tables[c] = new XritCalibration(table, c >= 3);
            }
            return tables;
        }

        /// <summary>The value of a pixel of a picture whose largest count is <paramref name="pixelMax"/>; NaN where there is none.</summary>
        public double Value(int pixel, int pixelMax)
        {
            // count 0 is "no data" for temperatures, the largest count for albedo
            if (IsTemperature ? pixel <= 0 : pixel >= pixelMax) return double.NaN;
            double count = pixel;
            var last = _counts[^1];
            if (last > pixelMax)
            {   // the table has more bits than the picture that was sent
                var tableMax = last <= 1023 ? 1023 : last <= 4095 ? 4095 : 16383;
                count = pixel * (double)tableMax / pixelMax;
            }
            if (count < _counts[0] || count > last) return double.NaN;
            var at = Array.BinarySearch(_counts, (int)count);
            if (at < 0) at = ~at - 1;
            if (at >= _counts.Length - 1) return _values[^1];
            var f = (count - _counts[at]) / (_counts[at + 1] - _counts[at]);
            return _values[at] + f * (_values[at + 1] - _values[at]);
        }

        /// <summary>Writes <c>name_temperatura.png</c> or <c>name_albedo.png</c> from the raw counts.</summary>
        public void Save(string outDir, string name, IReadOnlyList<int> pixels, int width, int height, int pixelMax, List<string> written)
        {
            var n = width * height;
            if (IsTemperature)
            {
                var kelvin = new double[n];
                for (var i = 0; i < n; i++) { var t = Value(pixels[i], pixelMax); kelvin[i] = t is > 100 and < 400 ? t : double.NaN; }
                ProductOutput.Temperature(outDir, name, kelvin, width, height, written);
                return;
            }
            var grey = new byte[n]; var any = false;
            for (var i = 0; i < n; i++)
            {
                var a = Value(pixels[i], pixelMax);
                if (double.IsNaN(a) || a <= 0) continue;
                grey[i] = (byte)Math.Clamp(a * 255, 0, 255); any = true;
            }
            if (!any) return;
            var path = Path.Combine(outDir, name + "_albedo.png"); PngWriter.Save(path, grey, width, height, 1); written.Add(path);
        }
    }
}
