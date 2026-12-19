using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services;
using Tempo.Services.Optimization.Boot;

namespace Tempo.ViewModels
{
    public enum BootFilter
    {
        All,
        NonMicrosoft,
        Unsigned,
        Orphan,
        Disabled
    }

    public sealed class BootEntryRow : INotifyPropertyChanged
    {
        private bool _desiredEnabled;

        public BootEntryRow(BootEntry entry)
        {
            Entry = entry;
            _desiredEnabled = entry.IsEnabled;
        }

        public BootEntry Entry { get; }
        public string Name => Entry.Name;
        public string Command => Entry.Command;
        public string SourceLabel => Entry.Source + " · " + Entry.Scope
            + (Entry.View.Length > 0 ? " · " + Entry.View : string.Empty);
        public string PublisherLabel =>
            (Entry.Publisher.Publisher ?? Entry.Publisher.Status.ToString())
            + " · " + Entry.Publisher.Status;
        public string ClassificationLabel => Entry.Classification.ToString();
        public string ReasonLabel => LocalizationManager.GetString(
            Entry.ClassificationReason, Entry.ClassificationReason);
        public bool CanToggle => Entry.CanToggle;
        public bool IsChanged => DesiredEnabled != Entry.IsEnabled;

        public bool DesiredEnabled
        {
            get => _desiredEnabled;
            set
            {
                if (!CanToggle || _desiredEnabled == value)
                    return;
                _desiredEnabled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsChanged));
                Changed?.Invoke();
            }
        }

        public event Action? Changed;
        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(
            [CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(name));
    }

    /// <summary>Deep Boot Inspector presentation: lazy scan, filters,
    /// multi-select toggles with a preview before anything applies.
    /// Independent UserControl host so Slice 11 can move it.</summary>
    public sealed class BootInspectorViewModel : INotifyPropertyChanged
    {
        private readonly BootInspector _inspector;
        private readonly BootToggleService _toggle;
        private readonly List<BootEntryRow> _allRows
            = new List<BootEntryRow>();
        private CancellationTokenSource? _scanCts;
        private bool _isLoaded;
        private bool _isBusy;
        private string _statusText = string.Empty;
        private BootFilter _filter = BootFilter.All;
        private string _search = string.Empty;

        public BootInspectorViewModel(BootInspector? inspector = null,
            BootToggleService? toggle = null)
        {
            _inspector = inspector ?? new BootInspector();
            _toggle = toggle ?? new BootToggleService();
        }

        public ObservableCollection<BootEntryRow> Rows { get; }
            = new ObservableCollection<BootEntryRow>();

        public bool IsBusy
        {
            get => _isBusy;
            private set { _isBusy = value; OnPropertyChanged(); }
        }

        public string StatusText
        {
            get => _statusText;
            private set { _statusText = value; OnPropertyChanged(); }
        }

        public int ChangedCount => _allRows.Count(r => r.IsChanged);
        public bool HasChanges => ChangedCount > 0;

        public BootFilter Filter
        {
            get => _filter;
            set { _filter = value; OnPropertyChanged(); ApplyFilter(); }
        }

        public string Search
        {
            get => _search;
            set { _search = value ?? string.Empty; OnPropertyChanged(); ApplyFilter(); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public async Task EnsureLoadedAsync()
        {
            if (_isLoaded || _isBusy)
                return;
            await ScanAsync().ConfigureAwait(false);
        }

        public async Task ScanAsync()
        {
            if (_isBusy)
                return;
            IsBusy = true;
            _scanCts = new CancellationTokenSource();
            try
            {
                var result = await _inspector.ScanAsync(_scanCts.Token)
                    .ConfigureAwait(false);
                _allRows.Clear();
                foreach (var entry in result.Entries)
                {
                    var row = new BootEntryRow(entry);
                    row.Changed += NotifyChanges;
                    _allRows.Add(row);
                }
                _isLoaded = true;
                StatusText = result.IsPartial
                    ? LocalizationManager.GetString("BootScanPartial",
                        "Partial results: some sources could not be read.")
                    : string.Format(LocalizationManager.GetString(
                        "BootScanCountFormat", "{0} boot entries"), _allRows.Count);
                ApplyFilter();
                NotifyChanges();
            }
            catch (OperationCanceledException)
            {
                StatusText = LocalizationManager.GetString(
                    "BootScanCancelled", "Scan cancelled.");
            }
            finally
            {
                IsBusy = false;
                _scanCts?.Dispose();
                _scanCts = null;
            }
        }

        public void CancelScan() => _scanCts?.Cancel();

        public BootPreview BuildPreview()
            => _toggle.Preview(_allRows.Where(r => r.IsChanged)
                .Select(r => new BootToggleChange(r.Entry, r.DesiredEnabled))
                .ToList());

        public async Task<BootApplyResult> ApplyAsync()
        {
            var changes = _allRows.Where(r => r.IsChanged)
                .Select(r => new BootToggleChange(r.Entry, r.DesiredEnabled))
                .ToList();
            IsBusy = true;
            try
            {
                var result = await _toggle.ApplyAsync(changes)
                    .ConfigureAwait(false);
                StatusText = result.Status.ToString()
                    + (result.Error == null ? string.Empty : ": " + result.Error);
                return result;
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void ApplyFilter()
        {
            Rows.Clear();
            foreach (var row in _allRows.Where(Matches))
                Rows.Add(row);
        }

        private bool Matches(BootEntryRow row)
        {
            var entry = row.Entry;
            bool filterOk = _filter switch
            {
                BootFilter.NonMicrosoft =>
                    entry.Publisher.Status
                        != BootSignatureStatus.SignedMicrosoft
                    && !BootClassifier.IsMicrosoftTaskPath(entry.Key),
                BootFilter.Unsigned =>
                    entry.Publisher.Status == BootSignatureStatus.Unsigned
                    || entry.Publisher.Status
                        == BootSignatureStatus.InvalidSignature,
                BootFilter.Orphan => entry.IsOrphan,
                BootFilter.Disabled => !entry.IsEnabled,
                _ => true
            };
            if (!filterOk)
                return false;
            if (_search.Length == 0)
                return true;
            return entry.Name.Contains(_search,
                    StringComparison.OrdinalIgnoreCase)
                || entry.Command.Contains(_search,
                    StringComparison.OrdinalIgnoreCase)
                || (entry.Publisher.Publisher?.Contains(_search,
                    StringComparison.OrdinalIgnoreCase) ?? false);
        }

        private void NotifyChanges()
        {
            OnPropertyChanged(nameof(ChangedCount));
            OnPropertyChanged(nameof(HasChanges));
        }

        private void OnPropertyChanged(
            [CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(name));
    }
}
