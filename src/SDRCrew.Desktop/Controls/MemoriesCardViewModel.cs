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

        // ticked in selection mode, for deleting several memories at once
        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set { if (Set(ref _isSelected, value)) _owner.SelectionChanged(); }
        }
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
        private readonly Func<bool>? _getDigital;
        private readonly Action<bool>? _setDigital;
        private bool _selectMode;
        private string _search = "";

        public MemoriesCardViewModel(Func<long> getFrequencyHz, Action<long> setFrequencyHz, Func<DemodMode> getMode, Action<DemodMode> setMode,
            string? tag = null, Func<string?>? suggestName = null, Func<bool>? getDigital = null, Action<bool>? setDigital = null)
        {
            _tag = tag;
            _getDigital = getDigital;
            _setDigital = setDigital;
            _suggestName = suggestName;
            _getFrequencyHz = getFrequencyHz;
            _setFrequencyHz = setFrequencyHz;
            _getMode = getMode;
            _setMode = setMode;

            AddCommand = new RelayCommand(AddCurrent);
            ToggleSelectCommand = new RelayCommand(() => SelectMode = !SelectMode);
            SelectAllCommand = new RelayCommand(() =>
            {
                var all = RowsView.Cast<MemoryRow>().ToList();
                var on = !all.All(r => r.IsSelected);      // everything ticked already: clear, otherwise tick all the visible ones
                foreach (var r in all) r.IsSelected = on;
            });
            DeleteSelectedCommand = new RelayCommand(DeleteSelected);
            RowsView = new ListCollectionView(Rows);
            RowsView.Filter = FilterRow;

            foreach (var dto in _store.LoadMemories().OrderBy(d => d.Number)) AddRow(dto);
        }

        public ObservableCollection<MemoryRow> Rows { get; } = new();
        public ListCollectionView RowsView { get; }
        public ICommand AddCommand { get; }
        public ICommand ToggleSelectCommand { get; }
        public ICommand SelectAllCommand { get; }
        public ICommand DeleteSelectedCommand { get; }

        public bool SelectMode
        {
            get => _selectMode;
            private set
            {
                if (!Set(ref _selectMode, value)) return;
                if (!value) foreach (var r in Rows) r.IsSelected = false;
                OnPropertyChanged(nameof(SelectButtonText));
            }
        }
        public string SelectButtonText => _selectMode ? SDRCrew.Desktop.Resources.Strings.Common_MemoriesDone : SDRCrew.Desktop.Resources.Strings.Common_MemoriesSelect;
        public int SelectedCount => Rows.Count(r => r.IsSelected);
        public string DeleteSelectedText => string.Format(CultureInfo.CurrentCulture, SDRCrew.Desktop.Resources.Strings.Common_MemoriesDeleteSelected, SelectedCount);
        public bool HasSelection => SelectedCount > 0;

        internal void SelectionChanged()
        {
            OnPropertyChanged(nameof(SelectedCount)); OnPropertyChanged(nameof(DeleteSelectedText)); OnPropertyChanged(nameof(HasSelection));
        }

        private void DeleteSelected()
        {
            var chosen = Rows.Where(r => r.IsSelected).ToList();
            if (chosen.Count == 0) return;
            var ask = System.Windows.MessageBox.Show(string.Format(CultureInfo.CurrentCulture, SDRCrew.Desktop.Resources.Strings.Common_MemoriesDeleteConfirm, chosen.Count),
                SDRCrew.Desktop.Resources.Strings.Common_MemoriesSection, System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
            if (ask != System.Windows.MessageBoxResult.Yes) return;
            foreach (var r in chosen) Rows.Remove(r);
            Save();
            OnPropertyChanged(nameof(IsEmpty));
            SelectMode = false;
            SelectionChanged();
        }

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
                // a host with digital voice follows the memory: DIG on for a DIG memory, off for a plain one
                // (last, so the digital decoder starts on the final frequency)
                _setDigital?.Invoke(dto.Group == MemoryRow.DigitalTag);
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
                Group = _tag ?? (_getDigital?.Invoke() == true ? MemoryRow.DigitalTag : ""),
            };
            AddRow(dto);
            Save();
            OnPropertyChanged(nameof(IsEmpty));
        }

        internal void Save() => _store.SaveMemories(Rows.Select(r => r.Dto).OrderBy(d => d.Number).ToList());
    }
}
