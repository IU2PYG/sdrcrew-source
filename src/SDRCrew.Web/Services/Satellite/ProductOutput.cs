using System;
using System.IO;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>Common picture writing for the readers of ready-made products (HSD, NAT, NetCDF, HDF): 16-bit raw, stretched 8-bit and calibrated 8-bit pictures.</summary>
    internal static class ProductOutput
    {
        public const double C1 = 1.1910427e-05, C2 = 1.4387752;

        /// <summary>Brightness temperature (K) from radiance in mW/m²/sr/cm⁻¹ at wavenumber <paramref name="nu"/> (cm⁻¹).</summary>
        public static double BrightnessTemperature(double radiance, double nu) => radiance <= 0 ? double.NaN : C2 * nu / Math.Log(C1 * nu * nu * nu / radiance + 1);

        /// <summary>Wavenumber (cm⁻¹) of a wavelength in metres.</summary>
        public static double WavenumberOfMetres(double metres) => 1e-2 / metres;

        /// <summary>Writes <c>name_16bit.png</c> (raw values, zero = no data) and <c>name.png</c> (1st-99th percentile stretch of the non-zero values).</summary>
        public static void RawAndPreview(string dir, string name, ushort[] px, int w, int h, System.Collections.Generic.List<string> written)
        {
            var p16 = Path.Combine(dir, name + "_16bit.png"); PngWriter.Save16(p16, px, w, h, 1); written.Add(p16);
            var step = Math.Max(1, px.Length / 400000); var sample = new System.Collections.Generic.List<ushort>();
            for (var i = 0; i < px.Length; i += step) if (px[i] != 0) sample.Add(px[i]);
            if (sample.Count < 16) return;
            sample.Sort(); double lo = sample[(int)(sample.Count * 0.01)], hi = sample[Math.Min(sample.Count - 1, (int)(sample.Count * 0.99))]; if (hi - lo < 16) hi = lo + 16;
            var b = new byte[px.Length];
            for (var i = 0; i < b.Length; i++) b[i] = px[i] == 0 ? (byte)0 : (byte)Math.Clamp((px[i] - lo) * 255 / (hi - lo), 0, 255);
            var p8 = Path.Combine(dir, name + ".png"); PngWriter.Save(p8, b, w, h, 1); written.Add(p8);
        }

        /// <summary>Brightness temperature (K) as grey: 330 K black … 180 K white (cold cloud tops bright), NaN = 0.</summary>
        public static void Temperature(string dir, string name, double[] kelvin, int w, int h, System.Collections.Generic.List<string> written)
        {
            var b = new byte[kelvin.Length]; var any = false;
            for (var i = 0; i < b.Length; i++) { var t = kelvin[i]; if (double.IsNaN(t)) continue; b[i] = (byte)Math.Clamp((330 - t) / 150 * 255, 0, 255); any = true; }
            if (!any) return;
            var p = Path.Combine(dir, name + "_temperatura.png"); PngWriter.Save(p, b, w, h, 1); written.Add(p);
        }

        /// <summary>Any physical quantity stretched between its 1st and 99th percentile (reflective radiance, albedo…), NaN = 0.</summary>
        public static void Stretched(string dir, string name, double[] v, int w, int h, System.Collections.Generic.List<string> written, string suffix = "_calibrato")
        {
            var step = Math.Max(1, v.Length / 400000); var sample = new System.Collections.Generic.List<double>();
            for (var i = 0; i < v.Length; i += step) if (!double.IsNaN(v[i])) sample.Add(v[i]);
            if (sample.Count < 16) return;
            sample.Sort(); var lo = sample[(int)(sample.Count * 0.01)]; var hi = sample[Math.Min(sample.Count - 1, (int)(sample.Count * 0.99))]; if (hi <= lo) return;
            var b = new byte[v.Length];
            for (var i = 0; i < b.Length; i++) b[i] = double.IsNaN(v[i]) ? (byte)0 : (byte)Math.Clamp((v[i] - lo) * 255 / (hi - lo), 0, 255);
            var p = Path.Combine(dir, name + suffix + ".png"); PngWriter.Save(p, b, w, h, 1); written.Add(p);
        }

        /// <summary>Turns the picture upside down and left-right (a rotation by 180°).</summary>
        public static void Rotate180<T>(T[] a) => Array.Reverse(a);
    }
}
