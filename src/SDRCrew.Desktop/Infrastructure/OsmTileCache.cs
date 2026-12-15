using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;

namespace SDRCrew.Desktop.Infrastructure
{
    // Slippy-map tiles (the basemap chosen in MapStyle: OpenStreetMap by default), cached in memory (LRU) and on disk under
    // %LocalAppData%\SDRCrew\tiles. Follows the OSM tile usage policy: an identifying User-Agent, a small
    // number of parallel requests, tiles kept on disk and re-used (refetched only after 30 days), and no
    // hammering of tiles that failed. Any map drawn from these tiles must show "© OpenStreetMap contributors".
    public sealed class OsmTileCache
    {
        public static OsmTileCache Instance { get; } = new();

        private const int MemoryCapacity = 400;
        private static readonly TimeSpan MaxDiskAge = TimeSpan.FromDays(30);
        private static readonly TimeSpan FailureBackoff = TimeSpan.FromSeconds(60);

        private static readonly HttpClient Http = CreateClient();
        private static readonly string DiskRoot = Path.Combine(
            SDRCrew.Web.Services.PlatformPaths.LocalAppData, "SDRCrew", "tiles");

        private readonly object _lock = new();
        private readonly Dictionary<long, LinkedListNode<(long Key, BitmapSource Image)>> _memory = new();
        private readonly LinkedList<(long Key, BitmapSource Image)> _lru = new();
        private readonly HashSet<long> _inFlight = new();
        private readonly Dictionary<long, DateTime> _failedUntil = new();
        private readonly SemaphoreSlim _parallel = new(4);
        private bool _notifyPending;

        // Raised on the UI thread (coalesced) when at least one new tile became available.
        public event Action? TilesArrived;

        public OsmTileCache() { MapStyle.Changed += NotifyArrived; }   // a new basemap: every map redraws and asks for its tiles

        private static HttpClient CreateClient()
        {
            var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("SDRCrew/1.0 (desktop ADS-B viewer)");
            return http;
        }

        private static long KeyOf(MapStyleKind k, int z, int x, int y) => ((long)(int)k << 62) | ((long)z << 56) | ((long)x << 28) | (uint)y;

        // Returns the tile if it is already in memory; otherwise schedules loading (disk, then network) and
        // returns null - TilesArrived fires when it is ready.
        public BitmapSource? TryGet(int z, int x, int y)
        {
            var style = MapStyle.Current;
            var key = KeyOf(style, z, x, y);
            lock (_lock)
            {
                if (_memory.TryGetValue(key, out var node))
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                    return node.Value.Image;
                }
                if (_inFlight.Contains(key)) return null;
                if (_failedUntil.TryGetValue(key, out var until) && DateTime.UtcNow < until) return null;
                _inFlight.Add(key);
            }

            _ = Task.Run(() => LoadAsync(style, z, x, y, key));
            return null;
        }

        private async Task LoadAsync(MapStyleKind style, int z, int x, int y, long key)
        {
            var path = Path.Combine(DiskRoot, MapStyle.CacheFolder(style), z.ToString(), x.ToString(), y + MapStyle.FileExtension(style));
            try
            {
                byte[]? bytes = null;
                if (File.Exists(path))
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < MaxDiskAge)
                        bytes = await File.ReadAllBytesAsync(path);
                }

                if (bytes == null)
                {
                    await _parallel.WaitAsync();
                    try
                    {
                        bytes = await Http.GetByteArrayAsync(MapStyle.TileUrl(style, z, x, y));
                    }
                    finally { _parallel.Release(); }

                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        await File.WriteAllBytesAsync(path, bytes);
                    }
                    catch { /* disk cache is best effort */ }
                }

                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = new MemoryStream(bytes);
                bmp.EndInit();
                bmp.Freeze();

                lock (_lock)
                {
                    _inFlight.Remove(key);
                    var node = _lru.AddFirst((key, (BitmapSource)bmp));
                    _memory[key] = node;
                    while (_lru.Count > MemoryCapacity)
                    {
                        _memory.Remove(_lru.Last!.Value.Key);
                        _lru.RemoveLast();
                    }
                }
                NotifyArrived();
            }
            catch
            {
                lock (_lock)
                {
                    _inFlight.Remove(key);
                    _failedUntil[key] = DateTime.UtcNow + FailureBackoff;
                }
            }
        }

        private void NotifyArrived()
        {
            lock (_lock)
            {
                if (_notifyPending) return;
                _notifyPending = true;
            }
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                lock (_lock) { _notifyPending = false; }
                TilesArrived?.Invoke();
            });
        }
    }
}
