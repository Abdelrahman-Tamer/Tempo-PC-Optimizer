using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Tempo.Services;
using Tempo.Services.Optimization.AppSleep;
using Tempo.Services.Optimization.Cleaner;
using Tempo.Services.Optimization.Profiles;
using Tempo.Services.Optimization.SmartCare;

namespace Tempo.ViewModels
{
    public sealed class SmartCareRow : INotifyPropertyChanged
    {
        private bool _isSelected;
        private readonly Action? _selectionChanged;

        public SmartCareRow(string key, string title, string group,
            bool canSelect, Action? selectionChanged = null)
        {
            Key = key;
            Title = title;
            Group = group;
            CanSelect = canSelect;
            _selectionChanged = selectionChanged;
        }

        public string Key { get; }
        public string Title { get; }
        public string Group { get; }
        public bool CanSelect { get; }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                OnPropertyChanged();
                _selectionChanged?.Invoke();
            }
        }

        internal void SetSelectedSilently(bool value)
        {
            _isSelected = value && CanSelect;
            OnPropertyChanged(nameof(IsSelected));
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(
            [CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(name));
    }

    public sealed class SleepRow : INotifyPropertyChanged
    {
        public SleepRow(SleepCandidate candidate, bool isSleeping)
        {
            Candidate = candidate;
            IsSleeping = isSleeping;
        }

        public SleepCandidate Candidate { get; }
        public bool IsSleeping { get; }
        public string Title => Candidate.Identity.Name + " (PID "
            + Candidate.Identity.Pid + ")";
        public string Detail => Candidate.CanSleep
            ? (IsSleeping ? "Sleeping (EcoQoS + BelowNormal)"
                : "Eligible background app")
            : Candidate.Reason;
        public string ActionText => IsSleeping ? "Wake" : "Sleep";
        public bool CanAct => Candidate.CanSleep;

        public event PropertyChangedEventHandler? PropertyChanged;
        internal void RaiseAll()
            => PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(null));
    }

    /// <summary>Smart Care + App Sleep + maintenance presentation.
    /// Selection changes invalidate the preview. Continuations
    /// return to the WPF UI thread: no background-context capture
    /// anywhere in this ViewModel.</summary>
    public sealed class SmartCareViewModel : INotifyPropertyChanged
    {
        private readonly SmartCareExecutor _executor;
        private readonly AppSleepService _sleep;
        private readonly MaintenanceTaskService _maintenance;
        private SmartCareScan? _scan;
        private SmartCarePreview? _preview;
        private bool _isBusy;
        private string _statusText = string.Empty;
        private string _previewText = string.Empty;
        private string _bootText = string.Empty;
        private string _maintenanceText = string.Empty;

        public SmartCareViewModel(SmartCareExecutor? executor = null,
            AppSleepService? sleep = null,
            MaintenanceTaskService? maintenance = null)
        {
            _executor = executor ?? new SmartCareExecutor();
            _sleep = sleep ?? new AppSleepService();
            _maintenance = maintenance ?? new MaintenanceTaskService();
        }

        public ObservableCollection<SmartCareRow> Rows { get; }
            = new ObservableCollection<SmartCareRow>();
        public ObservableCollection<SleepRow> SleepRows { get; }
            = new ObservableCollection<SleepRow>();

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

        public string PreviewText
        {
            get => _previewText;
            private set { _previewText = value; OnPropertyChanged(); }
        }

        public string BootText
        {
            get => _bootText;
            private set { _bootText = value; OnPropertyChanged(); }
        }

        public string MaintenanceText
        {
            get => _maintenanceText;
            private set
            {
                _maintenanceText = value;
                OnPropertyChanged();
            }
        }

        public bool HasPreview => _preview != null && !_preview.IsEmpty;
        public string SpaceSummary { get; private set; } = string.Empty;
        public string StartupSummary { get; private set; } = string.Empty;
        public string PrivacySummary { get; private set; } = string.Empty;
        private void SetSummaries(string space, string startup, string privacy)
        {
            SpaceSummary = space; StartupSummary = startup; PrivacySummary = privacy;
            OnPropertyChanged(nameof(SpaceSummary));
            OnPropertyChanged(nameof(StartupSummary));
            OnPropertyChanged(nameof(PrivacySummary));
        }
        private static string FormatBytes(long bytes)
        {
            if (bytes <= 0) return LocalizationManager.GetString(
                "HomeNoSpace", "No extra space found");
            string[] units = { "B", "KB", "MB", "GB" };
            double value = bytes; int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            { value /= 1024; unit++; }
            return value.ToString("0.#") + " " + units[unit];
        }

        private void InvalidatePreview()
        {
            if (_preview == null) return;
            _preview = null;
            PreviewText = string.Empty;
            OnPropertyChanged(nameof(HasPreview));
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(
            [CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(name));

        public async Task RefreshAsync()
        {
            if (_isBusy) return;
            IsBusy = true;
            try
            {
                _scan = await _executor.ScanAsync();
                Rows.Clear();
                var defaults = new HashSet<string>(
                    _executor.DefaultCleanerKeys()
                        .Concat(_executor.DefaultProfileKeys(
                            _scan.Profile)),
                    StringComparer.Ordinal);
                foreach (var category in _executor.Catalog.Categories)
                {
                    if (category.Id
                        == CleanerCategoryId.DismComponentCleanup)
                        continue; // DISM stays in Smart Cleaner
                    var row = new SmartCareRow(
                        SmartCareExecutor.CleanerKey(category.Id),
                        LocalizationManager.GetString(
                            category.TitleKey, category.Id.ToString()),
                        LocalizationManager.GetString(
                            category.IsOptIn
                                ? "SmartCareGroupOptIn"
                                : "SmartCareGroupSafe",
                            category.IsOptIn ? "Opt-in" : "Safe"),
                        canSelect: true, InvalidatePreview);
                    row.SetSelectedSilently(
                        defaults.Contains(row.Key));
                    Rows.Add(row);
                }
                foreach (var state in _scan.Profile.Services)
                {
                    var row = new SmartCareRow(
                        ProfileExecutor.ServiceKey(
                            state.Service.Name),
                        LocalizationManager.GetString(
                            state.Service.TitleKey,
                            state.Service.Name),
                        LocalizationManager.GetString(
                            "SmartCareGroupBalanced", "Balanced"),
                        state.CanApply, InvalidatePreview);
                    row.SetSelectedSilently(
                        defaults.Contains(row.Key));
                    Rows.Add(row);
                }
                foreach (var state in _scan.Profile.Tweaks)
                {
                    var row = new SmartCareRow(
                        ProfileExecutor.PrivacyKey(state.Tweak.Id),
                        LocalizationManager.GetString(
                            state.Tweak.TitleKey, state.Tweak.Id),
                        LocalizationManager.GetString(
                            "SmartCareGroupBalanced", "Balanced"),
                        state.CanApply, InvalidatePreview);
                    row.SetSelectedSilently(
                        defaults.Contains(row.Key));
                    Rows.Add(row);
                }
                InvalidatePreview();
                SetSummaries(
                    LocalizationManager.GetString("HomeBeforeScan",
                        "Run the scan to see results here"),
                    _scan.Boot.ReviewableCount + " " +
                        LocalizationManager.GetString("HomeItems",
                            "items to review"),
                    LocalizationManager.GetString("HomeBeforeScan",
                        "Run the scan to see results here"));
                BootText = _scan.Boot.Error != null
                    ? LocalizationManager.GetString(
                        "SmartCareBootError",
                        "Boot summary unavailable")
                      + ": " + _scan.Boot.Error
                    : string.Format(LocalizationManager.GetString(
                        "SmartCareBootSummary",
                        "Boot: {0} enabled item(s) you can review "
                        + "in Deep Boot Inspector (read-only here), "
                        + "{1} protected."),
                        _scan.Boot.ReviewableCount,
                        _scan.Boot.ProtectedCount);
                RefreshSleepRows();
                RefreshMaintenanceText();
                StatusText = LocalizationManager.GetString(
                    "SmartCareReady",
                    "Safe defaults selected (cleaner + Balanced). "
                    + "Preview the exact diff before applying.");
            }
            finally { IsBusy = false; }
        }

        public async Task BuildPreviewAsync()
        {
            if (_scan == null || _isBusy) return;
            IsBusy = true;
            try
            {
                var selected = Rows
                    .Where(r => r.IsSelected && r.CanSelect)
                    .Select(r => r.Key).ToList();
                _preview = await _executor.PreviewAsync(_scan,
                    selected);
                var lines = new List<string>(_preview.Lines);
                if (_preview.HasSystem)
                    lines.Add(LocalizationManager.GetString(
                        "SmartCareOneUac",
                        "System changes apply in one recorded "
                        + "transaction with one Admin (UAC) prompt; "
                        + "refusing it stops everything."));
                lines.Add(LocalizationManager.GetString(
                    "SmartCareHonest",
                    "Deletion is irreversible and measured in "
                    + "logical bytes. Services/privacy restore "
                    + "from Restore History."));
                PreviewText = string.Join("\n", lines);
                SetSummaries(FormatBytes(_preview.Cleaner.TotalBytes),
                    _preview.Boot.ReviewableCount + " " +
                        LocalizationManager.GetString("HomeItems",
                            "items to review"),
                    _preview.Profile.Lines.Count + " " +
                        LocalizationManager.GetString("HomeChanges",
                            "improvements ready"));
                StatusText = _preview.IsEmpty
                    ? LocalizationManager.GetString(
                        "SmartCareSelectFirst",
                        "Nothing applicable is selected.")
                    : LocalizationManager.GetString(
                        "SmartCarePreviewReady",
                        "Preview ready. Nothing changed yet.");
                OnPropertyChanged(nameof(HasPreview));
            }
            finally { IsBusy = false; }
        }

        public async Task<SmartCareResult?> ApplyAsync()
        {
            if (_scan == null || _preview == null
                || _preview.IsEmpty || _isBusy)
                return null;
            IsBusy = true;
            try
            {
                var result = await _executor.ApplyAsync(_scan,
                    _preview);
                StatusText = result.Status + (result.Error != null
                    ? ": " + result.Error : string.Empty);
                _preview = null;
                PreviewText = string.Empty;
                OnPropertyChanged(nameof(HasPreview));
                return result;
            }
            finally { IsBusy = false; }
        }

        public void RefreshSleepRows()
        {
            var sleeping = new HashSet<int>(
                _sleep.Sleeping.Select(s => s.Identity.Pid));
            SleepRows.Clear();
            foreach (var candidate in _sleep.ListCandidates()
                         .Where(c => c.CanSleep
                             || sleeping.Contains(c.Identity.Pid))
                         .Take(30))
            {
                SleepRows.Add(new SleepRow(candidate,
                    sleeping.Contains(candidate.Identity.Pid)));
            }
        }

        public void ToggleSleep(SleepRow row)
        {
            var result = row.IsSleeping
                ? _sleep.Wake(row.Candidate.Identity)
                : _sleep.Sleep(row.Candidate.Identity);
            StatusText = result.Success
                ? LocalizationManager.GetString(
                    row.IsSleeping ? "AppSleepWoke" : "AppSleepSlept",
                    row.IsSleeping
                        ? "Original priority restored."
                        : "Quieted for this session only "
                          + "(EcoQoS + BelowNormal). Wake restores "
                          + "the original state.")
                : result.Error ?? "App Sleep failed.";
            RefreshSleepRows();
        }

        public void RefreshMaintenanceText()
        {
            var state = _maintenance.State();
            MaintenanceText = state.Error != null
                ? LocalizationManager.GetString(
                    "MaintenanceError", "Maintenance task error")
                  + ": " + state.Error
                : !state.Exists
                    ? LocalizationManager.GetString(
                        "MaintenanceOff",
                        "Weekly scan reminder is off.")
                    : state.IsStalePath
                        ? LocalizationManager.GetString(
                            "MaintenanceStale",
                            "Weekly scan task points to an old "
                            + "Tempo path. Re-enable to repair it.")
                        : LocalizationManager.GetString(
                            "MaintenanceOn",
                            "Weekly scan reminder is on "
                            + "(scan only, never deletes).");
        }

        public void SetMaintenance(bool enabled)
        {
            try
            {
                if (enabled) _maintenance.Enable();
                else _maintenance.Disable();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                StatusText = ex.Message;
            }
            RefreshMaintenanceText();
        }
    }
}
