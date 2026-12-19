using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services;
using Tempo.Services.Optimization.WinGet;

namespace Tempo.ViewModels
{
    public sealed class WingetRow : INotifyPropertyChanged
    {
        private bool _isSelected;
        private readonly Action? _changed;

        public WingetRow(WingetOperation operation, string detail,
            Action? changed = null)
        {
            Operation = operation;
            Detail = detail;
            _changed = changed;
        }

        public WingetOperation Operation { get; }
        public string Title => Operation.Name + "  ·  "
            + Operation.Id;
        public string Detail { get; }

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

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged(
            [CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(name));
    }

    /// <summary>WinGet App Hub presentation. Catalog install by
    /// exact ID only (no search); upgrade/uninstall from
    /// discovered winget-source packages. Selection or option
    /// changes invalidate the preview. Continuations stay on
    /// the UI thread: no background-context capture.</summary>
    public sealed class WinGetHubViewModel : INotifyPropertyChanged
    {
        private readonly WinGetExecutor _executor;
        private readonly SynchronizationContext? _uiContext;
        private CancellationTokenSource? _cts;
        private List<WingetOperation>? _preview;
        private string _statusText = string.Empty;
        private string _previewText = string.Empty;
        private string _logText = string.Empty;
        private bool _consent;
        private bool _interactive;
        private bool _isBusy;

        public WinGetHubViewModel(WinGetExecutor? executor = null)
        {
            _executor = executor ?? new WinGetExecutor();
            _uiContext = SynchronizationContext.Current;
            foreach (var app in WingetCatalog.Apps)
            {
                CatalogRows.Add(new WingetRow(
                    new WingetOperation(
                        WingetOperationKind.Install, app.Id,
                        app.Name, string.Empty, string.Empty,
                        app.NeedsAdmin),
                    app.Category + (app.NeedsAdmin
                        ? " · may prompt for admin (installer UAC)"
                        : " · user scope"),
                    Invalidate));
            }
        }

        public ObservableCollection<WingetRow> CatalogRows { get; }
            = new ObservableCollection<WingetRow>();
        public ObservableCollection<WingetRow> UpgradeRows { get; }
            = new ObservableCollection<WingetRow>();
        public ObservableCollection<WingetRow> InstalledRows { get; }
            = new ObservableCollection<WingetRow>();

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

        public string LogText
        {
            get => _logText;
            private set { _logText = value; OnPropertyChanged(); }
        }

        public bool HasPreview => _preview != null;
        public bool IsBusy
        {
            get => _isBusy;
            private set { _isBusy = value; OnPropertyChanged(); }
        }

        public bool Consent
        {
            get => _consent;
            set { _consent = value; Invalidate(); }
        }

        public bool Interactive
        {
            get => _interactive;
            set { _interactive = value; Invalidate(); }
        }

        private List<WingetOperation> Selected => CatalogRows
            .Concat(UpgradeRows).Concat(InstalledRows)
            .Where(r => r.IsSelected)
            .Select(r => r.Operation).ToList();

        public bool HasUninstallSelected => Selected.Any(o =>
            o.Kind == WingetOperationKind.Uninstall);

        private void Invalidate()
        {
            _preview = null;
            PreviewText = string.Empty;
            OnPropertyChanged(nameof(HasPreview));
        }

        private static bool IsUnknownVersion(string version)
            => string.IsNullOrWhiteSpace(version)
                || string.Equals(version.Trim(), "Unknown",
                    StringComparison.OrdinalIgnoreCase);

        public async Task RefreshAsync()
        {
            if (IsBusy) return;
            IsBusy = true;
            try
            {
                var scan = await _executor.ScanAsync(_consent);
                if (!scan.Available)
                {
                    StatusText = LocalizationManager.GetString(
                        "WinGetMissing",
                        "winget was not found. Install App "
                        + "Installer from the Microsoft Store, "
                        + "then refresh. Tempo never installs "
                        + "winget itself.");
                    return;
                }
                UpgradeRows.Clear();
                foreach (var pkg in scan.Upgrades)
                {
                    // Never offer upgrades for denylisted
                    // packages or rows winget could not
                    // version: Unknown/empty available is
                    // not an actionable upgrade.
                    if (WingetDenylist.IsDenied(pkg.Id,
                            pkg.Name)
                        || IsUnknownVersion(pkg.Version)
                        || IsUnknownVersion(
                            pkg.AvailableVersion))
                        continue;
                    UpgradeRows.Add(new WingetRow(
                        new WingetOperation(
                            WingetOperationKind.Upgrade, pkg.Id,
                            pkg.Name, pkg.Version,
                            pkg.AvailableVersion, false),
                        pkg.Version + " → " + pkg.AvailableVersion
                            + " · source winget",
                        Invalidate));
                }
                InstalledRows.Clear();
                foreach (var pkg in scan.Installed)
                {
                    if (WingetDenylist.IsDenied(pkg.Id, pkg.Name))
                        continue;
                    InstalledRows.Add(new WingetRow(
                        new WingetOperation(
                            WingetOperationKind.Uninstall, pkg.Id,
                            pkg.Name, pkg.Version, string.Empty,
                            false),
                        pkg.Version + " · source winget"
                            + " · uninstall is irreversible",
                        Invalidate));
                }
                Invalidate();
                StatusText = _consent
                    ? "winget " + scan.Version + " · "
                        + scan.Installed.Count + " installed · "
                        + scan.Upgrades.Count + " upgrades "
                        + "(source: winget only)."
                    : LocalizationManager.GetString(
                        "WinGetConsentFirst",
                        "winget is available. Accept the "
                        + "agreements consent to scan installed "
                        + "apps and upgrades.");
            }
            catch (Exception ex)
                when (ex is not OutOfMemoryException)
            {
                StatusText = "winget scan failed: " + ex.Message;
            }
            finally { IsBusy = false; }
        }

        public void BuildPreview()
        {
            if (!_consent)
            {
                StatusText = LocalizationManager.GetString(
                    "WinGetConsentBlock",
                    "Blocked: explicit consent to source/package "
                    + "agreements is required first.");
                return;
            }
            var selected = Selected;
            if (selected.Count == 0)
            {
                StatusText = LocalizationManager.GetString(
                    "WinGetSelectFirst",
                    "Select exact operations first. There is no "
                    + "upgrade-all.");
                return;
            }
            _preview = selected;
            var lines = new List<string>();
            foreach (var op in selected)
            {
                string line = op.Kind + " " + op.Name
                    + " (" + op.Id + ", --exact --source winget"
                    + (_interactive
                        ? ", interactive installer"
                        : ", silent") + ")";
                if (op.NeedsAdmin)
                    line += " · may show the installer's own "
                        + "admin prompt; if denied it fails "
                        + "honestly";
                if (op.Kind == WingetOperationKind.Uninstall)
                    line += " · IRREVERSIBLE, app data may be "
                        + "removed";
                lines.Add(line);
            }
            lines.Add("Sequential queue, one at a time. Success "
                + "is verified by a post-operation list probe.");
            PreviewText = string.Join("\n", lines);
            StatusText = LocalizationManager.GetString(
                "WinGetPreviewReady",
                "Preview ready. Nothing changed yet.");
            OnPropertyChanged(nameof(HasPreview));
        }

        public async Task ApplyAsync()
        {
            if (IsBusy) return;
            if (_preview == null)
            {
                StatusText = LocalizationManager.GetString(
                    "WinGetPreviewFirst",
                    "Preview first: exact operations before "
                    + "applying.");
                return;
            }
            IsBusy = true;
            _cts = new CancellationTokenSource();
            LogText = string.Empty;
            try
            {
                var results = await _executor.ExecuteQueueAsync(
                    _preview, _consent, _interactive,
                    AppendLog, _cts.Token);
                string summary = string.Join("\n",
                    results.Select(r => (r.Success ? "✓ " : "✗ ")
                        + r.Status));
                StatusText = summary;
                Invalidate();
                IsBusy = false;
                await RefreshAsync();
                // Refresh overwrites StatusText with the scan
                // summary; keep the operation result visible.
                if (!StatusText.Contains(summary))
                    StatusText = summary + "\n" + StatusText;
            }
            catch (Exception ex)
                when (ex is not OutOfMemoryException)
            {
                StatusText = "winget queue failed: " + ex.Message;
            }
            finally
            {
                IsBusy = false;
                _cts?.Dispose();
                _cts = null;
            }
        }

        public void Cancel() => _cts?.Cancel();

        private void AppendLog(string line)
        {
            void Append()
            {
                string next = _logText.Length == 0
                    ? line : _logText + "\n" + line;
                // Bounded log: keep the last ~8000 chars.
                LogText = next.Length <= 8000
                    ? next
                    : next.Substring(next.Length - 8000);
            }
            if (_uiContext != null
                && SynchronizationContext.Current != _uiContext)
                _uiContext.Post(_ => Append(), null);
            else
                Append();
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged(
            [CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(name));
    }
}
