using System;
using System.Globalization;
using SDRCrew.Desktop.Controls;
using SDRCrew.Desktop.Infrastructure;

namespace SDRCrew.Desktop.Views.Spectrum
{
    // A station heard on the digital modes, one per callsign + band + mode: what the map draws (in the square of its locator) and the list next to it shows.
    public class DigitalStation : ObservableObject, IGridItem
    {
        private DateTime _lastUtc;
        private int _snr, _count;
        private double? _km;
        private string? _grid;

        public string Callsign { get; init; } = "";
        public string Band { get; init; } = "";
        public string Mode { get; init; } = "";
        public string? Country { get; set; }
        public string? Grid { get => _grid; set => Set(ref _grid, value); }
        public DateTime LastUtc { get => _lastUtc; set { if (Set(ref _lastUtc, value)) OnPropertyChanged(nameof(AgeText)); } }
        public int SnrDb { get => _snr; set => Set(ref _snr, value); }
        public int Count { get => _count; set => Set(ref _count, value); }
        public double? DistanceKm { get => _km; set { if (Set(ref _km, value)) OnPropertyChanged(nameof(DistanceText)); } }

        string? IGridItem.MapGrid => Grid;
        string IGridItem.MapLabel => Callsign;
        string IGridItem.MapBand => Band;
        string IGridItem.MapMode => Mode;
        int IGridItem.MapSnrDb => SnrDb;
        DateTime IGridItem.MapTimeUtc => LastUtc;
        double? IGridItem.MapKm => DistanceKm;

        public string Key => $"{Callsign}|{Band}|{Mode}";
        public string DistanceText => DistanceKm is double km ? $"{km:0} km" : "";
        public string AgeText
        {
            get
            {
                var age = DateTime.UtcNow - LastUtc;
                return age.TotalMinutes < 1 ? "<1 min" : age.TotalMinutes < 60 ? $"{(int)age.TotalMinutes} min"
                    : age.TotalHours < 48 ? $"{(int)age.TotalHours} h" : $"{(int)age.TotalDays} g";
            }
        }
        public void RefreshAge() => OnPropertyChanged(nameof(AgeText));
    }
}
