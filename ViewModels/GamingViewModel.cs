using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using Tempo.Services;
using Tempo.Services.Optimization.Gaming;

namespace Tempo.ViewModels
{
    public sealed class GamingRuleRow : INotifyPropertyChanged
    {
        private bool _isSelected;
        private readonly Action? _changed;

        public GamingRuleRow(ProcessRule rule, bool stale,
            Action? changed = null)
        {
            Rule = rule;
            Stale = stale;
            _changed = changed;
        }

        public ProcessRule Rule { get; }
        public bool Stale { get; }
        public string Title => Rule.ExePath;
        public string Detail => (Rule.IsGame ? "Game · " : "")
            + Rule.Action + (Stale ? " · stale path" : "");

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                OnPropertyChanged();
                _changed?.Invoke();
            }
        }

        internal void SetSilently(bool value)
        {
            _isSelected = value;
            OnPropertyChanged(nameof(IsSelected));
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged(
            [CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(name));
    }

    /// <summary>Gaming Mode presentation. Any selection or
    /// option change invalidates the preview. Continuations
    /// stay on the UI thread: no background-context capture.</summary>
    public sealed class GamingViewModel : INotifyPropertyChanged
    {
        private readonly GamingSessionCoordinator _coordinator;
        private readonly ProcessRuleStore _store;
        private readonly IGameSettingsReader _settings;
        private GamingPreview? _preview;
        private string _statusText = string.Empty;
        private string _previewText = string.Empty;
        private bool _powerPlan;
        private bool _trim;
        private bool _autoDetect;

        public GamingViewModel(
            GamingSessionCoordinator? coordinator = null,
            ProcessRuleStore? store = null,
            IGameSettingsReader? settings = null)
        {
            _coordinator = coordinator
                ?? new GamingSessionCoordinator();
            _store = store ?? new ProcessRuleStore();
            _settings = settings
                ?? new WindowsGameSettingsReader();
            var recovered = _coordinator.RecoverOnStartup();
            if (recovered.Status.Contains("Recovered")
                || recovered.Status.Contains("recovered"))
                _statusText = recovered.Status;
            RefreshRules();
        }

        public ObservableCollection<GamingRuleRow> Rows { get; }
            = new ObservableCollection<GamingRuleRow>();

        public string StatusText
        {
            get => _statusText;
            private set { _statusText = value; OnPropertyChanged(); }
        }

        public string PreviewText
        {
            get => _previewText;
            private set
            {
                _previewText = value;
                OnPropertyChanged();
            }
        }

        public bool HasPreview => _preview != null;
        public bool IsActive => _coordinator.State
            == GamingSessionState.Active;
        public string SettingsText
            => string.Join("\n", _settings.StatusLines());

        public bool PowerPlanOption
        {
            get => _powerPlan;
            set { _powerPlan = value; Invalidate(); }
        }

        public bool TrimOption
        {
            get => _trim;
            set { _trim = value; Invalidate(); }
        }

        public bool AutoDetectOption
        {
            get => _autoDetect;
            set { _autoDetect = value; Invalidate(); }
        }

        private GamingOptions Options => new GamingOptions(
            _powerPlan, _trim, _autoDetect);

        private List<ProcessRule> SelectedRules => Rows
            .Where(r => r.IsSelected).Select(r => r.Rule).ToList();

        private void Invalidate()
        {
            _preview = null;
            PreviewText = string.Empty;
            OnPropertyChanged(nameof(HasPreview));
        }

        public void RefreshRules()
        {
            Rows.Clear();
            foreach (var rule in _store.Load())
            {
                var row = new GamingRuleRow(rule,
                    !System.IO.File.Exists(rule.ExePath),
                    Invalidate);
                row.SetSilently(true);
                Rows.Add(row);
            }
            Invalidate();
        }

        public void AddRule(string path, bool isGame,
            bool aboveNormal)
        {
            var action = isGame
                ? aboveNormal
                    ? ProcessRuleAction.AboveNormalGame
                    : ProcessRuleAction.Normal
                : ProcessRuleAction.QuietBackground;
            if (!ProcessRule.TryCreate(path, action, isGame,
                    out var rule, out string? error) || rule == null)
            {
                StatusText = error ?? "Invalid rule path.";
                return;
            }
            var rules = _store.Load()
                .Where(r => !string.Equals(r.ExePath,
                    rule.ExePath, StringComparison.OrdinalIgnoreCase))
                .Concat(new[] { rule }).ToList();
            _store.Save(rules);
            RefreshRules();
            StatusText = LocalizationManager.GetString(
                "GamingRuleAdded",
                "Rule saved by exact exe path.");
        }

        public void BuildPreview()
        {
            _preview = _coordinator.Preview(SelectedRules,
                Options);
            PreviewText = string.Join("\n", _preview.Lines);
            StatusText = LocalizationManager.GetString(
                "GamingPreviewReady",
                "Preview ready. Nothing changed yet.");
            OnPropertyChanged(nameof(HasPreview));
        }

        public void Start()
        {
            if (_preview == null)
            {
                StatusText = LocalizationManager.GetString(
                    "GamingPreviewFirst",
                    "Preview first: exact diff before starting.");
                return;
            }
            var result = _coordinator.Start(_preview, Options);
            StatusText = result.Status + (result.Notes.Count > 0
                ? "\n" + string.Join("\n", result.Notes) : "");
            Invalidate();
            OnPropertyChanged(nameof(IsActive));
        }

        public void Stop()
        {
            var result = _coordinator.Stop();
            StatusText = result.Status + (result.Notes.Count > 0
                ? "\n" + string.Join("\n", result.Notes) : "");
            OnPropertyChanged(nameof(IsActive));
        }

        /// <summary>Foreground hook / fallback tick from view.</summary>
        public void AutoTick()
        {
            if (_coordinator.CheckAuto(SelectedRules, Options))
            {
                StatusText = _coordinator.State
                    == GamingSessionState.Active
                    ? "Gaming session auto-started (exact game path)."
                    : "Gaming session ended and restored.";
                OnPropertyChanged(nameof(IsActive));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged(
            [CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(name));
    }
}
