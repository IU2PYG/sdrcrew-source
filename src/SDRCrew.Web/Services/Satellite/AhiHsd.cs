using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// Himawari-8/9 AHI "HSD" files (Himawari Standard Data, bzip2-compressed segments distributed by JMA and the public NOAA bucket): 12 header blocks and a
    /// 16-bit data block per segment, ten segments per channel for the full disk. Layout and calibration follow the HSD reader of SatDump
    /// (blocks 1, 2, 3, 5, 7 and 12: basic, data, projection, calibration, segment and data blocks); the radiance → brightness temperature / albedo step is the
    /// same as its "goes_nc_abi" calibrator. Compressed data blocks are not supported (neither does the reference).
    /// </summary>
    public static class AhiHsd
    {
        public sealed class Channel
        {
            public int Number;
            public string Satellite = "";
            public DateTime TimeUtc;
            public double Longitude;
            public int Cfac, Lfac;
            public float Coff, Loff;
            public double Altitude;
            public double Wavenumber;
            public double Scale, Offset, Kappa;
            public int BitDepth;
            public int Width, Height;
            public ushort[] Pixels = Array.Empty<ushort>();
            public int Segments;
            public readonly HashSet<int> SegmentsSeen = new();
        }

        private static ushort U16(byte[] d, int p) => (ushort)(d[p] | (d[p + 1] << 8));
        private static int I32(byte[] d, int p) => BitConverter.ToInt32(d, p);
        private static float F32(byte[] d, int p) => BitConverter.ToSingle(d, p);
        private static double F64(byte[] d, int p) => BitConverter.ToDouble(d, p);

        /// <summary>Files of the same observation (same satellite/date/time prefix) next to <paramref name="path"/>; just the file itself if its name does not follow the JMA pattern.</summary>
        public static List<string> Siblings(string path)
        {
            var name = Path.GetFileName(path); var dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
            var parts = name.Split('_');
            if (parts.Length < 6 || parts[0] != "HS") return new List<string> { path };
            var prefix = string.Join("_", parts.Take(4)) + "_";
            return Directory.GetFiles(dir).Where(f => { var n = Path.GetFileName(f); return n.StartsWith(prefix, StringComparison.Ordinal) && (n.EndsWith(".DAT", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".DAT.bz2", StringComparison.OrdinalIgnoreCase)); })
                .OrderBy(f => f, StringComparer.Ordinal).ToList();
        }

        /// <summary>True when the first bytes look like an HSD file (raw, or bzip2 with an .DAT name).</summary>
        public static bool Looks(string path)
        {
            try
            {
                var n = Path.GetFileName(path);
                if (!(n.EndsWith(".DAT", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".DAT.bz2", StringComparison.OrdinalIgnoreCase))) return false;
                return n.StartsWith("HS_H", StringComparison.Ordinal);
            }
            catch { return false; }
        }

        /// <summary>Adds one segment file to <paramref name="channels"/>; returns false (with a message) if it is not a usable HSD file.</summary>
        public static bool Ingest(byte[] file, Dictionary<int, Channel> channels, out string error)
        {
            error = "";
            byte[] d;
            if (file.Length > 3 && file[0] == 'B' && file[1] == 'Z' && file[2] == 'h')
            {
                try { d = Bzip2Reader.Decompress(file); } catch (Exception e) { error = "bzip2: " + e.Message; return false; }
            }
            else d = file;
            var off = new int[12];
            for (var i = 1; i < 12; i++)
            {
                if (off[i - 1] + 3 > d.Length) { error = "troncato"; return false; }
                off[i] = off[i - 1] + U16(d, off[i - 1] + 1);
                if (off[i] >= d.Length || (i < 11 && d[off[i]] != i + 1)) { error = "intestazione non valida"; return false; }
            }
            const int Basic = 0, DataInfo = 1, Proj = 2, Cal = 4, Seg = 6, Data = 11;
            if (d[off[DataInfo] + 9] != 0) { error = "blocco dati compresso"; return false; }
            var cols = U16(d, off[DataInfo] + 5); var linesPerSeg = U16(d, off[DataInfo] + 7);
            var bits = d[off[Cal] + 13];
            if (cols <= 0 || linesPerSeg <= 0 || bits < 8 || bits > 16) { error = "dati non validi"; return false; }
            var firstLine = U16(d, off[Seg] + 5); var nSeg = (int)d[off[Seg] + 3]; var seg = d[off[Seg] + 4];
            var ch = U16(d, off[Cal] + 3);
            if (ch < 1 || ch > 16 || nSeg < 1 || firstLine < 1 || firstLine - 1 + linesPerSeg > linesPerSeg * nSeg) { error = "canale o segmento fuori limite"; return false; }
            if (off[Data] + (long)cols * linesPerSeg * 2 > d.Length) { error = "blocco dati troncato"; return false; }
            if (!channels.TryGetValue(ch, out var c))
            {
                c = new Channel { Number = ch, Segments = nSeg, BitDepth = bits, Width = cols, Height = linesPerSeg * nSeg };
                var sat = new StringBuilder(); for (var i = 0; i < 16 && d[off[Basic] + 6 + i] != 0; i++) sat.Append((char)d[off[Basic] + 6 + i]); c.Satellite = sat.ToString();
                c.TimeUtc = DateTime.UnixEpoch.AddDays(F64(d, off[Basic] + 46) - 40587);
                c.Longitude = F64(d, off[Proj] + 3); c.Cfac = I32(d, off[Proj] + 11); c.Lfac = I32(d, off[Proj] + 15); c.Coff = F32(d, off[Proj] + 19); c.Loff = F32(d, off[Proj] + 23);
                c.Altitude = (F64(d, off[Proj] + 27) - F64(d, off[Proj] + 35)) * 1000;
                c.Wavenumber = 1e4 / F64(d, off[Cal] + 5); c.Scale = F64(d, off[Cal] + 19) / Math.Pow(2, 16 - bits); c.Offset = F64(d, off[Cal] + 27);
                c.Kappa = ch < 7 ? F64(d, off[Cal] + 35) : -999;
                c.Pixels = new ushort[(long)c.Width * c.Height];
                channels[ch] = c;
            }
            if (c.Width != cols || c.Height != linesPerSeg * nSeg) { error = "dimensioni diverse da un altro segmento dello stesso canale"; return false; }
            var start = (long)cols * (firstLine - 1); var shift = 16 - bits;
            for (long i = 0; i < (long)cols * linesPerSeg; i++)
            {
                var v = U16(d, off[Data] + (int)i * 2);
                c.Pixels[start + i] = v >= 65534 ? (ushort)0 : (ushort)(v << shift);
            }
            c.SegmentsSeen.Add(firstLine);
            return true;
        }

        private const double C1 = 1.1910427e-05, C2 = 1.4387752;

        /// <summary>Radiance of the channel as the reference calibrator gives it: albedo for the reflective channels (1-6), spectral radiance converted to W/m²/sr/cm⁻¹ for the others.</summary>
        public static double Radiance(Channel c, ushort count)
        {
            if (count == 0 || c.Offset == 0 || c.Scale == 0) return double.NaN;
            var rad = c.Offset + count * c.Scale;
            if (c.Kappa > 0) return rad * c.Kappa;
            var lambda = 1e7 / c.Wavenumber / 1e3;
            var t = 1.4387752e4 / (lambda * Math.Log(1.191042e8 / (Math.Pow(lambda, 5) * rad + 1)));
            return C1 * Math.Pow(c.Wavenumber, 3) / (Math.Exp(C2 * c.Wavenumber / t) - 1);
        }

        public static double BrightnessTemperature(double radiance, double nu) => radiance <= 0 ? double.NaN : C2 * nu / Math.Log(C1 * nu * nu * nu / radiance + 1);

        public static List<string> Process(string path, string outDir, Action<string>? log = null)
        {
            var channels = new Dictionary<int, Channel>(); var files = Siblings(path); var ok = 0;
            foreach (var f in files)
            {
                try { if (Ingest(File.ReadAllBytes(f), channels, out var err)) ok++; else log?.Invoke($"HSD {Path.GetFileName(f)}: {err}"); }
                catch (Exception e) { log?.Invoke($"HSD {Path.GetFileName(f)}: {e.Message}"); }
            }
            var written = new List<string>();
            if (channels.Count == 0) return written;
            Directory.CreateDirectory(outDir);
            var info = new List<object>();
            foreach (var c in channels.Values.OrderBy(x => x.Number))
            {
                var n = c.Number.ToString("00", CultureInfo.InvariantCulture);
                var p16 = Path.Combine(outDir, $"ahi_ch{n}_16bit.png"); PngWriter.Save16(p16, c.Pixels, c.Width, c.Height, 1); written.Add(p16);
                var cal = new byte[c.Pixels.Length]; double lo = double.MaxValue, hi = double.MinValue; var reflective = c.Kappa > 0;
                var vals = new double[c.Pixels.Length];
                for (var i = 0; i < vals.Length; i++)
                {
                    var r = Radiance(c, c.Pixels[i]); if (double.IsNaN(r)) { vals[i] = double.NaN; continue; }
                    vals[i] = reflective ? r : BrightnessTemperature(r, c.Wavenumber);
                    if (!double.IsNaN(vals[i])) { if (vals[i] < lo) lo = vals[i]; if (vals[i] > hi) hi = vals[i]; }
                }
                if (hi > lo)
                {
                    // riflettanza: da 0 a 1; infrarosso: da 330 K (nero) a 180 K (bianco), come nelle immagini meteorologiche abituali
                    for (var i = 0; i < vals.Length; i++)
                        cal[i] = double.IsNaN(vals[i]) ? (byte)0 : reflective ? (byte)Math.Clamp(Math.Sqrt(Math.Clamp(vals[i], 0, 1)) * 255, 0, 255) : (byte)Math.Clamp((330 - vals[i]) / 150 * 255, 0, 255);
                    var pc = Path.Combine(outDir, $"ahi_ch{n}_calibrato.png"); PngWriter.Save(pc, cal, c.Width, c.Height, 1); written.Add(pc);
                }
                new GeoRef { Width = c.Width, Height = c.Height, Utc = c.TimeUtc, Geos = new(c.Longitude, c.Cfac, c.Lfac, c.Coff, c.Loff) }.Save(outDir, $"ahi_ch{n}");
                info.Add(new { canale = c.Number, satellite = c.Satellite, tempo_utc = c.TimeUtc.ToString("o", CultureInfo.InvariantCulture), larghezza = c.Width, altezza = c.Height, segmenti_presenti = c.SegmentsSeen.Count, segmenti_totali = c.Segments, numero_d_onda = c.Wavenumber, riflettente = reflective, longitudine = c.Longitude, cfac = c.Cfac, lfac = c.Lfac, coff = c.Coff, loff = c.Loff, altitudine_m = c.Altitude, minimo = double.IsFinite(lo) ? lo : (double?)null, massimo = double.IsFinite(hi) ? hi : (double?)null });
                log?.Invoke($"Himawari AHI canale {c.Number}: {c.Width} x {c.Height}, segmenti {c.SegmentsSeen.Count}/{c.Segments}" + (hi > lo ? (reflective ? $", albedo {lo:0.00}-{hi:0.00}" : $", {lo - 273.15:0} / {hi - 273.15:0} °C") : ""));
            }
            File.WriteAllText(Path.Combine(outDir, "ahi_info.json"), JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true }));
            return written;
        }
    }
}
