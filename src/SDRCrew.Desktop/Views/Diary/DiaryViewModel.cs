using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Services.Diary;

namespace SDRCrew.Desktop.Views.Diary
{
    public sealed record DiaryRow(string Time, string Kind, string Title, string Text, string Frequency);
    public sealed record DiagnosticRow(string Icon, string Text);
    public sealed record DiaryPeriod(string Label, TimeSpan Span);

    public sealed class DiaryViewModel : ObservableObject
    {
        private readonly DispatcherTimer _timer;
        private bool _dirty = true;
        private DiaryPeriod _period;
        private string _kind, _text = "", _summary = "";
        private List<DiaryEntry> _all = new();

        public ObservableCollection<DiaryRow> Rows { get; } = new();
        public IReadOnlyList<DiaryPeriod> Periods { get; }
        public ObservableCollection<string> Kinds { get; } = new();
        public ICommand RefreshCommand { get; }
        public ICommand ExportCommand { get; }
        public ICommand OpenFolderCommand { get; }
        public ICommand DiagnoseCommand { get; }
        public ObservableCollection<DiagnosticRow> Findings { get; } = new();
        private bool _diagnosing, _hasFindings;
        public bool HasFindings { get => _hasFindings; private set => Set(ref _hasFindings, value); }
        public string DiagnoseText => _diagnosing ? Loc.T("Controllo…", "Checking…") : Loc.T("Perché non sento nulla?", "Why can I hear nothing?");
        public string DiagnoseTitle => Loc.T("PERCHÉ NON SENTO NULLA?", "WHY CAN I HEAR NOTHING?");

        public string Title => Loc.T("Diario", "Diary");
        public string Subtitle => Loc.T("Riepilogo di ciò che è stato ricevuto: emergenze, radiosonde, satelliti, voce, navi e stazioni nuove", "A summary of what was received: emergencies, radiosondes, satellites, voice, new vessels and stations");
        public string PeriodText => Loc.T("Periodo", "Period");
        public string KindText => Loc.T("Tipo", "Type");
        public string SearchText => Loc.T("Cerca nel testo", "Search the text");
        public string ExportText => Loc.T("Esporta CSV…", "Export CSV…");
        public string FolderText => Loc.T("Apri la cartella", "Open the folder");
        public string SummaryTitle => Loc.T("RIEPILOGO", "SUMMARY");
        public string EventsTitle => Loc.T("EVENTI", "EVENTS");
        public string Note => Loc.T("Il diario resta sul tuo computer. Si riempie da solo mentre le schede ricevono; non serve alcun servizio esterno.", "The diary stays on your computer. It fills by itself while the tabs are receiving; no outside service is involved.");
        private string AnyKind => Loc.T("(tutti)", "(all)");

        public DiaryViewModel()
        {
            Periods = new[]
            {
                new DiaryPeriod(Loc.T("Ultime 24 ore", "Last 24 hours"), TimeSpan.FromHours(24)),
                new DiaryPeriod(Loc.T("Ultimi 7 giorni", "Last 7 days"), TimeSpan.FromDays(7)),
                new DiaryPeriod(Loc.T("Ultimi 30 giorni", "Last 30 days"), TimeSpan.FromDays(30)),
                new DiaryPeriod(Loc.T("Tutto", "Everything"), TimeSpan.FromDays(3650)),
            };
            _period = Periods[0];
            Kinds.Add(AnyKind); foreach (var k in DiaryKind.All) Kinds.Add(DiaryKind.Label(k));
            _kind = AnyKind;
            RefreshCommand = new RelayCommand(Reload);
            DiagnoseCommand = new RelayCommand(async () => await DiagnoseAsync(), () => !_diagnosing);
            ExportCommand = new RelayCommand(Export);
            OpenFolderCommand = new RelayCommand(() => { try { Directory.CreateDirectory(SDRCrew.Web.Services.Diary.Diary.Folder); System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(SDRCrew.Web.Services.Diary.Diary.Folder) { UseShellExecute = true }); } catch { } });
            SDRCrew.Web.Services.Diary.Diary.Added += _ => _dirty = true;
            _timer = new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background, (_, __) => { if (_dirty) Reload(); }, Application.Current.Dispatcher);
            _timer.Start();
            Reload();
        }

        public DiaryPeriod Period { get => _period; set { if (Set(ref _period, value)) Reload(); } }
        public string Kind { get => _kind; set { if (Set(ref _kind, value)) Filter(); } }
        public string Text { get => _text; set { if (Set(ref _text, value)) Filter(); } }
        public string Summary { get => _summary; private set => Set(ref _summary, value); }

        private async System.Threading.Tasks.Task DiagnoseAsync()
        {
            _diagnosing = true; OnPropertyChanged(nameof(DiagnoseText));
            try
            {
                var sp = App.Services;
                var list = await ListeningDiagnostics.RunAsync(
                    Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<SDRCrew.Web.Services.ModuleManager>(sp),
                    Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<SDRCrew.Web.Services.DeviceEnumerator>(sp));
                Findings.Clear();
                foreach (var x in list) Findings.Add(new DiagnosticRow(x.Level switch { "bad" => "⛔", "warn" => "⚠", "ok" => "✔", _ => "ℹ" }, x.Text));
                HasFindings = Findings.Count > 0;
            }
            catch (Exception ex) { Findings.Clear(); Findings.Add(new DiagnosticRow("⚠", ex.Message)); HasFindings = true; }
            finally { _diagnosing = false; OnPropertyChanged(nameof(DiagnoseText)); }
        }

        private void Reload()
        {
            _dirty = false;
            _all = SDRCrew.Web.Services.Diary.Diary.Read(DateTime.UtcNow - _period.Span);
            Summary = DiarySummary.Build(_all, _period.Label);
            Filter();
        }

        private void Filter()
        {
            string? kind = _kind == AnyKind ? null : DiaryKind.All.FirstOrDefault(k => DiaryKind.Label(k) == _kind);
            var q = _all.Where(e => (kind == null || e.Kind == kind) && (_text.Length == 0 || e.Title.Contains(_text, StringComparison.OrdinalIgnoreCase) || e.Text.Contains(_text, StringComparison.OrdinalIgnoreCase)))
                        .OrderByDescending(e => e.UtcTime).Take(1000);
            Rows.Clear();
            foreach (var e in q)
                Rows.Add(new DiaryRow(e.UtcTime.ToLocalTime().ToString("dd/MM HH:mm:ss", CultureInfo.InvariantCulture), DiaryKind.Label(e.Kind), e.Title, e.Text,
                    e.FrequencyHz > 0 ? (e.FrequencyHz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture) + " MHz" : ""));
        }

        private void Export()
        {
            var dlg = new SaveFileDialog { Filter = "CSV|*.csv", FileName = "diario-" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".csv" };
            if (dlg.ShowDialog() != true) return;
            string Q(string v) => "\"" + v.Replace("\"", "\"\"") + "\"";
            var sb = new StringBuilder("time_utc,type,title,text,frequency_hz\r\n");
            foreach (var e in _all) sb.Append(string.Join(",", Q(e.UtcTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)), Q(e.Kind), Q(e.Title), Q(e.Text), e.FrequencyHz.ToString(CultureInfo.InvariantCulture))).Append("\r\n");
            File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
        }
    }
}
