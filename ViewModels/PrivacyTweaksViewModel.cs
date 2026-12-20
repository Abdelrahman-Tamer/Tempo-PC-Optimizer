using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Tempo.Services;
using Tempo.Services.Optimization.Privacy;

namespace Tempo.ViewModels
{
    public sealed class PrivacyTweakRow : INotifyPropertyChanged
    {
        private bool _isSelected;
        private TweakState _state;
        private readonly Action? _selectionChanged;

        public PrivacyTweakRow(TweakState state,
            Action? selectionChanged = null)
        {
            _state = state;
            _selectionChanged = selectionChanged;
        }

        public PrivacyTweak Tweak => _state.Tweak;
        public TweakState State => _state;
        public bool CanSelect => _state.CanApply;
        public bool IsManagedByPolicy =>
            _state.Kind == TweakStateKind.ManagedByPolicy;
        public bool IsSystem => Tweak.Scope == TweakScope.System;

        public string Title => LocalizationManager.GetString(
            Tweak.TitleKey, Tweak.Id);
        public string Description => LocalizationManager.GetString(
            Tweak.DescKey, string.Empty);
        public string RiskText => LocalizationManager.GetString(
            Tweak.Risk == TweakRisk.Caution
                ? "PrivacyRiskCaution" : "PrivacyRiskSafe",
            Tweak.Risk.ToString());
        public string StateText => LocalizationManager.GetString(
            "PrivacyState" + _state.Kind, _state.Kind.ToString());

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

        internal void UpdateState(TweakState state)
        {
            _state = state;
            if (!state.CanApply)
                _isSelected = false;
            OnPropertyChanged(nameof(State));
            OnPropertyChanged(nameof(CanSelect));
            OnPropertyChanged(nameof(IsManagedByPolicy));
            OnPropertyChanged(nameof(StateText));
            OnPropertyChanged(nameof(IsSelected));
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(
            [CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(name));
    }

    /// <summary>Privacy &amp; Tweaks presentation: read real states,
    /// select, preview the exact diff, confirm, apply. Changing the
    /// selection invalidates the preview. Continuations must return
    /// to the WPF UI thread before touching the ObservableCollection,
    /// so this ViewModel never captures a background context.</summary>
    public sealed class PrivacyTweaksViewModel : INotifyPropertyChanged
    {
        private readonly TweakExecutor _executor;
        private TweakPreview? _preview;
        private bool _isBusy;
        private string _statusText = string.Empty;
        private string _previewText = string.Empty;

        public PrivacyTweaksViewModel(TweakExecutor? executor = null)
        {
            _executor = executor ?? new TweakExecutor();
        }

        public ObservableCollection<PrivacyTweakRow> Rows { get; }
            = new ObservableCollection<PrivacyTweakRow>();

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
                var states = await _executor.ReadStatesAsync();
                if (Rows.Count == 0)
                {
                    foreach (var state in states)
                    {
                        Rows.Add(new PrivacyTweakRow(state,
                            InvalidatePreview));
                    }
                }
                else
                {
                    foreach (var state in states)
                    {
                        Rows.First(r => r.Tweak.Id == state.Tweak.Id)
                            .UpdateState(state);
                    }
                }
                InvalidatePreview();
            }
            finally
            {
                IsBusy = false;
            }
        }

        public void BuildPreview()
        {
            var selected = Rows.Where(r => r.IsSelected && r.CanSelect)
                .Select(r => r.Tweak.Id).ToList();
            _preview = _executor.Preview(
                Rows.Select(r => r.State).ToList(), selected);
            var lines = new List<string>();
            foreach (var line in _preview.Lines)
            {
                lines.Add(LocalizationManager.GetString(
                    line.Tweak.TitleKey, line.Tweak.Id));
                foreach (string diff in line.DiffLines)
                    lines.Add("  " + diff);
            }
            if (_preview.HasSystem && _preview.HasUser)
            {
                lines.Add(LocalizationManager.GetString(
                    "PrivacyPreviewTwoTransactions",
                    "System changes apply first as one recorded "
                    + "transaction, then your own changes as a second "
                    + "transaction."));
            }
            if (_preview.HasSystem)
            {
                lines.Add(LocalizationManager.GetString(
                    "PrivacyConfirmAdmin",
                    "System tweaks need one Admin (UAC) prompt and "
                    + "Windows may then show \"Managed by your "
                    + "organization\" for these settings."));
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
                "PrivacyConfirmRollback",
                "Every change is recorded with its original state "
                + "and can be restored from Restore History."));
            PreviewText = string.Join("\n", lines);
            StatusText = _preview.IsEmpty
                ? LocalizationManager.GetString("PrivacySelectFirst",
                    "Select at least one tweak that is not already "
                    + "applied or managed by policy.")
                : LocalizationManager.GetString("PrivacyPreviewReady",
                    "Preview ready. Nothing changed yet.");
            OnPropertyChanged(nameof(HasPreview));
        }

        public async Task<TweakApplyResult?> ApplyAsync()
        {
            if (_preview == null || _preview.IsEmpty || _isBusy)
                return null;
            IsBusy = true;
            try
            {
                var result = await _executor.ApplyAsync(_preview);
                StatusText = LocalizationManager.GetString(
                        "PrivacyStatus" + result.Status,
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
            // Caller refreshes states after apply so rows show the
            // new device truth, not an assumed success.
        }

        private void OnPropertyChanged(
            [CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(name));
    }
}
