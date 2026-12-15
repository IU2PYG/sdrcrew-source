using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SDRCrew.Web.Services.Satellite
{
    /// <summary>Native Meteor-M LRPT receiver: from a recorded cu8 baseband file to pictures, with no outside program.</summary>
    public static class LrptNative
    {
        public sealed record Result(List<string> Images, int FramesGood, int FramesBad, int Segments, int Locks);

        /// <summary>Decodes an 8-bit unsigned I/Q file. <paramref name="symbolRate"/> is 72000 (LRPT 72k) or 80000.</summary>
        public static Result DecodeCu8(string file, int sampleRate, double symbolRate, string outFolder, Action<string>? progress = null, Action<string>? log = null, Func<int, (string L1, string L2)?>? tleByNorad = null)
        {
            var demod = new LrptDemod(sampleRate, symbolRate); var sync = new LrptFrameSync { Log = log }; var img = new LrptImage();
            sync.OnFrame = f => img.PushFrame(f);
            var rails = new List<float>(); var chunk = sampleRate; var bytes = new byte[chunk * 2]; var fl = new float[chunk * 2];
            using var fs = File.OpenRead(file); var total = fs.Length / 2.0 / sampleRate; var t = 0;
            while (true)
            {
                var n = fs.Read(bytes, 0, bytes.Length); if (n < 2) break;
                for (var i = 0; i < n; i++) fl[i] = (bytes[i] - 127.5f) / 127.5f;
                demod.Push(fl.AsSpan(0, n & ~1), rails); sync.Push(rails); t++;
                if (t % 5 == 0) progress?.Invoke($"{t}/{total:0} s, {sync.FramesGood} frame");
            }
            var files = new List<string>();
            if (sync.FramesGood >= 10)
            {
                Directory.CreateDirectory(outFolder);
                var rgb = Composite(img, outFolder); if (rgb != null) files.Add(rgb);
                files.AddRange(img.Save(outFolder, "meteor"));
                AddMaps(file, img, outFolder, tleByNorad, log, files);
            }
            return new Result(files, sync.FramesGood, sync.FramesBad, img.Segments, sync.Resyncs);
        }

        private static void AddMaps(string file, LrptImage img, string outFolder, Func<int, (string L1, string L2)?>? tleByNorad, Action<string>? log, List<string> files)
        {
            if (tleByNorad == null) return;
            try { files.AddRange(MeteorMsuMap.MapsForLrpt(file, img, outFolder, tleByNorad, log)); } catch (Exception e) { log?.Invoke("MSU-MR: mappa non riuscita: " + e.Message); }
        }

        /// <summary>The picture frames of a file of LRPT frames (sync marker plus 892 data bytes and 128 check bytes, already descrambled and corrected).</summary>
        private static IEnumerable<byte[]> CaduFrames(string path)
        {
            using var f = File.OpenRead(path); var frame = new byte[1024];
            while (f.ReadAtLeast(frame, frame.Length, throwOnEndOfStream: false) == frame.Length)
                if (frame[0] == 0x1A && frame[1] == 0xCF && frame[2] == 0xFC && frame[3] == 0x1D) yield return frame.AsSpan(4, 892).ToArray();          // without the 128 Reed-Solomon check bytes
        }

        public static bool LooksLikeLrptCadu(string path)
        {
            var img = new LrptImage(); foreach (var f in CaduFrames(path).Take(2000)) img.PushFrame(f);
            return img.Segments >= 20;
        }

        public static List<string> DecodeCaduFile(string path, string outFolder, Action<string>? log = null, Func<int, (string L1, string L2)?>? tleByNorad = null)
        {
            var img = new LrptImage(); foreach (var f in CaduFrames(path)) img.PushFrame(f);
            var files = new List<string>(); if (img.Segments == 0) return files;
            Directory.CreateDirectory(outFolder);
            var rgb = Composite(img, outFolder); if (rgb != null) files.Add(rgb);
            files.AddRange(img.Save(outFolder, "meteor"));
            AddMaps(path, img, outFolder, tleByNorad, log, files);
            return files;
        }

        /// <summary>False-colour picture "221" (red and green from the near infrared channel, blue from the visible one) when both exist.</summary>
        private static string? Composite(LrptImage img, string folder)
        {
            var vis = img.Channel(64); var nir = img.Channel(65); if (vis == null || nir == null) return null;
            var h = Math.Min(vis.Value.height, nir.Value.height); var o = new byte[LrptImage.Width * h * 3];
            for (var i = 0; i < LrptImage.Width * h; i++) { o[i * 3] = nir.Value.pixels[i]; o[i * 3 + 1] = nir.Value.pixels[i]; o[i * 3 + 2] = vis.Value.pixels[i]; }
            var path = Path.Combine(folder, "meteor_rgb221.png"); PngWriter.Save(path, o, LrptImage.Width, h, 3); return path;
        }
    }
}
