using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>
    /// MSG SEVIRI Level 1.5 "native" (.nat) files from the EUMETSAT archive. Header positions, the channel/line records (10-bit packed words), the calibration slope and offset
    /// and the HRV placement come from the NAT reader of SatDump; wavelengths are its SEVIRI table. Calibrated pictures: brightness temperature for the thermal channels
    /// (radiance in mW/m²/sr/cm⁻¹ at the channel wavenumber), stretched radiance for the solar ones.
    /// </summary>
    public static class SeviriNat
    {
        private static readonly double[] Wavelengths = { 0.635e-6, 0.81e-6, 1.64e-6, 3.92e-6, 6.25e-6, 7.35e-6, 8.7e-6, 9.66e-6, 10.8e-6, 12e-6, 13.4e-6, 0.75e-6 };

        private static string CStr(byte[] d, int off)
        {
            if (off < 0 || off >= d.Length) return "";
            var e = off; while (e < d.Length && d[e] != 0) e++;
            return Encoding.ASCII.GetString(d, off, e - off);
        }

        private static string Value(string line) { var i = line.IndexOf(':'); return i < 0 ? "" : line[(i + 1)..].Trim(); }
        private static int I32(byte[] d, int p) => (d[p] << 24) | (d[p + 1] << 16) | (d[p + 2] << 8) | d[p + 3];
        private static double R8(byte[] d, int p) { var t = new byte[8]; for (var i = 0; i < 8; i++) t[i] = d[p + 7 - i]; return BitConverter.ToDouble(t, 0); }

        public static bool Looks(string path)
        {
            try
            {
                if (!path.EndsWith(".nat", StringComparison.OrdinalIgnoreCase)) return false;
                var b = new byte[80]; using var f = File.OpenRead(path); if (f.Read(b, 0, 80) != 80) return false;
                return Encoding.ASCII.GetString(b).Contains("FormatName", StringComparison.Ordinal);
            }
            catch { return false; }
        }

        public static List<string> Process(string path, string outDir, Action<string>? log = null)
        {
            var written = new List<string>(); var buf = File.ReadAllBytes(path);
            if (buf.Length < 5200) { log?.Invoke("NAT: file troppo corto"); return written; }
            var mh = new string[48];
            int[] starts = { 0, 80, 160, 240, 320, 400 };
            for (var i = 0; i < 6; i++) mh[i] = CStr(buf, starts[i]);
            mh[6] = CStr(buf, 480) + CStr(buf, 526);
            mh[7] = CStr(buf, 542) + CStr(buf, 588);
            mh[8] = CStr(buf, 604) + CStr(buf, 650);
            mh[9] = CStr(buf, 666) + CStr(buf, 712);
            mh[10] = CStr(buf, 728) + CStr(buf, 774);
            for (var i = 11; i < 48; i++) mh[i] = CStr(buf, 2154 + (i - 11) * 80);
            int Int(int i) => int.TryParse(Value(mh[i]), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
            var visY = Int(44); var visX = Int(45); var hrvY = Int(46); var hrvX = Int(47);
            if (visX <= 0 || visY <= 0 || visX > 20000 || visY > 20000 || hrvX < 0 || hrvY < 0 || hrvX > 40000 || hrvY > 40000) { log?.Invoke("NAT: dimensioni non valide"); return written; }
            _ = double.TryParse(Value(mh[14]), NumberStyles.Float, CultureInfo.InvariantCulture, out var longitude);
            var sat = "MSG"; { var v = Value(mh[13]); if (v.StartsWith("MSG", StringComparison.Ordinal)) sat = v; }
            long Pos(int i) { var t = Value(mh[i]).Split(' ', StringSplitOptions.RemoveEmptyEntries); return t.Length >= 2 && long.TryParse(t[1], out var v) ? v : -1; }
            var headerPos = Pos(8); var dataPos = Pos(9); var trailerPos = Pos(10);
            var band = Value(mh[39]);
            if (headerPos < 0 || dataPos < 0 || trailerPos < 0 || band.Length < 12) { log?.Invoke("NAT: intestazione non valida"); return written; }
            var hoffset = 1 + 60134 + 700 + 326058 + 101 + 72;
            var hp = 38 + headerPos; if (hp + hoffset + 192 > buf.Length) { log?.Invoke("NAT: intestazione troncata"); return written; }
            var slope = new double[12]; var offs = new double[12];
            for (var i = 0; i < 12; i++) { slope[i] = R8(buf, (int)hp + hoffset + (i * 2) * 8); offs[i] = R8(buf, (int)hp + hoffset + (i * 2 + 1) * 8); }
            var tp = 38 + trailerPos; var to = 1 + 2 + 14 + 12 + 192 + 6 * 12 + 16;
            if (tp + to + 32 > buf.Length) { log?.Invoke("NAT: coda troncata"); return written; }
            var lowerEast = I32(buf, (int)tp + to + 8); var upperSouth = I32(buf, (int)tp + to + 16); var upperEast = I32(buf, (int)tp + to + 24);

            var imgs = new ushort[12][];
            for (var c = 0; c < 12; c++) if (band[c] == 'X') imgs[c] = new ushort[(long)(c == 11 ? hrvX : visX) * (c == 11 ? hrvY : visY)];
            var rep = new ushort[81920]; var pos = (int)dataPos; var lines = 0;
            for (var line = 0; line < visY; line++)
            {
                var ok = true;
                for (var c = 0; c < 12 && ok; c++)
                {
                    if (band[c] != 'X') continue;
                    for (var i = 0; i < (c == 11 ? 3 : 1); i++)
                    {
                        if (pos + 38 + 27 > buf.Length) { ok = false; break; }
                        var pktLen = (uint)I32(buf, pos + 18); var size = (long)pktLen - 15 - 27;
                        if (size <= 0 || size > 100000 || pos + 38 + 27 + size > buf.Length) { ok = false; break; }
                        MsgSeviri.Unpack10(buf, pos + 38 + 27, (int)Math.Min(rep.Length, size * 8 / 10), rep, 0);
                        if (c < 11)
                        {
                            var n = Math.Min(visX, (int)(size * 8 / 10)); for (var x = 0; x < n; x++) imgs[c][line * visX + x] = (ushort)(rep[x] << 6);
                        }
                        else
                        {
                            var n = Math.Min(hrvX, (int)(size * 8 / 10));
                            for (var x = 0; x < n; x++)
                            {
                                var xpos = x + (line * 3 + 4 > upperSouth ? upperEast : lowerEast);
                                if (xpos >= 0 && xpos < hrvX && (line * 3 + i) < hrvY) imgs[c][(line * 3 + i) * hrvX + xpos] = (ushort)(rep[x] << 6);
                            }
                        }
                        pos += 38 + 27 + (int)size;
                    }
                }
                if (!ok) break; lines++;
            }
            if (lines == 0) { log?.Invoke("NAT: nessuna riga di dati letta"); return written; }
            Directory.CreateDirectory(outDir);
            for (var c = 0; c < 12; c++)
            {
                if (imgs[c] == null) continue;
                var w = c == 11 ? hrvX : visX; var h = c == 11 ? hrvY : visY;
                Array.Reverse(imgs[c]);                                     // come SatDump: l'immagine esce ruotata di 180°
                if (c == 11 && visY == 1392)                                 // servizio a scansione rapida: la striscia HRV va spostata
                {
                    var src = imgs[c]; var dst = new ushort[src.Length];
                    for (var x = 0; x < hrvX; x++) { var o = x - lowerEast; if (o < 0 || o >= hrvX) continue; for (var y = 0; y < hrvY; y++) dst[y * hrvX + o] = src[y * hrvX + x]; }
                    imgs[c] = dst;
                }
                var name = $"seviri_ch{c + 1:00}";
                ProductOutput.RawAndPreview(outDir, name, imgs[c], w, h, written);
                var nu = ProductOutput.WavenumberOfMetres(Wavelengths[c]); var phys = new double[imgs[c].Length]; var thermal = c >= 3 && c < 11;
                for (var i = 0; i < phys.Length; i++)
                {
                    var v = imgs[c][i] >> 6; if (v == 0) { phys[i] = double.NaN; continue; }
                    var rad = offs[c] + v * slope[c]; phys[i] = thermal ? ProductOutput.BrightnessTemperature(rad, nu) : rad;
                }
                if (thermal) ProductOutput.Temperature(outDir, name, phys, w, h, written); else ProductOutput.Stretched(outDir, name, phys, w, h, written);
                // the full disk is on the fixed grid of Meteosat (CFAC = LFAC = 13642337, centre 1856); other areas are left without a position
                var disk = w == 3712 && h == 3712;
                var stamp = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(path), @"\d{14}");
                new GeoRef
                {
                    Width = w, Height = h,
                    Utc = stamp.Success && DateTime.TryParseExact(stamp.Value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var taken) ? taken : null,
                    Geos = disk ? new(longitude, 13642337, 13642337, 1856, 1856) : null,
                    // the 16-bit picture holds the count times 64
                    Radiance = thermal ? null : new(65535.0 / 64 * slope[c], offs[c]),
                }.Save(outDir, name);
            }
            File.WriteAllText(Path.Combine(outDir, "seviri_info.txt"), $"Satellite {sat}\nLongitudine {longitude.ToString("0.0", CultureInfo.InvariantCulture)}\nVIS/IR {visX} x {visY}\nHRV {hrvX} x {hrvY}\nRighe lette {lines}\n");
            log?.Invoke($"SEVIRI {sat}: {visX} x {visY}, {imgs.Count(i => i != null)} canali, {lines} righe");
            return written;
        }
    }
}
