using System;
using System.IO;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SDRCrew.Desktop.Views.Satellite
{
    /// <summary>One recording in the gallery: a thumbnail of its best picture and whether that picture is blank.</summary>
    public sealed class SatGalleryItem
    {
        public SatGalleryItem(SatRecordingItem item, ImageSource? thumb, bool blank) { Item = item; Thumb = thumb; IsBlank = blank; }
        public SatRecordingItem Item { get; }
        public ImageSource? Thumb { get; }
        public bool HasThumb => Thumb != null;
        public bool NoThumb => Thumb == null;
        public bool IsBlank { get; }
        public string Title => Item.Title;
        public string Subtitle => Item.Subtitle + (IsBlank ? " · " + SDRCrew.Web.Loc.T("vuoto", "blank") : "");
    }

    /// <summary>Looks at a decoded picture to tell a pass that gave nothing (black or flat) from one that gave an image.</summary>
    public static class SatImageCheck
    {
        /// <summary>The picture that represents a recording: the best-scored one, or null when it has only text files.</summary>
        public static string? BestImage(SatRecordingItem item) =>
            item.Recording.Images.Select(p => new SatImageItem(p)).OrderByDescending(i => i.Score).Select(i => i.Path).FirstOrDefault();

        /// <summary>A small frozen thumbnail (<paramref name="width"/> px wide) and whether the picture is blank. Safe on a worker thread.</summary>
        public static (BitmapSource? Thumb, bool Blank) Load(string path, int width)
        {
            try
            {
                var b = new BitmapImage();
                b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.DecodePixelWidth = width; b.UriSource = new Uri(path); b.EndInit(); b.Freeze();
                return (b, IsBlank(b));
            }
            catch { return (null, false); }
        }

        /// <summary>Blank = almost every pixel is black, or the whole picture is a flat tone (nothing but noise floor).</summary>
        public static bool IsBlank(BitmapSource src)
        {
            try
            {
                var bmp = new FormatConvertedBitmap(src, PixelFormats.Gray8, null, 0);
                int w = bmp.PixelWidth, h = bmp.PixelHeight;
                if (w < 4 || h < 4) return false;
                var px = new byte[w * h];
                bmp.CopyPixels(px, w, 0);
                double sum = 0, sum2 = 0; var lit = 0;
                foreach (var v in px) { sum += v; sum2 += (double)v * v; if (v > 24) lit++; }
                var mean = sum / px.Length; var sd = Math.Sqrt(Math.Max(0, sum2 / px.Length - mean * mean));
                return lit < px.Length * 0.03 || sd < 4;
            }
            catch { return false; }
        }

        /// <summary>True when a recording has produced nothing worth keeping (no pictures and no files, or only blank pictures).</summary>
        public static bool IsEmpty(SatRecordingItem item)
        {
            var r = item.Recording;
            if (r.Images.Count == 0) return r.Files.Count == 0;
            foreach (var p in r.Images)
                if (File.Exists(p) && !Load(p, 160).Blank) return false;
            return r.Files.Count == 0;
        }
    }
}
