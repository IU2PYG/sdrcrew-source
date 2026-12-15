using System;
using System.IO;
using System.Text.Json;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Desktop.Infrastructure
{
    // Which basemap every map of the program draws (ADS-B, tracks, grid map). Only sources whose terms allow a free program to use them
    // without a key: OpenStreetMap (road), OpenTopoMap (relief, CC-BY-SA) and EOX Sentinel-2 cloudless 2016 (satellite, CC BY 4.0).
    // Google Maps is NOT an option: its tiles may only be used through its paid API and may not be stored.
    public enum MapStyleKind { Road = 0, Relief = 1, Satellite = 2 }

    public static class MapStyle
    {
        private static readonly string FilePath = Path.Combine(Rtl433SettingsStore.AppDataDir, "map-style.json");
        private static MapStyleKind? _current;

        /// <summary>Raised (on whichever thread called Set) after the style changed; the maps redraw on it.</summary>
        public static event Action? Changed;

        public static MapStyleKind Current
        {
            get
            {
                if (_current == null)
                {
                    var k = MapStyleKind.Road;
                    try { if (File.Exists(FilePath) && JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath)) is { } d && Enum.IsDefined(typeof(MapStyleKind), d.Style)) k = (MapStyleKind)d.Style; }
                    catch { /* corrupt file: default */ }
                    _current = k;
                }
                return _current.Value;
            }
        }

        public static void Set(MapStyleKind k)
        {
            if (k == Current) return;
            _current = k;
            try { File.WriteAllText(FilePath, JsonSerializer.Serialize(new Data { Style = (int)k })); } catch { /* best effort */ }
            Changed?.Invoke();
        }

        public static string TileUrl(MapStyleKind k, int z, int x, int y) => k switch
        {
            MapStyleKind.Relief => $"https://tile.opentopomap.org/{z}/{x}/{y}.png",
            MapStyleKind.Satellite => $"https://tiles.maps.eox.at/wmts/1.0.0/s2cloudless_3857/default/g/{z}/{y}/{x}.jpg",
            _ => $"https://tile.openstreetmap.org/{z}/{x}/{y}.png",
        };

        /// <summary>Folder under the tile cache (the road style keeps the original root so the existing cache stays valid).</summary>
        public static string CacheFolder(MapStyleKind k) => k switch { MapStyleKind.Relief => "relief", MapStyleKind.Satellite => "satellite", _ => "" };
        public static string FileExtension(MapStyleKind k) => k == MapStyleKind.Satellite ? ".jpg" : ".png";

        /// <summary>Highest zoom the source really has; above it tiles are missing and the map shows its background.</summary>
        public static int MaxZoom(MapStyleKind k) => k switch { MapStyleKind.Relief => 17, MapStyleKind.Satellite => 13, _ => 19 };

        /// <summary>The credit every map must show for the current basemap.</summary>
        public static string Attribution => Current switch
        {
            MapStyleKind.Relief => "© OpenStreetMap contributors, SRTM | © OpenTopoMap (CC-BY-SA)",
            MapStyleKind.Satellite => "Sentinel-2 cloudless 2016 by EOX IT Services GmbH (contains modified Copernicus Sentinel data) · CC BY 4.0",
            _ => "© OpenStreetMap contributors",
        };

        private sealed class Data { public int Style { get; set; } }
    }
}
