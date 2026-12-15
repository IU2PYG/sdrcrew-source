using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Services.Satellite.Iss;

namespace SDRCrew.Desktop.Views.Satellite.Iss
{
    public sealed class IssEventRow
    {
        public string When { get; init; } = ""; public string Utc { get; init; } = ""; public string Duration { get; init; } = ""; public string Kind { get; init; } = ""; public string Title { get; init; } = "";
        public string Station { get; init; } = ""; public string Place { get; init; } = ""; public string Via { get; init; } = ""; public string Freq { get; init; } = ""; public string Description { get; init; } = "";
        public string Status { get; init; } = ""; public string StatusColor { get; init; } = "#9AA4B2"; public string Source { get; init; } = ""; public string Link { get; init; } = ""; public bool HasLink => Link.Length > 0;
    }
    public sealed class IssChip { public string Text { get; init; } = ""; public string Color { get; init; } = "#9AA4B2"; public string Tip { get; init; } = ""; }
    public sealed class IssDayCell
    {
        public string Header { get; init; } = ""; public bool InMonth { get; init; } = true; public bool IsToday { get; init; }
        public string Background => IsToday ? "#2A4FC3F7" : InMonth ? "#14FFFFFF" : "#08FFFFFF";
        public double HeaderOpacity => InMonth ? 1.0 : 0.45;
        public List<IssChip> Chips { get; init; } = new(); public string More { get; init; } = ""; public bool HasMore => More.Length > 0;
    }

    /// <summary>
    /// Calendar of ISS radio events (ARISS school contacts, SSTV series, Ham TV) in three views: list of the next events, week and month. The events come from <see cref="IssCalendarService"/>
    /// (public ARISS calendar + AMSAT schedule, cached); the status of every event is computed from the clock (scheduled / in progress / completed) and cancelled only if a source says so.
    /// The tab says where the data come from and when they were downloaded; with no data it says so and shows no events.
    /// </summary>
    public sealed class IssCalendarViewModel : ObservableObject
    {
        private IReadOnlyList<IssEvent> _events = Array.Empty<IssEvent>(); private IssCalendarResult? _result;
        private int _view; private DateTime _weekStart = Monday(DateTime.Now.Date), _monthStart = new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1);
        private string _status = "", _message = "", _weekTitle = "", _monthTitle = ""; private bool _showPast, _busy, _active; private IssSettings _settings = IssSettings.Load();

        public IssCalendarViewModel()
        {
            SetViewCommand = new RelayCommand(o => { if (int.TryParse(o?.ToString(), out var v)) View = v; });
            PrevCommand = new RelayCommand(() => Shift(-1)); NextCommand = new RelayCommand(() => Shift(1)); TodayCommand = new RelayCommand(() => { _weekStart = Monday(DateTime.Now.Date); _monthStart = new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1); Rebuild(); });
            RefreshCommand = new RelayCommand(() => _ = LoadAsync(true)); ExportCommand = new RelayCommand(Export); OpenLinkCommand = new RelayCommand(o => OpenLink(o));
            Apply(IssCalendarService.FromCache());
        }

        public ObservableCollection<IssEventRow> Rows { get; } = new();
        public ObservableCollection<IssDayCell> WeekDays { get; } = new();
        public ObservableCollection<IssDayCell> MonthDays { get; } = new();
        public ICommand SetViewCommand { get; }
        public ICommand PrevCommand { get; }
        public ICommand NextCommand { get; }
        public ICommand TodayCommand { get; }
        public ICommand RefreshCommand { get; }
        public ICommand ExportCommand { get; }
        public ICommand OpenLinkCommand { get; }

        public string Head => Loc.T("CALENDARIO ATTIVITÀ RADIO DELLA ISS (ARISS)", "ISS RADIO ACTIVITY CALENDAR (ARISS)");
        public string Status { get => _status; private set => Set(ref _status, value); }
        public string Message { get => _message; private set => Set(ref _message, value); }
        public string WeekTitle { get => _weekTitle; private set => Set(ref _weekTitle, value); }
        public string MonthTitle { get => _monthTitle; private set => Set(ref _monthTitle, value); }
        public int View { get => _view; set { if (Set(ref _view, value)) { OnPropertyChanged(nameof(IsList)); OnPropertyChanged(nameof(IsWeek)); OnPropertyChanged(nameof(IsMonth)); OnPropertyChanged(nameof(NotList)); OnPropertyChanged(nameof(NotWeek)); OnPropertyChanged(nameof(NotMonth)); } } }
        public bool IsList => _view == 0; public bool IsWeek => _view == 1; public bool IsMonth => _view == 2; public bool NotList => _view != 0; public bool NotWeek => _view != 1; public bool NotMonth => _view != 2;
        public bool ShowPast { get => _showPast; set { if (Set(ref _showPast, value)) Rebuild(); } }
        public bool AlertEvents { get => _settings.AlertEvents; set { if (_settings.AlertEvents == value) return; _settings.AlertEvents = value; _settings.Save(); OnPropertyChanged(); } }
        public string ListLabel => Loc.T("Elenco", "List"); public string WeekLabel => Loc.T("Settimana", "Week"); public string MonthLabel => Loc.T("Mese", "Month");
        public string RefreshLabel => Loc.T("Aggiorna ora", "Refresh now"); public string ExportLabel => Loc.T("Esporta (.ics)", "Export (.ics)"); public string TodayLabel => Loc.T("Oggi", "Today");
        public string PastLabel => Loc.T("Mostra anche gli ultimi 14 giorni", "Also show the last 14 days"); public string AlertLabel => Loc.T("Avvisami 15 minuti prima di un collegamento o di una serie SSTV (con il programma aperto)", "Warn me 15 minutes before a contact or an SSTV series (while the program is open)");
        public string LinkLabel => Loc.T("Diretta / pagina", "Live stream / page");
        public string Notice => Loc.T("Dati dal calendario pubblico ARISS e dal programma AMSAT. «Completato» significa solo che l'ora è passata: l'esito si sa solo quando AMSAT lo riporta. Le date possono cambiare all'ultimo momento: controlla ariss.org.",
            "Data from the public ARISS calendar and the AMSAT schedule. 'Completed' only means the time has passed: the outcome is known only when AMSAT reports it. Dates can change at the last moment: check ariss.org.");

        /// <summary>True while the tab is on screen: the calendar is downloaded (at most every 6 hours) and the statuses are kept up to date.</summary>
        public bool Active { get => _active; set { if (_active == value) return; _active = value; if (value) { Rebuild(); _ = LoadAsync(false); } } }
        public void Tick() { if (_active) Rebuild(); }

        /// <summary>One sentence on the SSTV series according to the calendar: in progress, the next announced one, or none known. It never claims a transmission the calendar does not list.</summary>
        public string SstvStatusText()
        {
            if (_events.Count == 0) return Loc.T("Calendario non disponibile: non so se una serie SSTV è in corso.", "Calendar not available: I do not know whether an SSTV series is running.");
            var now = DateTime.UtcNow; var sstv = _events.Where(e => e.Kind == IssEventKind.Sstv && !e.Cancelled).OrderBy(e => e.StartUtc).ToList();
            var live = sstv.FirstOrDefault(e => e.StatusAt(now) == IssEventStatus.Live);
            if (live != null) return Loc.T($"Secondo il calendario ARISS una serie SSTV è in corso ({live.Title}) fino al {live.EndUtc.ToLocalTime():ddd d MMM HH:mm} (ora locale), su {(live.FreqText.Length > 0 ? live.FreqText : "frequenza non indicata")}.", $"According to the ARISS calendar an SSTV series is running ({live.Title}) until {live.EndUtc.ToLocalTime():ddd d MMM HH:mm} (local time), on {(live.FreqText.Length > 0 ? live.FreqText : "a frequency not stated")}.");
            var next = sstv.FirstOrDefault(e => e.StartUtc > now);
            return next != null ? Loc.T($"Nessuna serie SSTV in corso. Prossima annunciata: {next.Title}, dal {next.StartUtc.ToLocalTime():ddd d MMM HH:mm} (ora locale).", $"No SSTV series running. Next announced: {next.Title}, from {next.StartUtc.ToLocalTime():ddd d MMM HH:mm} (local time).")
                : Loc.T("Il calendario ARISS non riporta serie SSTV in corso né annunciate.", "The ARISS calendar lists no SSTV series running or announced.");
        }

        private async Task LoadAsync(bool manual)
        {
            if (_busy) return; _busy = true; Message = Loc.T("Aggiorno il calendario…", "Updating the calendar…");
            try { Apply(await IssCalendarService.LoadAsync(manual)); } catch (Exception ex) { Message = Loc.T("Errore nel leggere il calendario: ", "Error reading the calendar: ") + ex.Message; } finally { _busy = false; }
        }

        private void Apply(IssCalendarResult r)
        {
            _result = r; _events = r.Events;
            var data = new IssData<int>(r.Events.Count, "ARISS / AMSAT", r.FetchedUtc, "pubblica", r.Status);
            Status = r.FetchedUtc is { } f ? Loc.T($"{data.StatusText} — scaricato il {f.ToLocalTime():d MMM yyyy HH:mm} (ora locale) · {r.Events.Count} eventi in memoria", $"{data.StatusText} — downloaded {f.ToLocalTime():d MMM yyyy HH:mm} (local time) · {r.Events.Count} events stored") : data.StatusText;
            Message = r.Message; Rebuild();
        }

        private static DateTime Monday(DateTime d) => d.AddDays(-(((int)d.DayOfWeek + 6) % 7));
        private void Shift(int dir) { if (_view == 1) _weekStart = _weekStart.AddDays(7 * dir); else _monthStart = _monthStart.AddMonths(dir); Rebuild(); }

        private static string KindText(IssEventKind k) => k switch { IssEventKind.SchoolContact => Loc.T("Collegamento ARISS con una scuola", "ARISS school contact"), IssEventKind.Sstv => Loc.T("Serie SSTV", "SSTV series"), IssEventKind.HamTv => "Ham TV", _ => Loc.T("Altro", "Other") };
        private static (string Text, string Color) StatusOf(IssEvent e, DateTime now)
        {
            var st = e.StatusAt(now); var outcome = e.Outcome == "successful" ? Loc.T(" · contatto riuscito", " · contact successful") : e.Outcome == "unsuccessful" ? Loc.T(" · contatto non riuscito", " · contact not successful") : "";
            return st switch
            {
                IssEventStatus.Scheduled => (Loc.T("Programmato", "Scheduled"), "#4FC3F7"), IssEventStatus.Live => (Loc.T("In corso", "In progress"), "#81C784"),
                IssEventStatus.Cancelled => (Loc.T("Cancellato", "Cancelled"), "#E57373"), _ => (Loc.T("Completato", "Completed") + outcome, "#9AA4B2"),
            };
        }

        private IssEventRow ToRow(IssEvent e, DateTime now)
        {
            var (st, col) = StatusOf(e, now); var ls = e.StartUtc.ToLocalTime(); var multi = (e.EndUtc - e.StartUtc).TotalHours > 24;
            var tbd = e.FreqText.Contains("TBD", StringComparison.OrdinalIgnoreCase) || e.FreqText.Contains("70cm", StringComparison.OrdinalIgnoreCase) && e.Mhz == null;
            var freq = tbd ? (e.FreqText.Contains("70", StringComparison.Ordinal) ? Loc.T("banda 70 cm, frequenza da definire", "70 cm band, frequency to be defined") : Loc.T("frequenza da definire", "frequency to be defined"))
                : (e.FreqText.Length > 0 ? e.FreqText : Loc.T("frequenza non indicata", "frequency not stated")) + (e.Mode.Length > 0 && !e.FreqText.Contains(e.Mode, StringComparison.OrdinalIgnoreCase) ? " " + e.Mode : "");
            var call = e.IssCallsign == "TBD" ? Loc.T("nominativo ISS da definire", "ISS callsign to be defined") : e.IssCallsign;
            return new IssEventRow
            {
                When = ls.ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture), Utc = Loc.T($"{e.StartUtc:HH:mm} UTC", $"{e.StartUtc:HH:mm} UTC") + (multi ? Loc.T($" → {e.EndUtc:d MMM HH:mm} UTC", $" → {e.EndUtc:d MMM HH:mm} UTC") : ""),
                Duration = multi ? Loc.T($"{(e.EndUtc - e.StartUtc).TotalDays:0.#} giorni", $"{(e.EndUtc - e.StartUtc).TotalDays:0.#} days") : Loc.T($"circa {e.Duration.TotalMinutes:0} min", $"about {e.Duration.TotalMinutes:0} min"),
                Kind = KindText(e.Kind), Title = e.Title, Station = string.Join(" · ", new[] { call, e.Crew }.Where(x => x.Length > 0)),
                Place = e.Place, Via = e.Telebridge.Length > 0 ? Loc.T("telebridge via " + e.Telebridge, "telebridge via " + e.Telebridge) : e.Kind == IssEventKind.SchoolContact ? Loc.T("collegamento diretto", "direct contact") : "",
                Freq = freq, Description = e.Description, Status = st, StatusColor = col, Link = e.Webstream,
                Source = Loc.T("Fonte: ", "Source: ") + e.Sources + (e.Language.Length > 0 ? " · " + e.Language : "") + (e.Mentor.Length > 0 ? " · mentor " + e.Mentor : ""),
            };
        }

        private IssChip Chip(IssEvent e, DateTime now, bool multi, DateTime day)
        {
            var (st, col) = StatusOf(e, now); var title = e.Kind == IssEventKind.Sstv ? "SSTV" : e.Title;
            return new IssChip { Text = multi ? "↔ " + title : $"{e.StartUtc.ToLocalTime():HH:mm} {title}", Color = col, Tip = $"{ToRow(e, now).When} · {KindText(e.Kind)} · {title}\n{e.IssCallsign} {e.FreqText}\n{st}" };
        }

        private void Rebuild()
        {
            var now = DateTime.UtcNow; var local = DateTime.Now.Date;
            Rows.Clear();
            var from = _showPast ? now.AddDays(-14) : now; var to = now.AddDays(90);
            foreach (var e in _events.Where(e => e.EndUtc >= from && e.StartUtc <= to).OrderBy(e => e.StartUtc)) Rows.Add(ToRow(e, now));
            if (Rows.Count == 0) Message = _result is { Status: IssStatus.Unavailable } ? _result.Message : Loc.T("Nessun evento confermato nel periodo: il calendario può non essere aggiornato o non ci sono collegamenti annunciati.", "No confirmed event in the period: the calendar may not be up to date or there are no announced contacts.");
            WeekDays.Clear(); MonthDays.Clear();
            WeekTitle = $"{_weekStart:d MMM} – {_weekStart.AddDays(6):d MMM yyyy}"; MonthTitle = _monthStart.ToString("MMMM yyyy", CultureInfo.CurrentCulture);
            for (var i = 0; i < 7; i++) WeekDays.Add(Cell(_weekStart.AddDays(i), local, now, false, 50, true));
            var gridStart = Monday(_monthStart); for (var i = 0; i < 42; i++) MonthDays.Add(Cell(gridStart.AddDays(i), local, now, _monthStart.Month != gridStart.AddDays(i).Month, 3, false));
        }

        private IssDayCell Cell(DateTime day, DateTime today, DateTime now, bool outside, int max, bool week)
        {
            var next = day.AddDays(1); var evs = _events.Where(e => e.StartUtc.ToLocalTime() < next && e.EndUtc.ToLocalTime() > day).OrderBy(e => e.StartUtc).ToList();
            var chips = evs.Take(max).Select(e => Chip(e, now, (e.EndUtc - e.StartUtc).TotalHours > 24, day)).ToList();
            return new IssDayCell { Header = week ? day.ToString("ddd d", CultureInfo.CurrentCulture) : day.Day.ToString(CultureInfo.CurrentCulture), InMonth = !outside, IsToday = day == today, Chips = chips, More = evs.Count > max ? $"+{evs.Count - max}" : "" };
        }

        private void Export()
        {
            try
            {
                var upcoming = _events.Where(e => e.EndUtc >= DateTime.UtcNow.AddDays(-1)).ToList();
                if (upcoming.Count == 0) { Message = Loc.T("Nessun evento da esportare.", "No event to export."); return; }
                var dlg = new Microsoft.Win32.SaveFileDialog { FileName = "ISS_eventi_radio.ics", Filter = "iCalendar (*.ics)|*.ics" }; if (dlg.ShowDialog() != true) return;
                File.WriteAllText(dlg.FileName, IssCalendarExport.ToIcs(upcoming)); Message = Loc.T($"Esportati {upcoming.Count} eventi in {Path.GetFileName(dlg.FileName)}.", $"Exported {upcoming.Count} events to {Path.GetFileName(dlg.FileName)}.");
            }
            catch (Exception ex) { Message = Loc.T("Esportazione non riuscita: ", "Export failed: ") + ex.Message; }
        }

        private void OpenLink(object? o)
        {
            if (o is not IssEventRow r || !Uri.IsWellFormedUriString(r.Link, UriKind.Absolute)) return;
            try { Process.Start(new ProcessStartInfo(r.Link) { UseShellExecute = true }); } catch (Exception) { }
        }
    }
}
