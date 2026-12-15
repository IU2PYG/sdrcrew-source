using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Services;

namespace SDRCrew.Desktop.Views.Spectrum
{
    // The "enhance / complete with AI" tools under the SSTV picture selected in the gallery. The received file is never touched:
    // the result is a new file ending in _IA, shown in the gallery and labelled as retouched.
    public sealed class SstvRetouch : ObservableObject
    {
        public const string Suffix = "_IA";

        private readonly Func<SstvGalleryItem?> _selected;
        private readonly Action<SstvGalleryItem> _added;
        private byte[] _rgb = Array.Empty<byte>();
        private int _w, _h;
        private bool[] _rows = Array.Empty<bool>();
        private string? _source;
        private bool _marking, _busy;
        private string _status = "";
        private WriteableBitmap? _preview;

        public SstvRetouch(Func<SstvGalleryItem?> selected, Action<SstvGalleryItem> added)
        {
            _selected = selected;
            _added = added;
            EnhanceCommand = new RelayCommand(() => _ = EnhanceAsync(), () => !_busy);
            MarkCommand = new RelayCommand(StartMarking, () => !_busy);
            ApplyCommand = new RelayCommand(() => _ = CompleteAsync(), () => !_busy);
            CancelCommand = new RelayCommand(Reset, () => !_busy);
        }

        public ICommand EnhanceCommand { get; }
        public ICommand MarkCommand { get; }
        public ICommand ApplyCommand { get; }
        public ICommand CancelCommand { get; }

        public string EnhanceText => Loc.T("Migliora con IA", "Enhance with AI");
        public string CompleteText => Loc.T("Completa con IA…", "Complete with AI…");
        public string ApplyText => Loc.T("Rifai le righe segnate", "Repaint marked rows");
        public string CancelText => Loc.T("Annulla", "Cancel");
        public string Warning => Loc.T("L'IA inventa i dettagli: non fidarti di nominativi e rapporti ritoccati. L'originale resta.",
            "AI invents detail: do not trust retouched callsigns or reports. The original is kept.");

        public bool Marking { get => _marking; private set { if (Set(ref _marking, value)) OnPropertyChanged(nameof(NotMarking)); } }
        public bool NotMarking => !_marking;
        public string Status { get => _status; private set => Set(ref _status, value); }
        public WriteableBitmap? Preview { get => _preview; private set => Set(ref _preview, value); }

        /// <summary>Called when another picture (or the live one) is shown.</summary>
        public void Reset()
        {
            Marking = false;
            Preview = null;
            _source = null;
            Status = "";
        }

        private void StartMarking()
        {
            if (!LoadSelected()) return;
            _rows = new bool[_h];
            Preview = new WriteableBitmap(_w, _h, 96, 96, PixelFormats.Rgb24, null);
            Paint();
            Marking = true;
            Status = Loc.T("Trascina il mouse sulle righe rovinate (tasto destro: togli il segno).",
                "Drag the mouse over the damaged rows (right button: unmark).");
        }

        /// <summary>Marks (or unmarks) the rows between two heights of the picture, both given as 0..1.</summary>
        public void Mark(double from, double to, bool on)
        {
            if (!Marking || _rows.Length == 0) return;
            var a = Math.Clamp((int)(Math.Min(from, to) * _h), 0, _h - 1);
            var b = Math.Clamp((int)(Math.Max(from, to) * _h), 0, _h - 1);
            for (var y = a; y <= b; y++) _rows[y] = on;
            Paint();
        }

        private void Paint()
        {
            var view = (byte[])_rgb.Clone();
            for (var y = 0; y < _h; y++)
            {
                if (!_rows[y]) continue;
                for (var i = y * _w * 3; i < (y + 1) * _w * 3; i += 3)
                {
                    view[i] = (byte)((view[i] + 255) / 2);
                    view[i + 1] /= 2;
                    view[i + 2] /= 2;
                }
            }
            _preview?.WritePixels(new Int32Rect(0, 0, _w, _h), view, _w * 3, 0);
        }

        // A hand-drawn mark is rarely exact: a damaged row left just outside it makes the model carry the noise inwards, so the mark
        // grows by two rows on each side and reaches the picture's edge when it stops a few rows short of it.
        private static bool[] Widen(bool[] marked)
        {
            const int Grow = 2, Edge = 6;
            var h = marked.Length;
            var wide = new bool[h];
            for (var y = 0; y < h; y++)
                if (marked[y])
                    for (var k = Math.Max(0, y - Grow); k <= Math.Min(h - 1, y + Grow); k++) wide[k] = true;
            var first = Array.IndexOf(wide, true);
            var last = Array.LastIndexOf(wide, true);
            if (first >= 0 && first <= Edge) Array.Fill(wide, true, 0, first);
            if (last >= 0 && last >= h - 1 - Edge) Array.Fill(wide, true, last, h - last);
            return wide;
        }

        private bool LoadSelected()
        {
            var item = _selected();
            if (item == null) return false;
            try
            {
                var frame = BitmapFrame.Create(new Uri(item.FilePath), BitmapCreateOptions.IgnoreImageCache, BitmapCacheOption.OnLoad);
                var rgb = new FormatConvertedBitmap(frame, PixelFormats.Rgb24, null, 0);
                _w = rgb.PixelWidth;
                _h = rgb.PixelHeight;
                _rgb = new byte[_w * _h * 3];
                rgb.CopyPixels(_rgb, _w * 3, 0);
                _source = item.FilePath;
                return true;
            }
            catch (Exception ex) { Status = ex.Message; return false; }
        }

        private async Task EnhanceAsync()
        {
            if (!LoadSelected()) return;
            var rgb = _rgb; int w = _w, h = _h; var source = _source!;
            await RunAsync(SstvAiRetouch.Enhancer, source, () => SstvAiRetouch.Enhance(rgb, w, h));
        }

        private async Task CompleteAsync()
        {
            if (!Marking || _source == null) return;
            if (Array.IndexOf(_rows, true) < 0) { Status = Loc.T("Prima segna le righe da rifare.", "Mark the rows to repaint first."); return; }
            var rgb = _rgb; int w = _w, h = _h; var rows = Widen(_rows); var source = _source;
            await RunAsync(SstvAiRetouch.Completer, source, () => (SstvAiRetouch.Complete(rgb, w, h, rows), w, h));
        }

        private async Task RunAsync(SstvAiRetouch.Model model, string source, Func<(byte[] Rgb, int Width, int Height)> work)
        {
            _busy = true;
            CommandManager.InvalidateRequerySuggested();
            try
            {
                if (!SstvAiRetouch.IsInstalled(model))
                {
                    var mb = Math.Max(1, (int)Math.Round(model.Bytes / 1e6));
                    var ok = MessageBox.Show(
                        Loc.T($"Serve scaricare il modello {model.File} ({mb} MB) da huggingface.co. Si scarica una volta sola. Procedo?",
                              $"The model {model.File} ({mb} MB) must be downloaded from huggingface.co. It is downloaded only once. Continue?"),
                        "SDRCrew", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (ok != MessageBoxResult.Yes) return;
                    var progress = new Progress<double>(p => Status = Loc.T($"Scarico il modello… {p * 100:F0}%", $"Downloading the model… {p * 100:F0}%"));
                    await Task.Run(() => SstvAiRetouch.DownloadAsync(model, progress));
                }
                Status = Loc.T("L'IA sta lavorando…", "AI at work…");
                var (rgb, w, h) = await Task.Run(work);

                // retouching a retouched copy again does not pile up suffixes
                var stem = Path.GetFileNameWithoutExtension(source);
                var cut = stem.IndexOf(Suffix, StringComparison.Ordinal);
                if (cut >= 0) stem = stem[..cut];
                var path = Path.Combine(Path.GetDirectoryName(source)!, stem + Suffix + ".png");
                for (var n = 2; File.Exists(path); n++)
                    path = Path.Combine(Path.GetDirectoryName(source)!, stem + Suffix + n + ".png");
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(BitmapSource.Create(w, h, 96, 96, PixelFormats.Rgb24, null, rgb, w * 3)));
                using (var f = File.Create(path)) png.Save(f);

                var from = _selected();
                if (from != null)
                {
                    var info = from.Info with { FilePath = path, Width = w, Height = h };
                    _added(new SstvGalleryItem(info));   // selects the new picture, which resets this panel
                }
                Status = Loc.T("Salvata una copia ritoccata: ", "Retouched copy saved: ") + Path.GetFileName(path);
            }
            catch (Exception ex)
            {
                Status = Loc.T("Ritocco non riuscito: ", "Retouch failed: ") + ex.Message;
            }
            finally
            {
                _busy = false;
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }
}
