using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services;
using Tempo.Services.Optimization.Cleaner;

namespace Tempo.ViewModels
{
    public sealed class CleanerCategoryRow : INotifyPropertyChanged
    {
        private bool _isSelected;
        private CleanerCategoryPreview? _preview;

        private readonly Action? _selectionChanged;

        public CleanerCategoryRow(CleanerCategory category,
            Action? selectionChanged = null)
        {
            Category = category;
            _isSelected = category.DefaultSelected;
            _selectionChanged = selectionChanged;
        }

        public CleanerCategory Category { get; }
        public string Title => LocalizationManager.GetString(
            Category.TitleKey, Category.Id.ToString());
        public bool IsOptIn => Category.IsOptIn;
        public bool IsSystem => Category.Scope == CleanerScope.System;
        public bool IsReversible => Category.IsReversible;
        // PR-U2 grouping: browsers first-class, system scope, rest user.
        public string GroupKey => Category.BrowserKey != null
            ? "Browsers"
            : Category.Scope == CleanerScope.System ? "System" : "User";
        public string SizeText => _preview == null ? "--"
            : _preview.LogicalBytes >= 1073741824
                ? $"{_preview.LogicalBytes / 1073741824.0:F1} GB"
                : $"{_preview.LogicalBytes / 1048576.0:F1} MB";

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

        public string DetailText
        {
            get
            {
                if (_preview == null)
                    return LocalizationManager.GetString(
                        "CleanerNotScanned", "Not scanned yet");
                if (_preview.SkipReason == CleanerSkipReason.BrowserRunning)
                    return LocalizationManager.GetString(
                        "CleanerBrowserRunning",
                        "Browser is running: skipped, never killed");
                if (_preview.SkipReason == CleanerSkipReason.RebootPending)
                    return LocalizationManager.GetString(
                        "CleanerRebootPending",
                        "Reboot pending: left alone");
                if (_preview.SkipReason != CleanerSkipReason.None)
                    return LocalizationManager.GetString(
                        "CleanerScanPartial", "Partial result");
                return string.Format(LocalizationManager.GetString(
                        "CleanerPreviewFormat",
                        "{0} files · {1:F1} MB logical"),
                    _preview.FileCount,
                    _preview.LogicalBytes / 1048576.0);
            }
        }

        internal void SetPreview(CleanerCategoryPreview preview)
        {
            _preview = preview;
            OnPropertyChanged(nameof(DetailText));
            OnPropertyChanged(nameof(SizeText));
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(
            [CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(name));
    }

    /// <summary>Smart Cleaner presentation: category selection,
    /// dry-run preview, explicit confirmation text (irreversible
    /// deletion vs reversible privacy), then execution.
    /// Continuations must return to the
    /// WPF UI thread before touching the ObservableCollection.</summary>
    public sealed class SmartCleanerViewModel : INotifyPropertyChanged
    {
        private readonly CleanerCatalog _catalog;
        private readonly CleanerScanner _scanner;
        private readonly CleanerExecutor _executor;
        private CancellationTokenSource? _scanCts;
        private CleanerPreview? _preview;
        private bool _isBusy;
        private string _statusText = string.Empty;

        public SmartCleanerViewModel(CleanerCatalog? catalog = null,
            CleanerScanner? scanner = null,
            CleanerExecutor? executor = null)
        {
            _catalog = catalog ?? new CleanerCatalog();
            _scanner = scanner ?? new CleanerScanner(_catalog);
            _executor = executor ?? new CleanerExecutor();
            foreach (var category in _catalog.Categories)
                Rows.Add(new CleanerCategoryRow(category, InvalidatePreview));
        }

        public ObservableCollection<CleanerCategoryRow> Rows { get; }
            = new ObservableCollection<CleanerCategoryRow>();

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

        public bool HasPreview => _preview != null;
        public int SelectedCount => Rows.Count(r => r.IsSelected);

        // A preview is a contract for the exact selection scanned;
        // changing selection afterwards must force a fresh scan
        // instead of applying a stale preview.
        private void InvalidatePreview()
        {
            OnPropertyChanged(nameof(SelectedCount));
            if (_preview == null) return;
            _preview = null;
            OnPropertyChanged(nameof(HasPreview));
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public async Task ScanAsync()
        {
            if (_isBusy) return;
            IsBusy = true;
            _scanCts = new CancellationTokenSource();
            try
            {
                var selected = Rows.Where(r => r.IsSelected)
                    .Select(r => r.Category.Id).ToList();
                _preview = await _scanner.ScanAsync(selected, null,
                    _scanCts.Token);
                foreach (var item in _preview.Categories)
                {
                    Rows.First(r => r.Category.Id == item.Category.Id)
                        .SetPreview(item);
                }
                StatusText = string.Format(LocalizationManager.GetString(
                        "CleanerScanDoneFormat",
                        "Preview: {0} files · {1:F1} MB logical. Nothing deleted yet."),
                    _preview.TotalFiles,
                    _preview.TotalBytes / 1048576.0);
                OnPropertyChanged(nameof(HasPreview));
            }
            catch (OperationCanceledException)
            {
                StatusText = LocalizationManager.GetString(
                    "CleanerScanCancelled", "Scan cancelled.");
            }
            finally
            {
                IsBusy = false;
                _scanCts?.Dispose();
                _scanCts = null;
            }
        }

        public void CancelScan() => _scanCts?.Cancel();

        /// <summary>Confirmation text shown before any deletion:
        /// irreversible categories, reversible privacy, admin and
        /// logout warnings are all explicit.</summary>
        public string BuildConfirmationText()
        {
            if (_preview == null) return string.Empty;
            var lines = new List<string>();
            foreach (var item in _preview.Categories.Where(c => c.CanExecute))
            {
                string title = LocalizationManager.GetString(
                    item.Category.TitleKey, item.Category.Id.ToString());
                lines.Add(string.Format(LocalizationManager.GetString(
                        "CleanerConfirmLineFormat",
                        "{0}: {1} files · {2:F1} MB"),
                    title, item.FileCount,
                    item.LogicalBytes / 1048576.0));
            }
            lines.Add(LocalizationManager.GetString(
                "CleanerConfirmIrreversible",
                "Deleted files cannot be restored. Only privacy registry traces can be rolled back."));
            if (_preview.Categories.Any(c =>
                    c.Category.Scope == CleanerScope.System))
            {
                lines.Add(LocalizationManager.GetString(
                    "CleanerConfirmAdmin",
                    "System categories need one Admin (UAC) prompt. DISM runs separately and can take a long time."));
            }
            if (_preview.Categories.Any(c =>
                    c.Category.Id.ToString().StartsWith(
                        "CookiesHistory", StringComparison.Ordinal)))
            {
                lines.Add(LocalizationManager.GetString(
                    "CleanerConfirmLogout",
                    "Cookies/history cleanup will log you out of websites."));
            }
            return string.Join("\n", lines);
        }

        public async Task<CleanerApplyResult?> ApplyAsync()
        {
            if (_preview == null || _isBusy) return null;
            IsBusy = true;
            try
            {
                var result = await _executor.ExecuteAsync(_preview);
                long deleted = result.Categories.Sum(c => c.DeletedFiles);
                long bytes = result.Categories
                    .Sum(c => c.DeletedLogicalBytes);
                StatusText = LocalizationManager.GetString(
                        "CleanerStatus" + result.Status,
                        result.Status.ToString())
                    + string.Format(LocalizationManager.GetString(
                            "CleanerResultFormat",
                            " · deleted {0} files · {1:F1} MB logical"),
                        deleted, bytes / 1048576.0)
                    + (result.Error == null
                        ? string.Empty : ": " + result.Error);
                _preview = null;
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
