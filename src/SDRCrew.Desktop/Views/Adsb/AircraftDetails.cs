using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Services;
using Res = SDRCrew.Desktop.Resources;

namespace SDRCrew.Desktop.Views.Adsb
{
    public class AircraftPhotoItem
    {
        public AircraftPhotoItem(BitmapSource image, string pageUrl, string? photographer)
        {
            Image = image;
            PageUrl = pageUrl;
            Tooltip = string.IsNullOrEmpty(photographer) ? Res.Strings.Adsb_PhotoTooltipGeneric : string.Format(System.Globalization.CultureInfo.CurrentCulture, Res.Strings.Adsb_PhotoTooltipByPhotographer, photographer);
        }
        public BitmapSource Image { get; }
        public string PageUrl { get; }
        public string Tooltip { get; }
    }

    // What the ADS-B tab shows about the selected aircraft beyond what the receiver hears: registration, operator, type,
    // wake category, engines, usual route and photos (see AircraftInfoService for the sources).
    public class AircraftDetails : ObservableObject
    {
        private readonly System.Windows.Threading.Dispatcher _dispatcher;
        private string _icao = "";
        private string _callsign = "";
        private int _generation;

        private string _status = "";
        private string _registration = "", _operator = "", _model = "", _typeCode = "", _wake = "", _engines = "", _species = "";
        private string _route = "";
        private IReadOnlyList<AircraftPhotoItem> _photos = Array.Empty<AircraftPhotoItem>();

        public AircraftDetails(System.Windows.Threading.Dispatcher dispatcher)
        {
            _dispatcher = dispatcher;
            OpenCommand = new RelayCommand(p => { if (p is string url) Open(url); });
        }

        public ICommand OpenCommand { get; }

        public string Status { get => _status; private set { if (Set(ref _status, value)) OnPropertyChanged(nameof(HasStatus)); } }
        public bool HasStatus => _status.Length > 0;
        public string Registration { get => _registration; private set { Set(ref _registration, value); OnPropertyChanged(nameof(Headline)); } }
        public string Operator { get => _operator; private set => Set(ref _operator, value); }
        public string Model { get => _model; private set => Set(ref _model, value); }
        public string TypeCode { get => _typeCode; private set => Set(ref _typeCode, value); }
        public string Wake { get => _wake; private set => Set(ref _wake, value); }
        public string Engines { get => _engines; private set => Set(ref _engines, value); }
        public string Species { get => _species; private set => Set(ref _species, value); }
        public string Route { get => _route; private set => Set(ref _route, value); }
        private string _flight = "";
        public string Flight { get => _flight; private set { if (Set(ref _flight, value)) OnPropertyChanged(nameof(HasFlight)); } }
        public bool HasFlight => _flight.Length > 0;
        public IReadOnlyList<AircraftPhotoItem> Photos { get => _photos; private set { Set(ref _photos, value); OnPropertyChanged(nameof(HasPhotos)); } }
        public bool HasPhotos => _photos.Count > 0;
        private string _typeNotes = "", _airlineNotes = "", _makerNotes = "", _operatorCode = "";
        public string TypeNotes { get => _typeNotes; private set { if (Set(ref _typeNotes, value)) OnPropertyChanged(nameof(HasTypeNotes)); } }
        public string AirlineNotes { get => _airlineNotes; private set { if (Set(ref _airlineNotes, value)) OnPropertyChanged(nameof(HasAirlineNotes)); } }
        public string MakerNotes { get => _makerNotes; private set { if (Set(ref _makerNotes, value)) OnPropertyChanged(nameof(HasMakerNotes)); } }
        public bool HasTypeNotes => _typeNotes.Length > 0;
        public bool HasAirlineNotes => _airlineNotes.Length > 0;
        public bool HasMakerNotes => _makerNotes.Length > 0;
        public bool HasNotes => HasTypeNotes || HasAirlineNotes || HasMakerNotes;
        public string NotesCredit => Loc.T("Note: ", "Notes: ") + AircraftKnowledge.Credit;
        private void RefreshAirline() { AirlineNotes = AircraftKnowledge.AirlineNotes(_operatorCode, _callsign); OnPropertyChanged(nameof(HasNotes)); }
        public string Headline => _registration.Length > 0 ? _registration : _icao;

        public bool HasLinks => _registration.Length > 0;
        public string AirportDataUrl => $"https://airport-data.com/aircraft/{_registration}.html";
        public string AirlinersUrl => $"https://www.airliners.net/search?keywords={Uri.EscapeDataString(_registration)}";
        public string AirframesUrl => $"https://www.airframes.org/reg/{Uri.EscapeDataString(_registration.ToLowerInvariant())}";
        public string PlanespottersUrl => $"https://www.planespotters.net/hex/{_icao}";

        // A different aircraft was selected (null: none).
        public void Load(string? icao, string? callsign)
        {
            var generation = ++_generation;
            _icao = icao ?? "";
            _callsign = ""; _routeDetail = null; _livePos = null; _resolved = null;
            Registration = Operator = Model = TypeCode = Wake = Engines = Species = Route = Flight = "";
            TypeNotes = AirlineNotes = MakerNotes = "";
            Photos = Array.Empty<AircraftPhotoItem>();
            OnPropertyChanged(nameof(HasLinks));
            OnPropertyChanged(nameof(AirportDataUrl)); OnPropertyChanged(nameof(AirlinersUrl));
            OnPropertyChanged(nameof(AirframesUrl)); OnPropertyChanged(nameof(PlanespottersUrl));
            if (_icao.Length == 0) { Status = ""; return; }
            Status = Res.Strings.Adsb_SearchingOnlineData;
            _ = LoadAircraftAsync(generation, () => AircraftInfoService.GetAircraftAsync(_icao));
            SetCallsign(callsign);
        }

        // ACARS / VDL2 messages name the aircraft by registration (and VDL2 also by ICAO address, no route lookup there:
        // the flight id is IATA-style, the route database wants ICAO callsigns). Either may be empty.
        public void LoadFor(string? registration, string? icaoHex)
        {
            var generation = ++_generation;
            registration = (registration ?? "").Trim();
            icaoHex = (icaoHex ?? "").Trim().ToUpperInvariant();
            var hasReg = registration.Length >= 3 && registration.Any(char.IsLetter);
            var hasHex = icaoHex.Length == 6 && icaoHex.All(Uri.IsHexDigit);
            _icao = hasHex ? icaoHex : "";
            _callsign = ""; _routeDetail = null; _livePos = null; _resolved = null;
            Registration = Operator = Model = TypeCode = Wake = Engines = Species = Route = Flight = "";
            TypeNotes = AirlineNotes = MakerNotes = "";
            Photos = Array.Empty<AircraftPhotoItem>();
            RaiseLinks();
            if (!hasReg && !hasHex) { Status = Res.Strings.Aircraft_NoIdentity; return; }
            Status = Res.Strings.Adsb_SearchingOnlineData;
            _ = LoadAircraftAsync(generation, async () =>
            {
                if (hasReg && await AircraftInfoService.GetByRegistrationAsync(registration) is { } byReg) return byReg;
                return hasHex ? await AircraftInfoService.GetAircraftAsync(icaoHex) : null;
            });
        }

        private void RaiseLinks()
        {
            OnPropertyChanged(nameof(HasLinks));
            OnPropertyChanged(nameof(AirportDataUrl)); OnPropertyChanged(nameof(AirlinersUrl));
            OnPropertyChanged(nameof(AirframesUrl)); OnPropertyChanged(nameof(PlanespottersUrl));
        }

        // The callsign can arrive after the aircraft was selected; the route is looked up when it changes.
        public void SetCallsign(string? callsign)
        {
            callsign = (callsign ?? "").Trim();
            if (callsign == _callsign) return;
            _callsign = callsign;
            RefreshAirline();
            if (callsign.Length == 0) { Route = Res.Strings.Adsb_NoCallsignRoute; return; }
            Route = Res.Strings.Adsb_SearchingRoute;
            _ = LoadRouteAsync(_generation, callsign);
        }

        private async System.Threading.Tasks.Task LoadAircraftAsync(int generation, Func<System.Threading.Tasks.Task<AircraftInfo?>> fetch)
        {
            try
            {
                var info = await fetch();
                if (info == null)
                {
                    Post(generation, () => Status = Res.Strings.Adsb_AircraftNotInDb);
                    if (_icao.Length > 0) _ = LoadFlightAsync(generation);
                    return;
                }

                var photos = new List<AircraftPhotoItem>();
                foreach (var p in info.Photos)
                {
                    var bytes = await AircraftInfoService.DownloadImageAsync(p.ImageUrl);
                    if (bytes == null) continue;
                    try
                    {
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.StreamSource = new MemoryStream(bytes);
                        bmp.EndInit();
                        bmp.Freeze();
                        photos.Add(new AircraftPhotoItem(bmp, p.PageUrl, p.Photographer));
                    }
                    catch { /* not an image */ }
                }

                Post(generation, () =>
                {
                    Status = "";
                    if (_icao.Length == 0) _icao = info.IcaoHex;
                    Registration = info.Registration;
                    Operator = info.Operator;
                    Model = $"{info.Manufacturer} {info.Model}".Trim();
                    TypeCode = info.TypeCode;
                    _operatorCode = info.OperatorCode ?? "";
                    TypeNotes = AircraftKnowledge.TypeNotes(info.TypeCode);
                    MakerNotes = AircraftKnowledge.MakerNotes(info.TypeCode);
                    RefreshAirline();
                    if (info.Type is { } t)
                    {
                        Wake = WakeLabel(t.WakeCategory);
                        Engines = EngineLabel(t.EngineCount, t.EngineType);
                        Species = SpeciesLabel(t.Species);
                    }
                    Photos = photos;
                    OnPropertyChanged(nameof(HasLinks));
                    OnPropertyChanged(nameof(AirportDataUrl)); OnPropertyChanged(nameof(AirlinersUrl));
                    OnPropertyChanged(nameof(AirframesUrl)); OnPropertyChanged(nameof(PlanespottersUrl));
                    _ = LoadFlightAsync(generation);
                });
            }
            catch (Exception ex)
            {
                Post(generation, () => Status = string.Format(System.Globalization.CultureInfo.InvariantCulture, Res.Strings.Adsb_OnlineDataUnavailable, ex.Message));
            }
        }

        // The flight in progress (altitude, speed, heading, squawk) and, from its callsign, the route - for the tabs that hear
        // the aircraft by registration or address only. Online (adsb.lol), only while the aircraft is airborne.
        private async System.Threading.Tasks.Task LoadFlightAsync(int generation)
        {
            var hex = _icao;
            if (hex.Length != 6) return;
            var live = await AircraftInfoService.GetLiveAsync(hex);
            if (live == null) { Post(generation, () => Flight = Loc.T("Volo: non in volo o non tracciato online.", "Flight: not airborne or not tracked online.")); return; }
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var parts = new List<string>();
            if (live.Callsign.Length > 0) parts.Add(live.Callsign);
            if (live.OnGround) parts.Add(Loc.T("a terra", "on the ground"));
            else if (live.AltitudeFt is double alt) parts.Add($"{alt.ToString("N0", inv)} ft");
            if (live.SpeedKt is double gs) parts.Add($"{gs.ToString("0", inv)} kt");
            if (live.TrackDeg is double tr) parts.Add(Loc.T("rotta ", "track ") + $"{tr.ToString("0", inv)}°");
            if (live.ClimbFtMin is double vr && Math.Abs(vr) >= 300) parts.Add((vr > 0 ? "▲ " : "▼ ") + $"{Math.Abs(vr).ToString("N0", inv)} ft/min");
            if (live.Squawk.Length > 0) parts.Add("squawk " + live.Squawk);
            ResolvedRoute? resolved = null;
            try { resolved = await FlightRouteResolver.ResolveAsync(hex, live.Callsign, live); } catch { /* keep the declared route */ }
            Post(generation, () =>
            {
                _resolved = resolved;
                Flight = Loc.T("Volo: ", "Flight: ") + string.Join("  ·  ", parts);
                if (live.Lat is double la && live.Lon is double lo) { _livePos = (la, lo); _liveTrack = live.TrackDeg; RebuildRoute(); }
                if (live.Callsign.Length > 0) SetCallsign(live.Callsign);
            });
        }

        private async System.Threading.Tasks.Task LoadRouteAsync(int generation, string callsign)
        {
            string text;
            try
            {
                // adsbdb.com first: airline, cities, countries and coordinates (so the distance flown / left can be worked out)
                RouteDetail? detail = null;
                try { detail = await AircraftInfoService.GetRouteDetailAsync(callsign); } catch { /* fall back to hexdb below */ }
                if (detail != null)
                {
                    Post(generation, () => { if (_callsign == callsign) { _routeDetail = detail; RebuildRoute(); } });
                    return;
                }
                var route = await AircraftInfoService.GetRouteAsync(callsign);
                text = route == null
                    ? Res.Strings.Adsb_UnknownRoute
                    : string.Join("  →  ", route.Airports.Select(a =>
                        a.Name.Length > 0 ? $"{a.Name} ({(a.Iata.Length > 0 ? a.Iata + " / " : "")}{a.Icao})" : a.Icao));
            }
            catch { text = Res.Strings.Adsb_RouteUnavailable; }
            Post(generation, () => { if (_callsign == callsign) Route = text; });
        }

        private RouteDetail? _routeDetail;
        private (double Lat, double Lon)? _livePos;
        private double? _liveTrack;
        private ResolvedRoute? _resolved;

        // Route rebuilt from today's track because the callsign's usual route does not match the real flight.
        private void ShowRebuiltRoute(ResolvedRoute rr)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            string Place(AirportPoint p) => (p.City.Length > 0 ? p.City : p.Name) + $" ({(p.Iata.Length > 0 ? p.Iata : p.Icao)})";
            var dest = rr.Destination == null ? Loc.T("destinazione non nota", "destination unknown")
                : Place(rr.Destination) + (rr.DestinationEstimated ? Loc.T(" (stimata dalla discesa)", " (estimated from the descent)") : "");
            var lines = new List<string>
            {
                (rr.Airline.Length > 0 ? rr.Airline + "  ·  " : "") + (rr.Origin == null ? Loc.T("partenza non nota", "origin unknown") : Place(rr.Origin)) + "  →  " + dest,
            };
            if (rr.Origin != null && rr.Destination != null)
            {
                lines.Add($"{rr.Origin.Name}, {rr.Origin.Country}  →  {rr.Destination.Name}, {rr.Destination.Country}");
                if (_livePos is { } p)
                {
                    var left = AircraftInfoService.DistanceKm(p.Lat, p.Lon, rr.Destination.Lat, rr.Destination.Lon);
                    var done = AircraftInfoService.DistanceKm(p.Lat, p.Lon, rr.Origin.Lat, rr.Origin.Lon);
                    lines.Add(Loc.T($"Percorsi {done.ToString("N0", inv)} km, mancano circa {left.ToString("N0", inv)} km", $"Flown {done.ToString("N0", inv)} km, about {left.ToString("N0", inv)} km to go"));
                }
            }
            if (rr.Usual != null)
                lines.Add(Loc.T($"Ricostruita dal volo reale: il nominativo di solito vola {rr.Usual.Origin.City} → {rr.Usual.Destination.City}.",
                                $"Rebuilt from the real flight: this callsign usually flies {rr.Usual.Origin.City} → {rr.Usual.Destination.City}."));
            Route = string.Join(Environment.NewLine, lines);
        }

        private void RebuildRoute()
        {
            if (_resolved is { Declared: false } rr) { ShowRebuiltRoute(rr); return; }
            if (_routeDetail is not { } r) return;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (_livePos is { } lp && !AircraftInfoService.RouteFits(r, lp.Lat, lp.Lon, _liveTrack))
            {
                Route = (r.Airline.Length > 0 ? r.Airline + "  ·  " : "") + Loc.T(
                    "Rotta non verificabile: il nominativo di solito vola " + $"{r.Origin.City} → {r.Destination.City}, ma la posizione reale non coincide (volo cambiato?).",
                    "Route unverified: this callsign usually flies " + $"{r.Origin.City} → {r.Destination.City}, but the real position does not match (changed flight?).");
                return;
            }
            string Place(AirportPoint p) => (p.City.Length > 0 ? p.City : p.Name) + $" ({(p.Iata.Length > 0 ? p.Iata : p.Icao)})";
            var lines = new List<string>
            {
                (r.Airline.Length > 0 ? r.Airline + "  ·  " : "") + $"{Place(r.Origin)}  →  {Place(r.Destination)}",
                $"{r.Origin.Name}, {r.Origin.Country}  →  {r.Destination.Name}, {r.Destination.Country}",
            };
            if (!double.IsNaN(r.Origin.Lat) && !double.IsNaN(r.Destination.Lat))
            {
                var total = AircraftInfoService.DistanceKm(r.Origin.Lat, r.Origin.Lon, r.Destination.Lat, r.Destination.Lon);
                var text = Loc.T("Distanza ", "Distance ") + $"{total.ToString("N0", inv)} km";
                if (_livePos is { } p)
                {
                    var left = AircraftInfoService.DistanceKm(p.Lat, p.Lon, r.Destination.Lat, r.Destination.Lon);
                    var done = AircraftInfoService.DistanceKm(p.Lat, p.Lon, r.Origin.Lat, r.Origin.Lon);
                    if (done + left > 0) text += Loc.T($"  ·  percorsi {done.ToString("N0", inv)} km, mancano {left.ToString("N0", inv)} km ({(100 * done / (done + left)).ToString("0", inv)}%)",
                                                       $"  ·  flown {done.ToString("N0", inv)} km, {left.ToString("N0", inv)} km to go ({(100 * done / (done + left)).ToString("0", inv)}%)");
                }
                lines.Add(text);
            }
            Route = string.Join(Environment.NewLine, lines);
        }

        private void Post(int generation, Action action) =>
            _dispatcher.BeginInvoke(() => { if (generation == _generation) action(); });

        private static void Open(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { /* no browser registered */ }
        }

        private static string WakeLabel(string wtc) => wtc switch
        {
            "L" => Res.Strings.Adsb_WakeLight,
            "M" => Res.Strings.Adsb_WakeMedium,
            "H" => Res.Strings.Adsb_WakeHeavy,
            "J" => Res.Strings.Adsb_WakeSuper,
            _ => "",
        };

        private static string EngineLabel(int count, string type)
        {
            var n = count switch
            {
                1 => Res.Strings.Adsb_EngineCount1,
                2 => Res.Strings.Adsb_EngineCount2,
                3 => Res.Strings.Adsb_EngineCount3,
                4 => Res.Strings.Adsb_EngineCount4,
                6 => Res.Strings.Adsb_EngineCount6,
                _ => count > 0 ? string.Format(System.Globalization.CultureInfo.CurrentCulture, Res.Strings.Adsb_EngineCountOther, count) : "",
            };
            var t = type switch
            {
                "Jet" => Res.Strings.Adsb_EngineTypeJet,
                "Piston" => Res.Strings.Adsb_EngineTypePiston,
                "Electric" => Res.Strings.Adsb_EngineTypeElectric,
                "Rocket" => Res.Strings.Adsb_EngineTypeRocket,
                _ when type.StartsWith("Turbo", StringComparison.OrdinalIgnoreCase) => Res.Strings.Adsb_EngineTypeTurbo,
                _ => "",
            };
            return $"{n} {t}".Trim();
        }

        private static string SpeciesLabel(string species) => species switch
        {
            "LandPlane" => Res.Strings.Adsb_SpeciesLandPlane,
            "SeaPlane" => Res.Strings.Adsb_SpeciesSeaPlane,
            "Amphibian" => Res.Strings.Adsb_SpeciesAmphibian,
            "Helicopter" => Res.Strings.Adsb_SpeciesHelicopter,
            "Gyrocopter" => Res.Strings.Adsb_SpeciesGyrocopter,
            "Tiltrotor" => Res.Strings.Adsb_SpeciesTiltrotor,
            _ => species,
        };
    }
}
