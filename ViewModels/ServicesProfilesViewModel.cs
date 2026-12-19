using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Tempo.Services;
using Tempo.Services.Optimization.Profiles;
using Tempo.Services.Optimization.Services;

namespace Tempo.ViewModels
{
    public sealed class ProfileItemRow : INotifyPropertyChanged
    {
        private bool _isSelected;
        private readonly Action? _selectionChanged;

        public ProfileItemRow(string key, string title,
            string description, string stateText, string groupText,
            bool canSelect, Action? selectionChanged = null)
        {
            Key = key;
            Title = title;
            Description = description;
            StateText = stateText;
            GroupText = groupText;
            CanSelect = canSelect;
            _selectionChanged = selectionChanged;
        }

        public string Key { get; }
        public string Title { get; }
        public string Description { get; }
        public string StateText { get; }
        public string GroupText { get; }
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

    /// <summary>Services, Debloater &amp; Profiles presentation:
    /// scan live state, pick a profile preset (every item still
    /// deselectable), preview the exact diff, confirm, apply.
    /// Changing the selection invalidates the preview.
    /// Continuations must return to the WPF UI thread before
    /// touching the ObservableCollection, so this ViewModel never
    /// captures a background context.</summary>
    public sealed class ServicesProfilesViewModel
        : INotifyPropertyChanged
    {
        private readonly ProfileExecutor _executor;
        private ProfileScan? _scan;
        private ProfilePreview? _preview;
        private bool _isBusy;
        private string _statusText = string.Empty;
        private string _previewText = string.Empty;

        public ServicesProfilesViewModel(
            ProfileExecutor? executor = null)
        {
            _executor = executor ?? new ProfileExecutor();
        }

        public ObservableCollection<ProfileItemRow> Rows { get; }
            = new ObservableCollection<ProfileItemRow>();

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

        public bool HasPreview => _preview != null && !_preview.IsEmpty;

        private void InvalidatePreview()
        {
            if (_preview == null) return;
            _preview = null;
            PreviewText = string.Empty;
            OnPropertyChanged(nameof(HasPreview));
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public async Task RefreshAsync()
        {
            if (_isBusy) return;
            IsBusy = true;
            try
            {
                _scan = await _executor.ScanAsync();
                Rows.Clear();
                foreach (var state in _scan.Services)
                {
                    Rows.Add(new ProfileItemRow(
                        ProfileExecutor.ServiceKey(state.Service.Name),
                        LocalizationManager.GetString(
                            state.Service.TitleKey, state.Service.Name),
                        LocalizationManager.GetString(
                            state.Service.DescKey, string.Empty),
                        LocalizationManager.GetString(
                            "ServicesState" + state.Kind,
                            state.Kind.ToString()),
                        LocalizationManager.GetString(
                            state.Service.Tier == ServiceTier.Core
                                ? "ServicesGroupCore"
                                : "ServicesGroupConditional",
                            state.Service.Tier.ToString()),
                        state.CanApply, InvalidatePreview));
                }
                foreach (var state in _scan.Tweaks)
                {
                    Rows.Add(new ProfileItemRow(
                        ProfileExecutor.PrivacyKey(state.Tweak.Id),
                        LocalizationManager.GetString(
                            state.Tweak.TitleKey, state.Tweak.Id),
                        LocalizationManager.GetString(
                            state.Tweak.DescKey, string.Empty),
                        LocalizationManager.GetString(
                            "PrivacyState" + state.Kind,
                            state.Kind.ToString()),
                        LocalizationManager.GetString(
                            "ServicesGroupPrivacy", "Privacy"),
                        state.CanApply, InvalidatePreview));
                }
                foreach (var package in _scan.Debloat)
                {
                    Rows.Add(new ProfileItemRow(
                        ProfileExecutor.DebloatKey(package.Name),
                        package.Name,
                        LocalizationManager.GetString(
                            "DebloatPackageDesc",
                            "Remove for your user only. Irreversible; "
                            + "reinstall from Microsoft Store."),
                        LocalizationManager.GetString(
                            "DebloatStateInstalled", "Installed"),
                        LocalizationManager.GetString(
                            "ServicesGroupDebloat", "Debloater"),
                        canSelect: true, InvalidatePreview));
                }
                InvalidatePreview();
                StatusText = _scan.DebloatError == null
                    ? LocalizationManager.GetString(
                        "ServicesScanReady",
                        "Live state scanned. Pick a profile or "
                        + "select items, then preview.")
                    : LocalizationManager.GetString(
                        "DebloatScanFailed",
                        "Debloater scan failed; services and privacy "
                        + "are still available.")
                      + ": " + _scan.DebloatError;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public void SelectProfile(ProfileKind profile)
        {
            if (_scan == null) return;
            var defaults = new HashSet<string>(
                _executor.DefaultSelection(profile, _scan),
                StringComparer.Ordinal);
            foreach (var row in Rows)
                row.SetSelectedSilently(defaults.Contains(row.Key));
            InvalidatePreview();
            StatusText = LocalizationManager.GetString(
                "ServicesProfileSelected",
                "Profile preset selected. Nothing changed yet; "
                + "preview the exact diff.");
        }

        public void BuildPreview()
        {
            if (_scan == null) return;
            var selected = Rows
                .Where(r => r.IsSelected && r.CanSelect)
                .Select(r => r.Key).ToList();
            _preview = _executor.Preview(_scan, selected);
            var lines = new List<string>();
            foreach (var line in _preview.Lines)
                lines.Add(line.DiffText);
            if (_preview.HasServices)
            {
                lines.Add(LocalizationManager.GetString(
                    "ServicesConfirmRestart",
                    "Services are set to Manual only and are never "
                    + "stopped while running; the change takes "
                    + "effect after restart."));
            }
            if (_preview.HasSystem && _preview.HasUser)
            {
                lines.Add(LocalizationManager.GetString(
                    "ServicesPreviewTwoTransactions",
                    "System changes apply first as one recorded "
                    + "transaction, then your own changes as a "
                    + "second transaction."));
            }
            if (_preview.HasSystem)
            {
                lines.Add(LocalizationManager.GetString(
                    "ServicesConfirmAdmin",
                    "System changes need one Admin (UAC) prompt."));
            }
            if (_preview.HasDebloat)
            {
                lines.Add(LocalizationManager.GetString(
                    "DebloatConfirmIrreversible",
                    "Removed apps cannot be restored by Tempo; "
                    + "reinstall them from Microsoft Store "
                    + "(internet required). They may return for a "
                    + "new user account."));
            }
            if (_preview.RequiresSignOut)
            {
                lines.Add(LocalizationManager.GetString(
                    "PrivacyConfirmSignOut",
                    "Some changes need sign-out (or an Explorer "
                    + "restart) to take full effect. Explorer is "
                    + "never killed."));
            }
            lines.Add(LocalizationManager.GetString(
                "ServicesConfirmRollback",
                "Services and privacy changes are recorded with "
                + "their original state and can be restored from "
                + "Restore History."));
            PreviewText = string.Join("\n", lines);
            StatusText = _preview.IsEmpty
                ? LocalizationManager.GetString(
                    "ServicesSelectFirst",
                    "Select at least one applicable item first.")
                : LocalizationManager.GetString(
                    "ServicesPreviewReady",
                    "Preview ready. Nothing changed yet.");
            OnPropertyChanged(nameof(HasPreview));
        }

        public async Task<ProfileApplyResult?> ApplyAsync()
        {
            if (_preview == null || _preview.IsEmpty || _isBusy)
                return null;
            IsBusy = true;
            try
            {
                var result = await _executor.ApplyAsync(_preview);
                StatusText = LocalizationManager.GetString(
                        "ServicesStatus" + result.Status,
                        result.Status.ToString())
                    + (result.Error == null
                        ? string.Empty : ": " + result.Error);
                _preview = null;
                PreviewText = string.Empty;
                OnPropertyChanged(nameof(HasPreview));
                return result;
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void OnPropertyChanged(
            [CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(name));
    }
}
