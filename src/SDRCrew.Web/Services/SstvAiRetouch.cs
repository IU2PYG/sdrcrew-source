using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SDRCrew.Web.Services.Neural;

namespace SDRCrew.Web.Services
{
    /// <summary>
    /// Optional AI retouch of an already saved SSTV picture (RGB24, row-major), asked for by the user one picture at a time:
    /// "enhance" (Real-ESRGAN general x4v3, removes grain and enlarges) and "complete" (LaMa, repaints the rows the user marked).
    /// What it paints is INVENTED from the surroundings, so callers always keep the received picture and save the result beside it.
    /// The two models are not shipped with the program: they are downloaded on the user's yes, from a fixed revision, and their
    /// SHA-256 checked.
    /// </summary>
    public static class SstvAiRetouch
    {
        public sealed record Model(string File, string Url, string Sha256, long Bytes);

        public static readonly Model Enhancer = new("realesr-general-x4v3.onnx",
            "https://huggingface.co/jonathanst29/tinier-upscale-models/resolve/899dc1e4b22bbf1955c2f1739c085edc080cb366/realesr-general-x4v3.onnx",
            "924ebad6532777303582d4ce7811849b88869231a3ae7093e0f21200249df8d5", 4866396);

        public static readonly Model Completer = new("lama_fp32.onnx",
            "https://huggingface.co/Carve/LaMa-ONNX/resolve/c3c0c9e468934d62e79c329e35d82dd09ff8c444/lama_fp32.onnx",
            "1faef5301d78db7dda502fe59966957ec4b79dd64e16f03ed96913c7a4eb68d6", 208044816);

        public static string Folder => Path.Combine(ModelHub.Folder, "sstv-ai");
        public static string PathOf(Model m) => Path.Combine(Folder, m.File);
        public static bool IsInstalled(Model m) { var f = new FileInfo(PathOf(m)); return f.Exists && f.Length == m.Bytes; }

        /// <summary>Downloads to a .part file, checks the SHA-256 and only then puts it in place. <paramref name="progress"/> is 0..1.</summary>
        public static async Task DownloadAsync(Model m, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            Directory.CreateDirectory(Folder);
            var part = PathOf(m) + ".part";
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew");
                using var resp = await http.GetAsync(m.Url, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using (var src = await resp.Content.ReadAsStreamAsync(ct))
                using (var dst = File.Create(part))
                {
                    var buf = new byte[1 << 16];
                    long done = 0;
                    int n;
                    while ((n = await src.ReadAsync(buf, ct)) > 0)
                    {
                        await dst.WriteAsync(buf.AsMemory(0, n), ct);
                        hash.AppendData(buf, 0, n);
                        done += n;
                        progress?.Report(Math.Min(1.0, done / (double)m.Bytes));
                    }
                }
                if (!string.Equals(Convert.ToHexString(hash.GetHashAndReset()), m.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(Loc.T($"Lo SHA-256 di {m.File} non corrisponde: file scartato.", $"The SHA-256 of {m.File} does not match: file discarded."));
                File.Move(part, PathOf(m), true);
            }
            finally { try { if (File.Exists(part)) File.Delete(part); } catch { } }
        }

        /// <summary>Real-ESRGAN: the result is twice as wide and high as the input (a picture already enlarged keeps its size).</summary>
        public static (byte[] Rgb, int Width, int Height) Enhance(byte[] rgb, int w, int h)
        {
            Check(rgb, w, h);
            using var session = new InferenceSession(PathOf(Enhancer));
            using var res = session.Run(new[] { NamedOnnxValue.CreateFromTensor(session.InputMetadata.Keys.First(), Planar(rgb, w, h)) });
            var t = res.First().AsTensor<float>();
            int bw = t.Dimensions[3], bh = t.Dimensions[2];
            var big = new byte[bw * bh * 3];
            for (var y = 0; y < bh; y++)
                for (var x = 0; x < bw; x++)
                    for (var c = 0; c < 3; c++) big[(y * bw + x) * 3 + c] = ToByte(t[0, c, y, x] * 255f);
            var scale = w <= 640 ? 2 : 1;
            return (Resize(big, bw, bh, w * scale, h * scale), w * scale, h * scale);
        }

        /// <summary>LaMa: repaints the rows marked true; every other row stays exactly as received.</summary>
        public static byte[] Complete(byte[] rgb, int w, int h, bool[] rows)
        {
            Check(rgb, w, h);
            if (rows.Length != h) throw new ArgumentException("one flag per row", nameof(rows));
            if (!rows.Any(r => r)) return (byte[])rgb.Clone();
            const int S = 512;   // the model's fixed size
            var mask = new DenseTensor<float>(new[] { 1, 1, S, S });
            for (var y = 0; y < S; y++)
            {
                // a model row is a hole if any picture row it was blended from is one, so no bad pixel leaks in
                var sy = (y + 0.5) * h / S - 0.5;
                var y0 = Math.Clamp((int)Math.Floor(sy), 0, h - 1);
                if (rows[y0] || rows[Math.Min(y0 + 1, h - 1)]) for (var x = 0; x < S; x++) mask[0, 0, y, x] = 1;
            }
            using var session = new InferenceSession(PathOf(Completer));
            using var res = session.Run(new[]
            {
                NamedOnnxValue.CreateFromTensor("image", Planar(Resize(rgb, w, h, S, S), S, S)),
                NamedOnnxValue.CreateFromTensor("mask", mask),
            });
            var t = res.First().AsTensor<float>();   // 0..255
            var square = new byte[S * S * 3];
            for (var y = 0; y < S; y++)
                for (var x = 0; x < S; x++)
                    for (var c = 0; c < 3; c++) square[(y * S + x) * 3 + c] = ToByte(t[0, c, y, x]);
            var back = Resize(square, S, S, w, h);
            var result = (byte[])rgb.Clone();
            for (var y = 0; y < h; y++)
                if (rows[y]) Array.Copy(back, y * w * 3, result, y * w * 3, w * 3);
            return result;
        }

        private static void Check(byte[] rgb, int w, int h)
        {
            if (w < 8 || h < 8 || w > 1280 || h > 1024 || rgb.Length < w * h * 3) throw new ArgumentException("not an SSTV picture");
        }

        private static byte ToByte(float v) => (byte)(v <= 0 ? 0 : v >= 255 ? 255 : v + 0.5f);

        private static DenseTensor<float> Planar(byte[] rgb, int w, int h)
        {
            var t = new DenseTensor<float>(new[] { 1, 3, h, w });
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                    for (var c = 0; c < 3; c++) t[0, c, y, x] = rgb[(y * w + x) * 3 + c] / 255f;
            return t;
        }

        /// <summary>Bilinear resize of an RGB24 buffer.</summary>
        public static byte[] Resize(byte[] src, int sw, int sh, int w, int h)
        {
            var dst = new byte[w * h * 3];
            for (var y = 0; y < h; y++)
            {
                var sy = Math.Clamp((y + 0.5) * sh / h - 0.5, 0, sh - 1);
                var y0 = (int)sy; var y1 = Math.Min(y0 + 1, sh - 1); var fy = (float)(sy - y0);
                for (var x = 0; x < w; x++)
                {
                    var sx = Math.Clamp((x + 0.5) * sw / w - 0.5, 0, sw - 1);
                    var x0 = (int)sx; var x1 = Math.Min(x0 + 1, sw - 1); var fx = (float)(sx - x0);
                    for (var c = 0; c < 3; c++)
                    {
                        var a = src[(y0 * sw + x0) * 3 + c] * (1 - fx) + src[(y0 * sw + x1) * 3 + c] * fx;
                        var b = src[(y1 * sw + x0) * 3 + c] * (1 - fx) + src[(y1 * sw + x1) * 3 + c] * fx;
                        dst[(y * w + x) * 3 + c] = ToByte(a * (1 - fy) + b * fy);
                    }
                }
            }
            return dst;
        }
    }
}
