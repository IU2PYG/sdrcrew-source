using System;
using System.Windows.Media.Imaging;
using SDRCrew.Web.Models;

namespace SDRCrew.Desktop.Views.Spectrum
{
    // Wraps a saved SSTV reception for the gallery strip: the WPF-side thumbnail loading (BitmapImage,
    // not available to SDRCrew.Web) lives here rather than on SstvImageInfo itself.
    public class SstvGalleryItem
    {
        public SstvImageInfo Info { get; }
        public string FilePath => Info.FilePath;
        public DateTime ReceivedUtc => Info.ReceivedUtc;
        public string Label => $"{SstvModeInfo.Label(Info.Mode)} · {Info.ReceivedUtc.ToLocalTime():HH:mm:ss}" + (Info.Partial ? " (incompleta)" : "")
            + (System.IO.Path.GetFileNameWithoutExtension(FilePath).Contains(SstvRetouch.Suffix, StringComparison.Ordinal) ? SDRCrew.Web.Loc.T(" · ritoccata IA", " · AI retouched") : "");

        private BitmapImage? _thumbnail;
        public BitmapImage? Thumbnail => _thumbnail ??= LoadThumbnail();

        public SstvGalleryItem(SstvImageInfo info) => Info = info;

        private BitmapImage? LoadThumbnail()
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 120;
                bmp.UriSource = new Uri(FilePath);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch { return null; }
        }
    }
}
