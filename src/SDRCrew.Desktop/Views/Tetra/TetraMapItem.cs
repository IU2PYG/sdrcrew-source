using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Media;
using SDRCrew.Desktop.Controls;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Tetra;

namespace SDRCrew.Desktop.Views.Tetra
{
    /// <summary>A radio (SSI) that reported its GPS position, as a marker of the map and a row of its list.</summary>
    public sealed class TetraMapItem : ObservableObject, ITrackItem
    {
        private static readonly Color Amber = Color.FromRgb(0xf5, 0x9e, 0x0b);
        private static readonly Color Red = Color.FromRgb(0xef, 0x44, 0x44);
        private TetraTrack _t;
        /// <summary>True while this radio is the one transmitting (set by the view model): the marker turns red.</summary>
        public bool Talking { get; set; }

        public TetraMapItem(TetraTrack t) { _t = t; }
        public void Update(TetraTrack t) { _t = t; OnPropertyChanged(string.Empty); }

        public long Ssi => _t.Ssi;
        public string SsiText => _t.Ssi.ToString(CultureInfo.InvariantCulture);
        public string NameText => TetraPersonalList.NameOf(_t.Ssi);
        public string PositionText => _t.Position.Latitude.ToString("0.00000", CultureInfo.InvariantCulture) + ", " + _t.Position.Longitude.ToString("0.00000", CultureInfo.InvariantCulture);
        public string SpeedText => _t.Position.SpeedKmh is { } v ? v.ToString("0", CultureInfo.InvariantCulture) : "—";
        public string HeadingText => _t.Position.HeadingDegrees is { } h ? h.ToString("0", CultureInfo.InvariantCulture) : "—";
        public string AccuracyText => _t.Position.Accuracy;
        public string LastSeenText => _t.LastSeenUtc.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        public int Reports => _t.Reports;
        /// <summary>Two lines for the selection card of the map.</summary>
        public string Title => (MapGlyph is { } g ? g + " " : "") + "SSI " + SsiText;
        public string Details => PositionText + (_t.Position.SpeedKmh is { } v ? " · " + v.ToString("0", CultureInfo.InvariantCulture) + " km/h" : "")
            + (_t.Position.HeadingDegrees is { } h ? " · " + h.ToString("0", CultureInfo.InvariantCulture) + "°" : "");

        // ITrackItem
        public double? MapLat => _t.Position.Latitude;
        public double? MapLon => _t.Position.Longitude;
        public double? MapHeading => _t.Position.HeadingDegrees;
        public string MapLabel => Talking ? SsiText + " ●" : SsiText;
        public string? MapGlyph => TetraPersonalList.IconFor(_t.Ssi);
        public Color MapColor => Talking ? Red : Amber;
        public bool MapBlink => Talking;
        public TrackShape MapShape => _t.Position.HeadingDegrees != null ? TrackShape.Diamond : TrackShape.Dot;
        public bool MapStale => !Talking && (DateTime.UtcNow - _t.LastSeenUtc).TotalMinutes > 10;
        // no trails: neither in the TETRA tab nor in the general map
        public IReadOnlyList<(double Lat, double Lon)> MapTrail => Array.Empty<(double Lat, double Lon)>();
    }
}
