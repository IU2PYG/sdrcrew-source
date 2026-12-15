using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Services.Satellite.Iss;

namespace SDRCrew.Desktop.Views.Satellite.Iss
{
    public sealed class IssCrewRow { public string Name { get; init; } = ""; public string Meta { get; init; } = ""; public string Mission { get; init; } = ""; public string Return { get; init; } = ""; public string Callsign { get; init; } = ""; public string Note { get; init; } = ""; public bool HasCallsign => Callsign.Length > 0; public bool HasNote => Note.Length > 0; }
    public sealed class IssRotationRow { public string Vehicle { get; init; } = ""; public string Dates { get; init; } = ""; public string Crew { get; init; } = ""; public string Note { get; init; } = ""; }

    /// <summary>One event of the timeline; it opens and closes when clicked.</summary>
    public sealed class IssTimelineRow : ObservableObject
    {
        private bool _open;
        public string Year { get; init; } = ""; public string Date { get; init; } = ""; public string Category { get; init; } = ""; public string CategoryColor { get; init; } = "#9AA4B2"; public string Title { get; init; } = ""; public string Text { get; init; } = "";
        public string Source { get; init; } = ""; public string SourceUrl { get; init; } = ""; public BitmapSource? Photo { get; init; } public string PhotoCredit { get; init; } = ""; public bool HasPhoto => Photo != null;
        public bool IsOpen { get => _open; set { if (Set(ref _open, value)) OnPropertyChanged(nameof(Arrow)); } }
        public string Arrow => _open ? "▾" : "▸";
    }

    public sealed class IssModuleRow { public string Id { get; init; } = ""; public string Name { get; init; } = ""; public string Sub { get; init; } = ""; public bool Removed { get; init; } }

    /// <summary>
    /// Crew, history and modules of the ISS tab. Everything comes from the curated data files (with source and date on each entry); the crew list says on which date it was written and is NOT updated by
    /// the program; no portraits are shown, because the likeness of current astronauts is not freely reusable. The module drawing is our own simplified sketch.
    /// </summary>
    public sealed class IssInfoViewModel : ObservableObject
    {
        private readonly IssCrewFile _crew = IssInfoData.Crew; private readonly IssModuleFile _mods = IssInfoData.Modules; private readonly IssHistoryFile _hist = IssInfoData.History;
        private readonly Dictionary<string, BitmapSource?> _photoCache = new(); private string _categoryFilter = "*", _selectedId = "";

        public IssInfoViewModel()
        {
            foreach (var m in _crew.Members) Crew.Add(new IssCrewRow
            {
                Name = m.Name, Meta = string.Join(" · ", new[] { m.Nationality.Local, m.Agency, m.Role.Local }.Where(x => x.Length > 0)),
                Mission = Loc.T($"{m.Vehicle} · a bordo dal {m.Arrival}", $"{m.Vehicle} · aboard since {m.Arrival}"),
                Return = m.Return.Length > 0 ? Loc.T($"Rientro: {m.Return}", $"Return: {m.Return}") : Loc.T("Rientro: non annunciato ufficialmente (o non verificato)", "Return: not officially announced (or not verified)"),
                Callsign = m.Callsign.Length > 0 ? Loc.T($"Nominativo radioamatoriale: {m.Callsign}", $"Amateur radio callsign: {m.Callsign}") : "", Note = m.Note.Local,
            });
            foreach (var r in _crew.History) CrewHistory.Add(new IssRotationRow { Vehicle = r.Vehicle, Dates = r.Dates, Crew = r.Crew, Note = r.Note.Local });
            BuildFilterOptions(); BuildTimeline();
            foreach (var m in _mods.Modules) Modules.Add(new IssModuleRow { Id = m.Id, Name = m.Name, Removed = m.Status == "removed", Sub = (m.Status == "removed" ? Loc.T("rimosso · ", "removed · ") : "") + m.LaunchDate });
            SchematicModules = _mods.Modules; _selectedId = _mods.Modules.FirstOrDefault(m => m.Status != "removed")?.Id ?? ""; RefreshSelected();
            SelectModuleCommand = new RelayCommand(o => { if (o is IssModuleRow r) SelectedId = r.Id; });
            ToggleCommand = new RelayCommand(o => { if (o is IssTimelineRow t) t.IsOpen = !t.IsOpen; });
            OpenUrlCommand = new RelayCommand(o => Open(o as string));
        }

        public ObservableCollection<IssCrewRow> Crew { get; } = new(); public ObservableCollection<IssRotationRow> CrewHistory { get; } = new();
        public ObservableCollection<IssTimelineRow> Timeline { get; } = new(); public ObservableCollection<IssModuleRow> Modules { get; } = new();
        public IReadOnlyList<IssModule> SchematicModules { get; }
        public IReadOnlyList<IssFilterOption> CategoryOptions { get; private set; } = Array.Empty<IssFilterOption>();
        public ICommand SelectModuleCommand { get; } public ICommand ToggleCommand { get; } public ICommand OpenUrlCommand { get; }

        public string HeadCrew => Loc.T("EQUIPAGGIO", "CREW"); public string HeadHistory => Loc.T("STORIA DELLA ISS (TIMELINE)", "HISTORY OF THE ISS (TIMELINE)"); public string HeadModules => Loc.T("STRUTTURA E MODULI", "STRUCTURE AND MODULES");
        public string CrewHeader => _crew.Members.Count == 0 ? Loc.T("Equipaggio non disponibile.", "Crew not available.") : Loc.T($"Equipaggio a bordo secondo {_crew.SourceName}, elenco scritto il {_crew.AsOf} · {_crew.Expedition}", $"Crew aboard according to {_crew.SourceName}, list written on {_crew.AsOf} · {_crew.Expedition}");
        public string CrewNote => (_crew.Note.Local.Length > 0 ? _crew.Note.Local + " " : "") + Loc.T("Elenco curato a mano e datato: il programma NON lo aggiorna da solo, quindi dopo un cambio equipaggio può essere superato. Non si mostrano foto personali.", "Hand-curated, dated list: the program does NOT update it by itself, so after a crew change it may be out of date. No personal photos are shown.");
        public string CrewHistoryHead => Loc.T("Rotazioni precedenti (storico recente)", "Previous rotations (recent history)"); public string SourceLabel => Loc.T("Fonte", "Source");
        public string TimelineNote => Loc.T($"Eventi controllati il {_hist.VerifiedOn} sulle pagine NASA/ESA; clicca un evento per aprirlo. {_hist.Note.Local}", $"Events checked on {_hist.VerifiedOn} against NASA/ESA pages; click an event to open it. {_hist.Note.Local}");
        public string ModulesNote => Loc.T("Schema semplificato, disegnato per questo programma: non è in scala e le posizioni dei portelli sono indicative. Clicca un modulo per la scheda. " + _mods.Note.Local, "Simplified sketch drawn for this program: not to scale and port positions are indicative. Click a module for its sheet. " + _mods.Note.Local);
        public string PhotoNote => Loc.T("Foto: NASA (images.nasa.gov), non protette da copyright negli USA. Questo programma non è affiliato alla NASA.", "Photos: NASA (images.nasa.gov), not copyrighted in the US. This program is not affiliated with NASA.");
        public string HeadLinks => Loc.T("NOTIZIE, VIDEO E FOTO (PAGINE UFFICIALI)", "NEWS, VIDEO AND PHOTOS (OFFICIAL PAGES)");
        public string LinksNote => Loc.T("Collegamenti alle pagine ufficiali: si aprono nel browser, il programma non scarica né ripubblica i loro contenuti.", "Links to the official pages: they open in your browser, the program neither downloads nor republishes their content.");
        public IReadOnlyList<IssLinkRow> Links { get; } = new[]
        {
            new IssLinkRow(Loc.T("NASA: la Stazione Spaziale (notizie e blog)", "NASA: the Space Station (news and blog)"), "https://www.nasa.gov/international-space-station/"),
            new IssLinkRow(Loc.T("NASA: diretta video e programmi", "NASA: live video and schedules"), "https://www.nasa.gov/live/"),
            new IssLinkRow(Loc.T("NASA Spot the Station (quando vederla nel cielo)", "NASA Spot the Station (when to see it)"), "https://spotthestation.nasa.gov/"),
            new IssLinkRow(Loc.T("NASA: archivio immagini e video", "NASA: image and video library"), "https://images.nasa.gov/"),
            new IssLinkRow(Loc.T("ESA: la ISS", "ESA: the ISS"), "https://www.esa.int/Science_Exploration/Human_and_Robotic_Exploration/International_Space_Station"),
            new IssLinkRow(Loc.T("ARISS: radioamatori sulla ISS (notizie)", "ARISS: amateur radio on the ISS (news)"), "https://www.ariss.org/"),
            new IssLinkRow(Loc.T("AMSAT: notizie sui satelliti radioamatoriali", "AMSAT: amateur satellite news"), "https://www.amsat.org/"),
        };
        public string ModuleListHead => Loc.T("Tutti i moduli e i componenti", "All modules and components"); public string FilterLabel => Loc.T("Categoria", "Category");

        public string CategoryFilter { get => _categoryFilter; set { if (Set(ref _categoryFilter, value ?? "*")) BuildTimeline(); } }
        private static string CategoryText(string k) => k switch { "construction" => Loc.T("Costruzione", "Construction"), "crew" => Loc.T("Equipaggi", "Crews"), "module" => Loc.T("Moduli", "Modules"), "record" => Loc.T("Missioni e record", "Missions and records"), "future" => Loc.T("Futuro", "Future"), "policy" => Loc.T("Origini e accordi", "Origins and agreements"), _ => k };
        private static string CategoryColor(string k) => k switch { "construction" => "#4FC3F7", "crew" => "#81C784", "module" => "#B39DDB", "record" => "#FFB74D", "future" => "#E57373", "policy" => "#90A4AE", _ => "#9AA4B2" };
        private void BuildFilterOptions() => CategoryOptions = new[] { new IssFilterOption("*", Loc.T("Tutte", "All")) }.Concat(_hist.Events.Select(e => e.Category).Distinct().Select(k => new IssFilterOption(k, CategoryText(k)))).ToList();

        private void BuildTimeline()
        {
            Timeline.Clear();
            foreach (var e in _hist.Events.Where(e => _categoryFilter == "*" || e.Category == _categoryFilter).OrderBy(e => e.Date, StringComparer.Ordinal))
            {
                var p = Photo(e.PhotoId); var ph = IssInfoData.Photo(e.PhotoId);
                Timeline.Add(new IssTimelineRow
                {
                    Year = e.Date.Length >= 4 ? e.Date.Substring(0, 4) : e.Date, Date = e.Date, Category = CategoryText(e.Category), CategoryColor = CategoryColor(e.Category), Title = e.Title.Local, Text = e.Text.Local,
                    Source = e.SourceName, SourceUrl = e.SourceUrl, Photo = p, PhotoCredit = ph != null ? $"{ph.Credit} · {ph.Id}" : "",
                });
            }
        }

        // ---- modules
        public string SelectedId { get => _selectedId; set { if (Set(ref _selectedId, value ?? "")) RefreshSelected(); } }
        private IssModule? _sel; private BitmapSource? _selPhoto; private string _selPhotoCredit = "";
        public bool HasSelected => _sel != null;
        public string SelName => _sel?.Name ?? ""; public string SelAgency => _sel?.Agency.Local ?? ""; public string SelLaunch => _sel == null ? "" : (_sel.LaunchDate + (_sel.Launch.Local.Length > 0 ? " · " + _sel.Launch.Local : ""));
        public string SelPurpose => _sel?.Purpose.Local ?? ""; public string SelSize => _sel == null || _sel.Size.Local.Length == 0 ? Loc.T("non indicate nelle fonti usate", "not given in the sources used") : _sel.Size.Local;
        public string SelLocation => _sel?.Location.Local ?? ""; public string SelNote => _sel?.Note.Local ?? ""; public string SelSource => _sel == null ? "" : $"{_sel.SourceName}"; public string SelSourceUrl => _sel?.SourceUrl ?? "";
        public string SelStatus => _sel == null ? "" : _sel.Status == "removed" ? Loc.T("Non più sulla stazione", "No longer on the station") : Loc.T("Sulla stazione", "On the station");
        public BitmapSource? SelPhoto => _selPhoto; public bool HasSelPhoto => _selPhoto != null; public string SelPhotoCredit => _selPhotoCredit; public bool HasSelNote => SelNote.Length > 0;
        public string LaunchLabel => Loc.T("Lancio", "Launch"); public string AgencyLabel => Loc.T("Paese / agenzia", "Country / agency"); public string PurposeLabel => Loc.T("A cosa serve", "Purpose"); public string SizeLabel => Loc.T("Dimensioni e massa", "Size and mass"); public string LocationLabel => Loc.T("Dove si trova ora", "Where it is now");

        private void RefreshSelected()
        {
            _sel = _mods.Modules.FirstOrDefault(m => m.Id == _selectedId); _selPhoto = _sel != null ? Photo(_sel.PhotoId) : null; var ph = _sel != null ? IssInfoData.Photo(_sel.PhotoId) : null;
            _selPhotoCredit = ph != null ? $"{ph.Title} — {ph.Credit} ({ph.Date}) · {ph.Id}" : "";
            foreach (var n in new[] { nameof(HasSelected), nameof(SelName), nameof(SelAgency), nameof(SelLaunch), nameof(SelPurpose), nameof(SelSize), nameof(SelLocation), nameof(SelNote), nameof(SelSource), nameof(SelSourceUrl), nameof(SelStatus), nameof(SelPhoto), nameof(HasSelPhoto), nameof(SelPhotoCredit), nameof(HasSelNote) }) OnPropertyChanged(n);
        }

        private BitmapSource? Photo(string id)
        {
            if (id.Length == 0) return null; if (_photoCache.TryGetValue(id, out var c)) return c; BitmapSource? img = null;
            try { var b = new BitmapImage(); b.BeginInit(); b.UriSource = new Uri(id == "iss066e080762" ? "pack://application:,,,/SDRCrew;component/Assets/Iss/iss_overview.jpg" : $"pack://application:,,,/SDRCrew;component/Assets/Iss/photos/{id}.jpg"); b.DecodePixelWidth = 640; b.CacheOption = BitmapCacheOption.OnLoad; b.EndInit(); b.Freeze(); img = b; } catch (Exception) { }
            _photoCache[id] = img; return img;
        }

        private static void Open(string? url) { if (url != null && Uri.IsWellFormedUriString(url, UriKind.Absolute)) try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception) { } }
    }
}

