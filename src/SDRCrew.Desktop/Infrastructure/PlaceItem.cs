using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Media;
using SDRCrew.Desktop.Controls;
using SDRCrew.Web;
using SDRCrew.Web.Services.Places;

namespace SDRCrew.Desktop.Infrastructure
{
    /// <summary>A port or maritime place of the offline archive, drawn on the map.</summary>
    public sealed class PlaceItem : ITrackItem
    {
        private static readonly Color PortColor = Color.FromRgb(0x2d, 0xd4, 0xbf);
        private static readonly Color OtherColor = Color.FromRgb(0x94, 0xa3, 0xb8);
        private static readonly IReadOnlyList<(double Lat, double Lon)> NoTrail = Array.Empty<(double, double)>();

        public PlaceItem(Place place) { Place = place; }
        public Place Place { get; }

        public double? MapLat => Place.Lat;
        public double? MapLon => Place.Lon;
        public double? MapHeading => null;
        public string MapLabel => Place.Name;
        public Color MapColor => Place.IsPort ? PortColor : OtherColor;
        public TrackShape MapShape => TrackShape.Square;
        public bool MapStale => false;
        public IReadOnlyList<(double Lat, double Lon)> MapTrail => NoTrail;

        public string DetailText
        {
            get
            {
                var inv = CultureInfo.InvariantCulture;
                var lines = new List<string>
                {
                    $"{Place.Code}  ·  {Place.CountryName}",
                };
                if (Place.FunctionText.Length > 0) lines.Add(Place.FunctionText);
                lines.Add($"{Math.Abs(Place.Lat).ToString("0.000", inv)}°{(Place.Lat >= 0 ? "N" : "S")}  {Math.Abs(Place.Lon).ToString("0.000", inv)}°{(Place.Lon >= 0 ? "E" : "W")}");
                lines.Add(Loc.T("Fonte: UN/LOCODE (UNECE), archivio locale", "Source: UN/LOCODE (UNECE), local archive"));
                return string.Join(Environment.NewLine, lines);
            }
        }
    }
}
