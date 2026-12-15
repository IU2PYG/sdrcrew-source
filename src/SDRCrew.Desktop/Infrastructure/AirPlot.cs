using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows.Media;
using System.Windows.Threading;
using SDRCrew.Desktop.Controls;
using SDRCrew.Web;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Acars;
using SDRCrew.Web.Services.Hfdl;
using SDRCrew.Web.Services.Vdl;

namespace SDRCrew.Desktop.Infrastructure
{
    /// <summary>An aircraft placed on a map from a position carried by ACARS, VDL2 or HFDL (or taken from ADS-B for a VDL2 frame).</summary>
    public sealed class PlotAircraft : ITrackItem
    {
        private static readonly Color AcarsColor = Color.FromRgb(0xfb, 0xbf, 0x24);
        private static readonly Color VdlColor = Color.FromRgb(0x34, 0xd3, 0x99);
        private static readonly Color HfdlColor = Color.FromRgb(0x38, 0xbd, 0xf8);
        private static readonly Color AdsbColor = Color.FromRgb(0x94, 0xa3, 0xb8);

        private readonly List<(double Lat, double Lon)> _trail = new();
        private double? _heading;

        private bool _enriching;

        public PlotAircraft(string key, string source) { Key = key; Source = source; }

        /// <summary>Plane, helicopter or other, once the type database has answered.</summary>
        public AircraftKind Kind { get; private set; }
        /// <summary>Raised (on the UI thread) when the online lookup changed what the map should draw.</summary>
        public event Action? Changed;
        public TrackRoute? MapRoute { get; private set; }

        // Looks up what kind of machine this is and the track it flew before we first heard it, once per aircraft.
        // Only the 24-bit address (or the registration, to find it) is sent, to hexdb.io / adsb.lol.
        private async void Enrich()
        {
            if (_enriching) return;
            _enriching = true;
            try
            {
                var hex = Key.Length == 6 && Key.All(Uri.IsHexDigit) ? Key
                    : Key.Length >= 3 && Key.Any(char.IsLetter) && Key.Any(char.IsDigit) && (await AircraftInfoService.GetByRegistrationAsync(Key)) is { } info ? info.IcaoHex : null;
                if (hex == null) return;
                Kind = await AircraftInfoService.GetKindAsync(hex);
                var past = await AircraftInfoService.GetTraceAsync(hex);
                if (past.Count > 1)
                {
                    // history first, then what we heard ourselves
                    var mine = _trail.ToList();
                    _trail.Clear();
                    _trail.AddRange(past);
                    foreach (var p in mine) if (Math.Abs(_trail[^1].Lat - p.Lat) > 1e-4 || Math.Abs(_trail[^1].Lon - p.Lon) > 1e-4) _trail.Add(p);
                    while (_trail.Count > 300) _trail.RemoveAt(0);
                    _heading ??= Bearing(_trail[^2].Lat, _trail[^2].Lon, _trail[^1].Lat, _trail[^1].Lon);
                }
                Changed?.Invoke();

                // the flight's route, through its callsign
                var live = await AircraftInfoService.GetLiveAsync(hex);
                if (live != null && await FlightRouteResolver.ResolveAsync(hex, live.Callsign, live) is { Origin: { } o, Destination: { } d } r
                    && !double.IsNaN(o.Lat) && !double.IsNaN(d.Lat))
                {
                    string Name(AirportPoint p) => p.Iata.Length > 0 ? p.Iata : p.Icao;
                    MapRoute = new TrackRoute(o.Lat, o.Lon, Name(o), d.Lat, d.Lon, Name(d) + (r.DestinationEstimated ? "?" : ""));
                    Changed?.Invoke();
                }
            }
            catch { /* the lookup is a bonus */ }
        }

        public string Key { get; }
        /// <summary>"ACARS", "VDL2" or "HFDL".</summary>
        public string Source { get; }
        public string Label { get; private set; } = "";
        public string Note { get; private set; } = "";
        public bool FromAdsb { get; private set; }
        public DateTime LastHeardUtc { get; private set; }

        public void Apply(string label, double lat, double lon, string note, bool fromAdsb)
        {
            if (label.Length > 0) Label = label;
            Note = note; FromAdsb = fromAdsb; LastHeardUtc = DateTime.UtcNow;
            if (_trail.Count == 0 || Math.Abs(_trail[^1].Lat - lat) > 1e-4 || Math.Abs(_trail[^1].Lon - lon) > 1e-4)
            {
                if (_trail.Count > 0 && (Math.Abs(_trail[^1].Lat - lat) > 1e-3 || Math.Abs(_trail[^1].Lon - lon) > 1e-3))
                    _heading = Bearing(_trail[^1].Lat, _trail[^1].Lon, lat, lon);
                _trail.Add((lat, lon));
                if (_trail.Count > 300) _trail.RemoveAt(0);
            }
            Enrich();
        }

        private static double Bearing(double la1, double lo1, double la2, double lo2)
        {
            var p1 = la1 * Math.PI / 180; var p2 = la2 * Math.PI / 180; var dl = (lo2 - lo1) * Math.PI / 180;
            var y = Math.Sin(dl) * Math.Cos(p2);
            var x = Math.Cos(p1) * Math.Sin(p2) - Math.Sin(p1) * Math.Cos(p2) * Math.Cos(dl);
            return (Math.Atan2(y, x) * 180 / Math.PI + 360) % 360;
        }

        public double? MapLat => _trail.Count > 0 ? _trail[^1].Lat : null;
        public double? MapLon => _trail.Count > 0 ? _trail[^1].Lon : null;
        public double? MapHeading => _heading;
        public string MapLabel => Label.Length > 0 ? Label : Key;
        public Color MapColor => FromAdsb ? AdsbColor : Source switch { "ACARS" => AcarsColor, "HFDL" => HfdlColor, _ => VdlColor };
        public TrackShape MapShape => Kind switch
        {
            AircraftKind.Helicopter => TrackShape.Helicopter,
            AircraftKind.Other => TrackShape.Diamond,
            _ => TrackShape.Plane,
        };
        public bool MapStale => DateTime.UtcNow - LastHeardUtc > TimeSpan.FromMinutes(30);
        public IReadOnlyList<(double Lat, double Lon)> MapTrail => _trail;

        public string DetailText
        {
            get
            {
                var inv = CultureInfo.InvariantCulture;
                var kind = Kind switch
                {
                    AircraftKind.Plane => Loc.T("aereo", "aeroplane"),
                    AircraftKind.Helicopter => Loc.T("elicottero", "helicopter"),
                    AircraftKind.Other => Loc.T("altro (aliante, pallone, drone…)", "other (glider, balloon, drone…)"),
                    _ => "",
                };
                var lines = new List<string> { $"{Source}  ·  {MapLabel}" + (kind.Length > 0 ? "  ·  " + kind : "") };
                if (Key != MapLabel) lines.Add(Key);
                if (MapLat is double la && MapLon is double lo) lines.Add($"{la.ToString("0.000", inv)}, {lo.ToString("0.000", inv)}");
                lines.Add($"{LastHeardUtc.ToString("HH:mm:ss", inv)} UTC" + (Note.Length > 0 ? " · " + Note : ""));
                if (FromAdsb) lines.Add(Loc.T("Posizione presa da ADS-B: il messaggio VDL2 non ne conteneva una.", "Position taken from ADS-B: the VDL2 message carried none."));
                return string.Join(Environment.NewLine, lines);
            }
        }
    }

    /// <summary>The aircraft of one receiver (ACARS, VDL2 or HFDL) placed on a map; what an <see cref="AirPlotPanel"/> shows.</summary>
    public sealed class AirPlot : ObservableObject
    {
        private static readonly TimeSpan KeepFor = TimeSpan.FromHours(2);

        private readonly Dictionary<string, PlotAircraft> _items = new(StringComparer.OrdinalIgnoreCase);
        private IReadOnlyList<PlotAircraft> _list = Array.Empty<PlotAircraft>();
        private int _version;
        private ITrackItem? _selected;

        public AirPlot(string source, string emptyHint, double? receiverLat, double? receiverLon)
        {
            Source = source; EmptyHint = emptyHint; ReceiverLat = receiverLat; ReceiverLon = receiverLon;
        }

        public string Source { get; }
        public string EmptyHint { get; }
        public double? ReceiverLat { get; }
        public double? ReceiverLon { get; }

        /// <summary>Asks the map to centre on a position (the aircraft of the message just selected).</summary>
        public event Action<double, double>? CenterRequested;

        /// <summary>Raised when the user clicked an aircraft on the map (not when a message of the list selected it).</summary>
        public event Action<PlotAircraft>? Picked;

        public void Pick(ITrackItem? item)
        {
            Selected = item;
            if (item is PlotAircraft p) Picked?.Invoke(p);
        }

        public IReadOnlyList<PlotAircraft> Items { get => _list; private set => Set(ref _list, value); }
        public int Version { get => _version; private set => Set(ref _version, value); }
        public int Count => _list.Count;
        public bool IsEmpty => _list.Count == 0;
        public string Title => string.Format(CultureInfo.InvariantCulture, Loc.T("Mappa · {0} con posizione", "Map · {0} with a position"), _list.Count);

        public ITrackItem? Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                OnPropertyChanged(nameof(HasSelection)); OnPropertyChanged(nameof(SelectionTitle)); OnPropertyChanged(nameof(SelectionText));
            }
        }

        public bool HasSelection => _selected != null;
        public string SelectionTitle => (_selected as PlotAircraft)?.MapLabel ?? "";
        public string SelectionText => (_selected as PlotAircraft)?.DetailText ?? "";

        public void Update(string key, string label, double lat, double lon, string note, bool fromAdsb = false)
        {
            if (!_items.TryGetValue(key, out var item))
            {
                _items[key] = item = new PlotAircraft(key, Source);
                item.Changed += Publish;
            }
            item.Apply(label, lat, lon, note, fromAdsb);
            var cutoff = DateTime.UtcNow - KeepFor;
            foreach (var k in _items.Where(p => p.Value.LastHeardUtc < cutoff).Select(p => p.Key).ToList()) _items.Remove(k);
            Publish();
        }

        /// <summary>Selects the aircraft under that key (if it has a position) and centres the map on it.</summary>
        public void Focus(string? key)
        {
            if (key != null && key.Length > 0 && _items.TryGetValue(key, out var item) && item.MapLat is double la && item.MapLon is double lo)
            {
                Selected = item;
                CenterRequested?.Invoke(la, lo);
            }
            else Selected = null;
        }

        public void Clear()
        {
            _items.Clear();
            Selected = null;
            Publish();
        }

        private void Publish()
        {
            Items = _items.Values.Where(a => a.MapLat != null).ToList();
            Version++;
            if (_selected is PlotAircraft p && !_items.ContainsValue(p)) Selected = null;
            OnPropertyChanged(nameof(Count)); OnPropertyChanged(nameof(IsEmpty)); OnPropertyChanged(nameof(Title));
        }
    }

    /// <summary>
    /// Listens to the ACARS, VDL2 and HFDL receivers from start-up (so positions heard before a tab is opened are kept) and keeps one
    /// <see cref="AirPlot"/> per receiver. The Map tab draws the same sets.
    /// </summary>
    public sealed class AirPlotHub
    {
        public static AirPlotHub? Shared { get; set; }

        private readonly ModuleManager _manager;

        public AirPlotHub(ModuleManager manager, Dispatcher dispatcher)
        {
            _manager = manager;
            var home = new AdsbSettingsStore().Load();
            Acars = new AirPlot("ACARS", Loc.T(
                "Nessun aereo con posizione. Solo alcuni messaggi ACARS in uscita dall'aereo (rapporti di posizione) la riportano nel testo: compariranno qui appena ne arriva uno.",
                "No aircraft with a position yet. Only some ACARS messages sent by the aircraft (position reports) carry one in the text: they will show up here as soon as one arrives."), home.ReceiverLat, home.ReceiverLon);
            Vdl = new AirPlot("VDL2", Loc.T(
                "Nessun aereo con posizione. I messaggi VDL2 la contengono solo in ADS-C e in alcuni CPDLC; se ADS-B è in ascolto, gli aerei sentiti qui compaiono con la posizione che ADS-B ha per loro.",
                "No aircraft with a position yet. VDL2 messages carry one only in ADS-C and some CPDLC; if ADS-B is listening, the aircraft heard here appear at the position ADS-B has for them."), home.ReceiverLat, home.ReceiverLon);
            Hfdl = new AirPlot("HFDL", Loc.T(
                "Nessun aereo con posizione. Gli aerei di linea la trasmettono in alcuni rapporti HFDL: compariranno qui appena ne arriva uno.",
                "No aircraft with a position yet. Airliners send it in some HFDL reports: they will show up here as soon as one arrives."), home.ReceiverLat, home.ReceiverLon);

            manager.Acars.MessageDecoded += m => dispatcher.BeginInvoke(() => Feed(m));
            manager.Vdl.MessageDecoded += m => dispatcher.BeginInvoke(() => Feed(m));
            manager.Hfdl.MessageDecoded += m => dispatcher.BeginInvoke(() => Feed(m));
        }

        public AirPlot Acars { get; }
        public AirPlot Vdl { get; }
        public AirPlot Hfdl { get; }

        // ----- what identifies the aircraft of a message (the tabs use the same keys to select it on the map) -----
        public static string? KeyOf(AcarsMessage m) => m.Registration.Length > 0 ? m.Registration : m.FlightId is { Length: > 0 } f ? f : null;

        public static string? KeyOf(VdlMessage m)
        {
            // the aircraft is the side of the frame that carries a status (uplink frames name it as destination)
            var address = m.SourceStatus.Length > 0 ? m.SourceAddress : m.DestinationAddress;
            return address.Length > 0 ? address : null;
        }

        public static string? KeyOf(HfdlMessage m) => m.Icao.Length > 0 ? m.Icao : m.Flight.Length > 0 ? m.Flight : null;

        private static bool IsRoute(string text) =>
            text.Contains("FPN", StringComparison.Ordinal) || text.Contains("RTE", StringComparison.Ordinal) || text.Contains("ROUTE", StringComparison.OrdinalIgnoreCase);

        public void Feed(AcarsMessage m)
        {
            // only what the aircraft sends: the coordinates in a ground-to-aircraft message are usually route points, not where it is
            if (!m.IsDownlink || IsRoute(m.Text)) return;
            if (KeyOf(m) is not { } key || !AirPositions.TryFromText(m.Text, out var lat, out var lon)) return;
            var label = m.FlightId is { Length: > 0 } f ? f : m.Registration;
            Acars.Update(key, label, lat, lon, $"{m.FrequencyMHz.ToString("0.000", CultureInfo.InvariantCulture)} MHz · {m.Label}");
        }

        public void Feed(VdlMessage m)
        {
            if (KeyOf(m) is not { } key) return;
            var label = m.Acars?.FlightId is { Length: > 0 } f ? f : m.Acars?.Registration is { Length: > 0 } r ? r : key;
            var note = $"{m.FrequencyMHz.ToString("0.000", CultureInfo.InvariantCulture)} MHz · {m.Kind}";

            if (AirPositions.TryFromFrame(m.Frame, out var lat, out var lon)
                || (m.Acars is { IsDownlink: true } a && !IsRoute(a.Text) && AirPositions.TryFromText(a.Text, out lat, out lon)))
            {
                Vdl.Update(key, label, lat, lon, note);
                return;
            }

            // no position in the frame: use the one ADS-B has for that 24-bit address, if it is listening
            var seen = _manager.Adsb.GetAircraft().FirstOrDefault(x => x.Icao.Equals(key, StringComparison.OrdinalIgnoreCase) && x.Lat != null && x.Lon != null);
            if (seen != null) Vdl.Update(key, label, seen.Lat!.Value, seen.Lon!.Value, note, fromAdsb: true);
        }

        public void Feed(HfdlMessage m)
        {
            if (!m.HasPosition || KeyOf(m) is not { } key) return;
            Hfdl.Update(key, m.Flight.Length > 0 ? m.Flight : m.Icao, m.Latitude!.Value, m.Longitude!.Value,
                $"{m.FrequencyKHz.ToString("0", CultureInfo.InvariantCulture)} kHz · {m.Type}");
        }
    }
}
