using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Windows.Data;
using System.Windows.Input;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Desktop.Views.Scanner;
using SDRCrew.Web.Models;

namespace SDRCrew.Desktop.Controls
{
    // One saved memory, shown in the compact "MEMORIE" card every receive tab can embed. Backed by the
    // same scanner_memories.json used by the Scanner tab's own full editor, so a memory saved from here
    // (or there) is immediately available everywhere else.
    public class MemoryRow : ObservableObject
    {
        private readonly MemoriesCardViewModel _owner;
        internal readonly MemoryDto Dto;

        public MemoryRow(MemoriesCardViewModel owner, MemoryDto dto, ICommand recallCommand)
        {
            _owner = owner;
            Dto = dto;
            RecallCommand = recallCommand;
        }

        public int Number => Dto.Number;

        public string Name
        {
            get => Dto.Name;
            set
            {
                var v = value ?? "";
                if (Dto.Name == v) return;
                Dto.Name = v;
                OnPropertyChanged();
                _owner.Save();
            }
        }

        // Memories saved from the DMR/D-STAR/C4FM tab carry the group "DIG" so they stand out in every tab's list.
        public const string DigitalTag = "DIG";
        public bool IsDigital => Dto.Group == DigitalTag;
        public string Detail => IsDigital
            ? $"{Dto.FrequencyMHz.ToString("0.0000", CultureInfo.InvariantCulture)} MHz"
            : $"{Dto.FrequencyMHz.ToString("0.0000", CultureInfo.InvariantCulture)} MHz · {Dto.Mode.ToString().ToUpperInvariant()}";

        public ICommand RecallCommand { get; }
    }

    public class MemoriesCardViewModel : ObservableObject
    {
        private readonly ScannerStore _store = new();
        private readonly Func<long> _getFrequencyHz;
        private readonly Action<long> _setFrequencyHz;
        private readonly Func<DemodMode> _getMode;
        private readonly Action<DemodMode> _setMode;
        private readonly string? _tag;
        private readonly Func<string?>? _suggestName;
        private string _search = "";

        public MemoriesCardViewModel(Func<long> getFrequencyHz, Action<long> setFrequencyHz, Func<DemodMode> getMode, Action<DemodMode> setMode,
            string? tag = null, Func<string?>? suggestName = null)
        {
            _tag = tag;
            _suggestName = suggestName;
            _getFrequencyHz = getFrequencyHz;
            _setFrequencyHz = setFrequencyHz;
            _getMode = getMode;
            _setMode = setMode;

            AddCommand = new RelayCommand(AddCurrent);
            RowsView = new ListCollectionView(Rows);
            RowsView.Filter = FilterRow;

            foreach (var dto in _store.LoadMemories().OrderBy(d => d.Number)) AddRow(dto);
        }

        public ObservableCollection<MemoryRow> Rows { get; } = new();
        public ListCollectionView RowsView { get; }
        public ICommand AddCommand { get; }

        public string Search
        {
            get => _search;
            set { if (Set(ref _search, value ?? "")) RowsView.Refresh(); }
        }

        public bool IsEmpty => Rows.Count == 0;

        private bool FilterRow(object o)
        {
            if (_search.Length == 0) return true;
            var r = (MemoryRow)o;
            var q = _search.Trim();
            return r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || r.Detail.Contains(q, StringComparison.OrdinalIgnoreCase)
                   || (r.IsDigital && MemoryRow.DigitalTag.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        private void AddRow(MemoryDto dto)
        {
            var recall = new RelayCommand(() =>
            {
                // mode first: some hosts retune as a side effect of setting the frequency, reading
                // whatever mode is already selected at that point.
                _setMode(dto.Mode);
                _setFrequencyHz((long)Math.Round(dto.FrequencyMHz * 1e6));
            });
            Rows.Add(new MemoryRow(this, dto, recall));
        }

        private void AddCurrent()
        {
            var used = Rows.Select(r => r.Number).ToHashSet();
            var number = Enumerable.Range(1, 1000).FirstOrDefault(n => !used.Contains(n));
            if (number == 0) return; // all 1000 slots are used

            var freqMHz = _getFrequencyHz() / 1e6;
            var dto = new MemoryDto
            {
                Number = number,
                Name = _suggestName?.Invoke() is { Length: > 0 } suggested ? suggested : string.Format(CultureInfo.InvariantCulture, "{0:0.0000} MHz", freqMHz),
                FrequencyMHz = freqMHz,
                Mode = _getMode(),
                Group = _tag ?? "",
            };
            AddRow(dto);
            Save();
            OnPropertyChanged(nameof(IsEmpty));
        }

        internal void Save() => _store.SaveMemories(Rows.Select(r => r.Dto).OrderBy(d => d.Number).ToList());
    }
}
