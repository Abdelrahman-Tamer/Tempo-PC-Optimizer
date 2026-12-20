using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using Tempo.Services;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;
using Tempo.Services.Safety;

namespace Tempo.ViewModels
{
    public enum CleanTargetKind
    {
        TemporaryFiles = 0,
        WindowsUpdateCache,
        BrowserCaches,
        RecycleBin,
        DeveloperCaches
    }

    public sealed record CleanScanBreakdown(
        long UserTempBytes,
        int UserTempFiles,
        long WindowsUpdateBytes,
        int WindowsUpdateFiles,
        long BrowserCacheBytes,
        int BrowserCacheFiles,
        long RecycleBinBytes,
        long RecycleBinItems,
        long DevCacheBytes,
        int DevCacheFiles)
    {
        public long TotalReclaimableBytes =>
            Math.Max(0, UserTempBytes)
            + Math.Max(0, WindowsUpdateBytes)
            + Math.Max(0, BrowserCacheBytes)
            + Math.Max(0, RecycleBinBytes)
            + Math.Max(0, DevCacheBytes);

        public int TotalItems =>
            Math.Max(0, UserTempFiles)
            + Math.Max(0, WindowsUpdateFiles)
            + Math.Max(0, BrowserCacheFiles)
            + (int)Math.Clamp(RecycleBinItems, 0, int.MaxValue)
            + Math.Max(0, DevCacheFiles);
    }

    public sealed record CleanElevatedResult(
        bool Success,
        string ActionId,
        long ReclaimedBytes,
        int DeletedCount,
        string Message,
        RestorePointStatus RestorePointStatus = RestorePointStatus.NotRequested,
        string? Warning = null);

    public sealed record DismAnalyzeResult(
        bool Success,
        long ReclaimableBytes,
        bool CleanupRecommended,
        string Message);

    public sealed record DismCleanResult(
        bool Success,
        long ReclaimedBytes,
        string Message,
        RestorePointStatus RestorePointStatus = RestorePointStatus.NotRequested);

    public sealed record RestorePointActionResult(
        bool Success,
        RestorePointGuardStatus GuardStatus,
        long? SequenceNumber,
        string Message);

    public sealed record BootAndStartupSnapshot(
        BootPerformanceInfo BootInfo,
        IReadOnlyList<StartupEntryModel> Entries);

    public sealed record StartupToggleOutcome(
        bool Success,
        TransactionRecord? RecordedTransaction,
        string Message);

    public sealed class StartupEntryModel : INotifyPropertyChanged
    {
        private bool _isEnabled = true;
        private bool _isDisabledInPortable;
        private bool _isLockedProtected;
        private StartupImpactLevel _impact = StartupImpactLevel.Low;
        private StateValue _currentStateValue = new StateValue.Missing();

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Name { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Command { get; set; } = string.Empty;
        public StartupEntrySource Source { get; set; } = StartupEntrySource.RegistryHkcu;
        public RegistryHive Hive { get; set; } = RegistryHive.CurrentUser;
        public RegistryView View { get; set; } = RegistryView.Registry64;
        public string TaskPath { get; set; } = string.Empty;
        public string TargetId { get; set; } = string.Empty;
        public bool IsMissing { get; set; }
        public bool IsSystemManaged { get; set; }
        public bool IsSecurityApp { get; set; }
        public byte[]? OriginalApprovedBytes { get; set; }
        public ImageSource? IconSource { get; set; }
        public long? MeasuredCpuMs { get; set; }
        public long? MeasuredDiskBytes { get; set; }
        public bool HasRealMeasurement { get; set; }

        public bool IsEnabled
        {
            get => _isEnabled;
            set
            {
                if (_isEnabled != value)
                {
                    _isEnabled = value;
                    NotifyVisualPropertiesChanged();
                }
            }
        }

        public bool IsLockedProtected
        {
            get => _isLockedProtected;
            set
            {
                if (_isLockedProtected != value)
                {
                    _isLockedProtected = value;
                    NotifyVisualPropertiesChanged();
                }
            }
        }

        public bool IsDisabledInPortable
        {
            get => _isDisabledInPortable;
            set
            {
                if (_isDisabledInPortable != value)
                {
                    _isDisabledInPortable = value;
                    NotifyVisualPropertiesChanged();
                }
            }
        }

        public StartupImpactLevel Impact
        {
            get => _impact;
            set
            {
                if (_impact != value)
                {
                    _impact = value;
                    NotifyVisualPropertiesChanged();
                }
            }
        }

        public StateValue CurrentStateValue
        {
            get => _currentStateValue;
            set => _currentStateValue = value ?? new StateValue.Missing();
        }

        public bool IsUserScope =>
            Source == StartupEntrySource.RegistryHkcu || Source == StartupEntrySource.StartupFolderUser;

        public bool CanToggle => !IsLockedProtected && !IsSystemManaged && !IsDisabledInPortable;

        public string AllowlistActionId => Source switch
        {
            StartupEntrySource.StartupFolderUser or StartupEntrySource.StartupFolderCommon
                => BatchActionAllowlist.BootStartupFolderActionId,
            StartupEntrySource.ScheduledTask
                => BatchActionAllowlist.BootScheduledTaskActionId,
            _ => BatchActionAllowlist.BootRunApprovedActionId
        };

        public Visibility HasIconVisibility => IconSource != null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility FallbackIconVisibility => IconSource == null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility SecurityBadgeVisibility => IsSecurityApp ? Visibility.Visible : Visibility.Collapsed;
        public string Monogram => !string.IsNullOrEmpty(DisplayName)
            ? DisplayName.Substring(0, 1).ToUpperInvariant()
            : (!string.IsNullOrEmpty(Name) ? Name.Substring(0, 1).ToUpperInvariant() : "A");

        public string LocationFriendly => Source switch
        {
            StartupEntrySource.StartupFolderUser => IsRtl ? "مجلد البدء (المستخدم)" : "Startup Folder (User)",
            StartupEntrySource.StartupFolderCommon => IsRtl ? "مجلد البدء (النظام)" : "Startup Folder (System)",
            StartupEntrySource.ScheduledTask => IsRtl ? "مهمة مجدولة" : "Scheduled Task",
            StartupEntrySource.RegistryHklm when View == RegistryView.Registry32 => IsRtl ? "السجل (HKLM 32)" : "Registry (HKLM 32)",
            StartupEntrySource.RegistryHklm => IsRtl ? "السجل (HKLM)" : "Registry (HKLM)",
            _ => IsRtl ? "السجل (HKCU)" : "Registry (HKCU)"
        };

        public string StatusLabel => IsLockedProtected || IsSystemManaged
            ? (IsRtl ? "محمي (قائمة حمراء)" : "Protected (RedList)")
            : IsDisabledInPortable
                ? (IsRtl ? "معطّل (محمول)" : "Admin Off (Portable)")
                : IsMissing
                    ? (IsRtl ? "مفقود" : "Missing")
                    : IsEnabled
                        ? (IsRtl ? "مفعّل" : "Enabled")
                        : (IsRtl ? "معطّل" : "Disabled");

        public string ImpactLabel
        {
            get
            {
                if (IsMissing) return IsRtl ? "مفقود" : "Missing";
                if (!IsEnabled) return LocalizationManager.GetString("StartupImpactDisabled", IsRtl ? "معطّل" : "Disabled");
                if (IsLockedProtected || IsSystemManaged)
                    return LocalizationManager.GetString("StartupImpactSystem", IsRtl ? "محمي" : "Protected");

                if (HasRealMeasurement && !MeasuredCpuMs.HasValue && !MeasuredDiskBytes.HasValue)
                    return LocalizationManager.GetString("BootNotMeasured", IsRtl ? "لم يُقاس" : "Not measured");

                return Impact switch
                {
                    StartupImpactLevel.High => IsRtl ? "أثر مرتفع" : "High Impact",
                    StartupImpactLevel.Medium => IsRtl ? "أثر متوسط" : "Medium Impact",
                    _ => IsRtl ? "أثر خفيف" : "Low Impact"
                };
            }
        }

        public string ActionText => (IsLockedProtected || IsSystemManaged)
            ? (IsRtl ? "محمي" : "Protected")
            : IsDisabledInPortable
                ? (IsRtl ? "أدمن" : "Admin")
                : IsEnabled
                    ? (IsRtl ? "تعطيل" : "Disable")
                    : (IsRtl ? "تفعيل" : "Enable");

        public Brush StatusDotBrush => (IsLockedProtected || IsSystemManaged)
            ? new SolidColorBrush(Color.FromRgb(59, 130, 246))
            : IsMissing || IsDisabledInPortable
                ? new SolidColorBrush(Color.FromRgb(245, 158, 11))
                : IsEnabled
                    ? new SolidColorBrush(Color.FromRgb(16, 185, 129))
                    : new SolidColorBrush(Color.FromRgb(100, 116, 139));

        public Brush ImpactBadgeBg => !IsEnabled
            ? new SolidColorBrush(Color.FromArgb(25, 100, 116, 139))
            : Impact switch
            {
                StartupImpactLevel.High => new SolidColorBrush(Color.FromArgb(35, 239, 68, 68)),
                StartupImpactLevel.Medium => new SolidColorBrush(Color.FromArgb(35, 245, 158, 11)),
                _ => new SolidColorBrush(Color.FromArgb(30, 16, 185, 129))
            };

        public Brush ImpactBadgeFg => !IsEnabled
            ? new SolidColorBrush(Color.FromRgb(148, 163, 184))
            : Impact switch
            {
                StartupImpactLevel.High => new SolidColorBrush(Color.FromRgb(239, 68, 68)),
                StartupImpactLevel.Medium => new SolidColorBrush(Color.FromRgb(245, 158, 11)),
                _ => new SolidColorBrush(Color.FromRgb(16, 185, 129))
            };

        public string TooltipText => IsRtl
            ? $"{DisplayName}\nالمصدر: {LocationFriendly}\nالمسار: {Command}"
            : $"{DisplayName}\nSource: {LocationFriendly}\nTarget: {Command}";

        public string SecurityTooltipText => IsRtl
            ? "محمي بواسطة HardcodedRedList أو خدمة أمان — يُنصح بالإبقاء عليه."
            : "Protected by HardcodedRedList or security guard.";

        public IReadOnlyDictionary<string, string> BuildTransactionMetadata()
        {
            var meta = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["scope"] = IsUserScope ? "user" : "system",
                ["source"] = Source.ToString(),
                ["entryName"] = Name,
                ["displayName"] = string.IsNullOrWhiteSpace(DisplayName) ? Name : DisplayName
            };
            if (Source == StartupEntrySource.RegistryHkcu || Source == StartupEntrySource.RegistryHklm)
                meta["view"] = View == RegistryView.Registry32 ? "registry32" : "registry64";
            if (!string.IsNullOrWhiteSpace(TaskPath))
                meta["taskPath"] = TaskPath;
            return meta;
        }

        public static StartupEntryModel FromStartupAppItem(StartupAppItem item, bool isPortableMode)
        {
            StateValue currentState;
            if (item.Source == StartupEntrySource.ScheduledTask)
            {
                currentState = new StateValue.DWord(item.IsEnabled ? 1u : 0u);
            }
            else
            {
                currentState = item.OriginalApprovedBytes is { Length: > 0 }
                    ? new StateValue.Binary(Convert.ToBase64String(item.OriginalApprovedBytes))
                    : new StateValue.Missing();
            }

            string targetId = !string.IsNullOrWhiteSpace(item.TargetId)
                ? item.TargetId
                : BuildDefaultTargetId(item);

            bool redListed = item.IsSystemManaged
                || item.IsLockedProtected
                || !HardcodedRedList.ValidateTarget(RedListTargetKind.Startup, targetId, item.DisplayName).IsAllowed
                || !HardcodedRedList.ValidateTarget(RedListTargetKind.Startup,
                    item.Source == StartupEntrySource.ScheduledTask ? item.TaskPath : item.Name,
                    item.Command).IsAllowed;

            var model = new StartupEntryModel
            {
                Name = item.Name,
                DisplayName = item.DisplayName,
                Command = item.Command,
                Source = item.Source,
                Hive = item.Hive,
                View = item.View,
                TaskPath = item.TaskPath,
                TargetId = targetId,
                IsEnabled = item.IsEnabled,
                IsMissing = item.IsMissing,
                IsSystemManaged = item.IsSystemManaged,
                IsLockedProtected = redListed,
                IsSecurityApp = item.IsSecurityApp,
                OriginalApprovedBytes = item.OriginalApprovedBytes == null ? null : (byte[])item.OriginalApprovedBytes.Clone(),
                CurrentStateValue = currentState,
                Impact = item.Impact,
                IconSource = item.IconSource,
                MeasuredCpuMs = item.MeasuredCpuMs,
                MeasuredDiskBytes = item.MeasuredDiskBytes,
                HasRealMeasurement = item.HasRealMeasurement
            };
            model.IsDisabledInPortable = isPortableMode && !model.IsUserScope;
            return model;
        }

        private static string BuildDefaultTargetId(StartupAppItem item) => item.Source switch
        {
            StartupEntrySource.StartupFolderUser => "boot|folder|user|" + Uri.EscapeDataString(item.Name),
            StartupEntrySource.StartupFolderCommon => "boot|folder|system|" + Uri.EscapeDataString(item.Name),
            StartupEntrySource.ScheduledTask => "boot|task|system|" + Uri.EscapeDataString(item.TaskPath),
            StartupEntrySource.RegistryHklm => "boot|run|system|" + (item.View == RegistryView.Registry32 ? "32|" : "64|") + Uri.EscapeDataString(item.Name),
            _ => "boot|run|user|" + (item.View == RegistryView.Registry32 ? "32|" : "64|") + Uri.EscapeDataString(item.Name)
        };

        public void NotifyVisualPropertiesChanged()
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }

        private static bool IsRtl => string.Equals(LocalizationManager.CurrentLanguage, "ar", StringComparison.OrdinalIgnoreCase);
    }

    public interface ICleanOperationsAdapter
    {
        Task<CleanScanBreakdown> ScanAsync(bool isPortableMode, CancellationToken ct = default);
        Task<CleanupResult> CleanUserTempAsync(OperationPreview approvedPreview, CancellationToken ct = default);
        Task<CleanElevatedResult> CleanSystemCategoryAsync(string category, OperationPreview approvedPreview, bool requestRestorePoint, CancellationToken ct = default);
        Task<CleanupResult> CleanBrowserCacheAsync(OperationPreview approvedPreview, CancellationToken ct = default);
        Task<CleanupResult> EmptyRecycleBinAsync(OperationPreview approvedPreview, CancellationToken ct = default);
        Task<CleanupResult> CleanDevCacheAsync(OperationPreview approvedPreview, CancellationToken ct = default);
        Task<DismAnalyzeResult> AnalyzeDismAsync(OperationPreview approvedPreview, CancellationToken ct = default);
        Task<DismCleanResult> CleanDismAsync(OperationPreview approvedPreview, bool requestRestorePoint, CancellationToken ct = default);
        Task<CleanupResult> OptimizeRamAsync(CancellationToken ct = default);
    }

    public interface IRestorePointAdapter
    {
        Task<RestorePointActionResult> CreateRestorePointAsync(string descriptionKey, CancellationToken ct = default);
    }

    public interface IBootStartupAdapter
    {
        Task<BootAndStartupSnapshot> LoadBootAndStartupAsync(CancellationToken ct = default);
        Task<BootMeasureResult> MeasureBootAsync(CancellationToken ct = default);
        Task<StartupToggleOutcome> ToggleStartupItemAsync(
            StartupEntryModel item,
            bool targetEnabled,
            OperationPreview approvedPreview,
            bool isPortableMode,
            bool requestRestorePoint,
            CancellationToken ct = default);
    }

    public interface ICleanTransactionAdapter
    {
        Task RecordBatchAsync(IEnumerable<TransactionRecord> records, CancellationToken ct = default);
        Task<RollbackExecutionResult> RollbackTransactionAsync(Guid transactionId, CancellationToken ct = default);
        Task<RollbackExecutionResult> RollbackAllStartupAsync(CancellationToken ct = default);
        Task<int> GetActiveStartupUndoCountAsync(CancellationToken ct = default);
    }

    public interface ICleanPreviewHost
    {
        Task<bool> ShowPreviewAsync(
            OperationPreview preview,
            string title,
            string badgeText,
            string summaryBody,
            bool isWarning);
    }

    public sealed class OptimizationEngineCleanAdapter : ICleanTransactionAdapter
    {
        private readonly OptimizationTransactionEngine _engine;

        public OptimizationEngineCleanAdapter(OptimizationTransactionEngine engine)
            => _engine = engine ?? throw new ArgumentNullException(nameof(engine));

        public Task RecordBatchAsync(IEnumerable<TransactionRecord> records, CancellationToken ct = default)
            => _engine.RecordBatchAsync(records, ct);

        public Task<RollbackExecutionResult> RollbackTransactionAsync(Guid transactionId, CancellationToken ct = default)
            => _engine.RollbackAsync(transactionId, ct);

        public async Task<RollbackExecutionResult> RollbackAllStartupAsync(CancellationToken ct = default)
        {
            var active = await _engine.GetActiveHistoryAsync(ct);
            var startupRecords = active
                .Where(r => r.Category == "boot.startup" && r.IsReversible && r.Status == TransactionRecordStatus.Applied)
                .ToList();
            if (startupRecords.Count == 0)
            {
                return new RollbackExecutionResult(
                    RollbackOperationStatus.NothingToRollback, 0, 0, 0, 0,
                    Array.Empty<Guid>(), Array.Empty<Guid>(), "No active startup changes to restore.");
            }

            int restored = 0;
            int failed = 0;
            var restoredIds = new List<Guid>();
            var failedIds = new List<Guid>();
            string? firstError = null;

            foreach (var rec in startupRecords)
            {
                var step = await _engine.RollbackAsync(rec.TransactionId, ct);
                restored += step.RestoredCount;
                failed += step.FailedCount;
                restoredIds.AddRange(step.RestoredTransactionIds);
                failedIds.AddRange(step.FailedTransactionIds);
                if (firstError == null && !string.IsNullOrWhiteSpace(step.Error))
                    firstError = step.Error;
            }

            RollbackOperationStatus status = failed > 0 && restored > 0
                ? RollbackOperationStatus.PartiallySucceeded
                : failed > 0
                    ? RollbackOperationStatus.Failed
                    : RollbackOperationStatus.Succeeded;

            return new RollbackExecutionResult(status, restored, failed, 0, 0, restoredIds, failedIds, firstError);
        }

        public async Task<int> GetActiveStartupUndoCountAsync(CancellationToken ct = default)
        {
            var active = await _engine.GetActiveHistoryAsync(ct);
            return active.Count(r => r.Category == "boot.startup" && r.IsReversible && r.Status == TransactionRecordStatus.Applied);
        }
    }

    /// <summary>
    /// Clean page view model: Smart Cleaner (scan, PreviewContractEngine SHA-256
    /// gating, Temp, WU, Browser, Recycle, Dev, DISM Analyze->Clean, Optimize RAM,
    /// Restore Point Guard) and Boot & Startup Manager (BIOS/boot/delay/measure,
    /// Registry HKCU/HKLM + Folder + Scheduled Tasks, HardcodedRedList protection,
    /// reversible Before/After transactions, Portable fail-closed zero UAC).
    /// </summary>
    public sealed class CleanViewModel : INotifyPropertyChanged
    {
        private readonly PreviewContractEngine _previewEngine;
        private readonly ICleanOperationsAdapter _cleanAdapter;
        private readonly IRestorePointAdapter _restorePointAdapter;
        private readonly IBootStartupAdapter _bootAdapter;
        private readonly ICleanTransactionAdapter _transactionAdapter;
        private readonly ICleanPreviewHost _previewHost;
        private readonly Func<bool> _isPortableProvider;
        private readonly Action<string, bool>? _toastCallback;
        private readonly Func<DateTimeOffset> _clock;

        private string _activeSubTab = "Cleaner";
        private bool _isPortableMode;
        private bool _hasPortableNotice;
        private string _portableNoticeText = string.Empty;
        private bool _isRestorePointEnabled = true;
        private bool _isBusy;
        private bool _isScanning;
        private bool _hasScanned;
        private bool _isRamBoosting;
        private bool _isDismAnalyzed;
        private long _dismReclaimableBytes;
        private string _dismStatusText = string.Empty;
        private string _scanSummaryText = string.Empty;
        private string _tempDetailsText = string.Empty;
        private string _windowsUpdateDetailsText = string.Empty;
        private string _browserDetailsText = string.Empty;
        private string _recycleBinDetailsText = string.Empty;
        private string _devCacheDetailsText = string.Empty;
        private string _ramBoostStatusText = string.Empty;
        private CleanScanBreakdown _lastScan = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

        private bool _isMeasuringBoot;
        private string _biosTimeText = "--";
        private string _bootDurationText = "--";
        private string _appsDelayText = "--";
        private string _bootRatingText = "N/A";
        private string _bootRatingSeverity = "Neutral";
        private bool _isBootCacheStale;
        private string _bootedAtText = "--";
        private string _uptimeText = "--";
        private string _bootRecommendationText = string.Empty;
        private int _activeStartupUndoCount;
        private string _undoStartupSummaryText = string.Empty;
        private string _startupSummaryText = string.Empty;
        private Guid? _lastStartupTransactionId;

        public event PropertyChangedEventHandler? PropertyChanged;

        public ObservableCollection<StartupEntryModel> StartupEntries { get; } = new();

        public CleanViewModel(
            PreviewContractEngine previewEngine,
            ICleanOperationsAdapter cleanAdapter,
            IRestorePointAdapter restorePointAdapter,
            IBootStartupAdapter bootAdapter,
            ICleanTransactionAdapter transactionAdapter,
            ICleanPreviewHost previewHost,
            Func<bool> isPortableProvider,
            Action<string, bool>? toastCallback = null,
            Func<DateTimeOffset>? clock = null)
        {
            _previewEngine = previewEngine ?? throw new ArgumentNullException(nameof(previewEngine));
            _cleanAdapter = cleanAdapter ?? throw new ArgumentNullException(nameof(cleanAdapter));
            _restorePointAdapter = restorePointAdapter ?? throw new ArgumentNullException(nameof(restorePointAdapter));
            _bootAdapter = bootAdapter ?? throw new ArgumentNullException(nameof(bootAdapter));
            _transactionAdapter = transactionAdapter ?? throw new ArgumentNullException(nameof(transactionAdapter));
            _previewHost = previewHost ?? throw new ArgumentNullException(nameof(previewHost));
            _isPortableProvider = isPortableProvider ?? throw new ArgumentNullException(nameof(isPortableProvider));
            _toastCallback = toastCallback;
            _clock = clock ?? (() => DateTimeOffset.UtcNow);

            RefreshPortableState();
            RefreshLocalizedLabels();
        }

        private static bool IsRtl => string.Equals(LocalizationManager.CurrentLanguage, "ar", StringComparison.OrdinalIgnoreCase);

        public string ActiveSubTab
        {
            get => _activeSubTab;
            private set
            {
                if (SetField(ref _activeSubTab, value))
                {
                    OnPropertyChanged(nameof(IsCleanerSubTabActive));
                    OnPropertyChanged(nameof(IsBootSubTabActive));
                }
            }
        }

        public bool IsCleanerSubTabActive => string.Equals(_activeSubTab, "Cleaner", StringComparison.OrdinalIgnoreCase);
        public bool IsBootSubTabActive => string.Equals(_activeSubTab, "Boot", StringComparison.OrdinalIgnoreCase);

        public bool IsPortableMode
        {
            get => _isPortableMode;
            private set
            {
                if (SetField(ref _isPortableMode, value))
                {
                    OnPropertyChanged(nameof(CanCreateRestorePoint));
                    OnPropertyChanged(nameof(CanCleanWindowsUpdate));
                    OnPropertyChanged(nameof(CanAnalyzeDism));
                    OnPropertyChanged(nameof(CanCleanDism));
                    OnPropertyChanged(nameof(CanMeasureBoot));
                }
            }
        }

        public bool HasPortableNotice
        {
            get => _hasPortableNotice;
            private set => SetField(ref _hasPortableNotice, value);
        }

        public string PortableNoticeText
        {
            get => _portableNoticeText;
            private set => SetField(ref _portableNoticeText, value);
        }

        public bool IsRestorePointEnabled
        {
            get => !_isPortableMode && _isRestorePointEnabled;
            set
            {
                bool target = !_isPortableMode && value;
                SetField(ref _isRestorePointEnabled, target);
            }
        }

        public bool CanCreateRestorePoint => !IsPortableMode && !IsBusy;
        public bool CanCleanWindowsUpdate => !IsPortableMode && !IsBusy;
        public bool CanAnalyzeDism => !IsPortableMode && !IsBusy;
        public bool CanCleanDism => !IsPortableMode && IsDismAnalyzed && !IsBusy;
        public bool CanMeasureBoot => !IsPortableMode && !IsMeasuringBoot;

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (SetField(ref _isBusy, value))
                {
                    OnPropertyChanged(nameof(CanCreateRestorePoint));
                    OnPropertyChanged(nameof(CanCleanWindowsUpdate));
                    OnPropertyChanged(nameof(CanAnalyzeDism));
                    OnPropertyChanged(nameof(CanCleanDism));
                }
            }
        }

        public bool IsScanning
        {
            get => _isScanning;
            private set => SetField(ref _isScanning, value);
        }

        public bool HasScanned
        {
            get => _hasScanned;
            private set => SetField(ref _hasScanned, value);
        }

        public bool IsRamBoosting
        {
            get => _isRamBoosting;
            private set => SetField(ref _isRamBoosting, value);
        }

        public bool IsDismAnalyzed
        {
            get => _isDismAnalyzed;
            private set
            {
                if (SetField(ref _isDismAnalyzed, value))
                    OnPropertyChanged(nameof(CanCleanDism));
            }
        }

        public long DismReclaimableBytes
        {
            get => _dismReclaimableBytes;
            private set => SetField(ref _dismReclaimableBytes, value);
        }

        public long TotalReclaimableBytes => _lastScan.TotalReclaimableBytes + (_isDismAnalyzed ? _dismReclaimableBytes : 0);

        public string ScanSummaryText
        {
            get => _scanSummaryText;
            private set => SetField(ref _scanSummaryText, value);
        }

        public string TempDetailsText
        {
            get => _tempDetailsText;
            private set => SetField(ref _tempDetailsText, value);
        }

        public string WindowsUpdateDetailsText
        {
            get => _windowsUpdateDetailsText;
            private set => SetField(ref _windowsUpdateDetailsText, value);
        }

        public string BrowserDetailsText
        {
            get => _browserDetailsText;
            private set => SetField(ref _browserDetailsText, value);
        }

        public string RecycleBinDetailsText
        {
            get => _recycleBinDetailsText;
            private set => SetField(ref _recycleBinDetailsText, value);
        }

        public string DevCacheDetailsText
        {
            get => _devCacheDetailsText;
            private set => SetField(ref _devCacheDetailsText, value);
        }

        public string DismStatusText
        {
            get => _dismStatusText;
            private set => SetField(ref _dismStatusText, value);
        }

        public string RamBoostStatusText
        {
            get => _ramBoostStatusText;
            private set => SetField(ref _ramBoostStatusText, value);
        }

        public bool IsMeasuringBoot
        {
            get => _isMeasuringBoot;
            private set
            {
                if (SetField(ref _isMeasuringBoot, value))
                    OnPropertyChanged(nameof(CanMeasureBoot));
            }
        }

        public string BiosTimeText
        {
            get => _biosTimeText;
            private set => SetField(ref _biosTimeText, value);
        }

        public string BootDurationText
        {
            get => _bootDurationText;
            private set => SetField(ref _bootDurationText, value);
        }

        public string AppsDelayText
        {
            get => _appsDelayText;
            private set => SetField(ref _appsDelayText, value);
        }

        public string BootRatingText
        {
            get => _bootRatingText;
            private set => SetField(ref _bootRatingText, value);
        }

        public string BootRatingSeverity
        {
            get => _bootRatingSeverity;
            private set => SetField(ref _bootRatingSeverity, value);
        }

        public bool IsBootCacheStale
        {
            get => _isBootCacheStale;
            private set => SetField(ref _isBootCacheStale, value);
        }

        public string BootedAtText
        {
            get => _bootedAtText;
            private set => SetField(ref _bootedAtText, value);
        }

        public string UptimeText
        {
            get => _uptimeText;
            private set => SetField(ref _uptimeText, value);
        }

        public string BootRecommendationText
        {
            get => _bootRecommendationText;
            private set => SetField(ref _bootRecommendationText, value);
        }

        public bool CanUndoStartup => _activeStartupUndoCount > 0;

        public int ActiveStartupUndoCount
        {
            get => _activeStartupUndoCount;
            private set
            {
                if (SetField(ref _activeStartupUndoCount, value))
                    OnPropertyChanged(nameof(CanUndoStartup));
            }
        }

        public string UndoStartupSummaryText
        {
            get => _undoStartupSummaryText;
            private set => SetField(ref _undoStartupSummaryText, value);
        }

        public string StartupSummaryText
        {
            get => _startupSummaryText;
            private set => SetField(ref _startupSummaryText, value);
        }

        public void SelectSubTab(string? subTab)
        {
            ActiveSubTab = string.Equals(subTab, "Boot", StringComparison.OrdinalIgnoreCase)
                ? "Boot"
                : "Cleaner";
        }

        public void RefreshPortableState()
        {
            bool portable = _isPortableProvider();
            IsPortableMode = portable;
            HasPortableNotice = portable;
            if (portable)
            {
                IsRestorePointEnabled = false;
                PortableNoticeText = LocalizationManager.GetString(
                    "CleanPortableNotice",
                    IsRtl
                        ? "الوضع المحمول: تم تعطيل كاش النظام وتحديثات ويندوز وDISM ونقطة الاستعادة وتعديلات النظام/المهام بدون UAC."
                        : "Portable mode: System temp, Windows Update cache, DISM, Restore Point, Boot Measure, and machine-wide startup changes are disabled (zero UAC).");
            }
            else
            {
                PortableNoticeText = string.Empty;
            }

            foreach (var entry in StartupEntries)
                entry.IsDisabledInPortable = portable && !entry.IsUserScope;
        }

        public void RefreshLocalizedLabels()
        {
            RefreshPortableState();

            if (!HasScanned)
            {
                ScanSummaryText = LocalizationManager.GetString(
                    "TxtScanSummaryDefault",
                    IsRtl ? "اضغط فحص للبحث عن الملفات المؤقتة الآمنة" : "Click Scan to find junk files you can safely delete");
                TempDetailsText = LocalizationManager.GetString(
                    "TxtTempDetailsDefault",
                    IsRtl ? "ملفات مؤقتة أقدم من 24 ساعة" : "Temp and system cache files older than 24 hours");
                WindowsUpdateDetailsText = IsPortableMode
                    ? LocalizationManager.GetString("CleanDisabledPortable", IsRtl ? "معطّل في الوضع المحمول (يتطلب مسؤول)" : "Disabled in Portable mode (Admin required)")
                    : LocalizationManager.GetString("CleanWuDefaultDesc", IsRtl ? "حزم SoftwareDistribution القديمة" : "Old SoftwareDistribution download packages");
                BrowserDetailsText = LocalizationManager.GetString(
                    "TxtBrowserDetailsDefault",
                    IsRtl ? "كاش متصفحات Chrome وEdge وBrave وFirefox" : "Chrome, Edge, Brave & Firefox cache");
                RecycleBinDetailsText = LocalizationManager.GetString(
                    "TxtZeroItemsPlaceholder",
                    IsRtl ? "0 عناصر (0 MB)" : "0 items (0 MB)");
                DevCacheDetailsText = LocalizationManager.GetString(
                    "TxtDevDetailsDefault",
                    IsRtl ? "كاش حزم npm وNuGet وpip" : "npm, NuGet & pip cache");
            }
            else
            {
                ApplyScanBreakdown(_lastScan);
            }

            if (!IsDismAnalyzed)
            {
                DismStatusText = IsPortableMode
                    ? LocalizationManager.GetString("CleanDisabledPortable", IsRtl ? "معطّل في الوضع المحمول (يتطلب مسؤول)" : "Disabled in Portable mode (Admin required)")
                    : LocalizationManager.GetString("CleanDismAnalyzeFirst", IsRtl ? "اضغط تحليل أولاً لفحص مكونات WinSxS بأمان" : "Run Analyze first to inspect superseded WinSxS components safely");
            }

            if (string.IsNullOrWhiteSpace(RamBoostStatusText))
            {
                RamBoostStatusText = LocalizationManager.GetString(
                    "TxtWorkingSetDetailsDefault",
                    IsRtl ? "تحرير الذاكرة الخاملة بدون إغلاق التطبيقات" : "Trim idle working sets without closing apps");
            }

            if (string.IsNullOrWhiteSpace(BootRecommendationText))
            {
                BootRecommendationText = LocalizationManager.GetString(
                    "TxtBootTipDefault",
                    IsRtl ? "تعطيل التطبيقات غير الضرورية يحسن استجابة الإقلاع." : "Startup list: disabling non-essential background applications helps improve boot responsiveness.");
            }

            foreach (var entry in StartupEntries)
                entry.NotifyVisualPropertiesChanged();
        }

        public async Task<bool> ScanAllAsync(CancellationToken ct = default)
        {
            if (IsScanning) return false;

            RefreshPortableState();
            IsScanning = true;
            ScanSummaryText = IsRtl ? "جاري فحص الجهاز..." : "Scanning PC...";
            try
            {
                var scan = await _cleanAdapter.ScanAsync(IsPortableMode, ct);
                _lastScan = scan;
                HasScanned = true;
                ApplyScanBreakdown(scan);
                OnPropertyChanged(nameof(TotalReclaimableBytes));
                _toastCallback?.Invoke(ScanSummaryText, false);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ScanSummaryText = IsRtl ? "تعذر إكمال الفحص" : "Scan failed";
                _toastCallback?.Invoke(ScanSummaryText, true);
                return false;
            }
            finally
            {
                IsScanning = false;
            }
        }

        public async Task<bool> CleanTargetAsync(CleanTargetKind kind, CancellationToken ct = default)
        {
            if (IsBusy) return false;
            RefreshPortableState();

            if (kind == CleanTargetKind.WindowsUpdateCache && IsPortableMode)
            {
                _toastCallback?.Invoke(PortableNoticeText, true);
                return false;
            }

            OperationPreview preview = BuildCleanTargetPreview(kind);
            if (preview.Items.Count == 0)
            {
                _toastCallback?.Invoke(IsRtl ? "لا توجد عناصر صالحة للتنظيف." : "Nothing eligible to clean.", false);
                return false;
            }

            var (title, badge, body, isWarning) = DescribeCleanPreview(kind, preview);
            bool confirmed = await _previewHost.ShowPreviewAsync(preview, title, badge, body, isWarning);
            if (!confirmed)
            {
                _toastCallback?.Invoke(
                    LocalizationManager.GetString("HomeSmartCareCancelledToast", IsRtl ? "تم إلغاء المعاينة — لم يتم إجراء أي تغييرات." : "Preview cancelled — zero changes made."),
                    false);
                return false;
            }

            var validation = _previewEngine.ValidateForExecution(preview, preview.Items);
            if (!validation.IsValid)
            {
                _toastCallback?.Invoke(validation.Error ?? "Preview contract validation failed.", true);
                return false;
            }

            IsBusy = true;
            try
            {
                if (kind == CleanTargetKind.WindowsUpdateCache)
                {
                    var elevated = await _cleanAdapter.CleanSystemCategoryAsync(
                        "update-download", preview, IsRestorePointEnabled, ct);

                    if (elevated.Success)
                    {
                        _lastScan = _lastScan with { WindowsUpdateBytes = 0, WindowsUpdateFiles = 0 };
                        WindowsUpdateDetailsText = IsRtl ? "تم تنظيف كاش التحديثات" : "Windows Update cache cleaned";
                        UpdateTotalSummaryText();
                        await RecordNonReversibleAuditAsync(
                            "clean.system-category",
                            "clean:update-download",
                            BatchActionAllowlist.CleanSystemPurgeActionId,
                            "CleanWuTitle",
                            $"bytes={elevated.ReclaimedBytes};files={elevated.DeletedCount};rp={elevated.RestorePointStatus}",
                            ct);
                    }
                    _toastCallback?.Invoke(elevated.Message, !elevated.Success);
                    return elevated.Success;
                }

                CleanupResult result = kind switch
                {
                    CleanTargetKind.TemporaryFiles => await _cleanAdapter.CleanUserTempAsync(preview, ct),
                    CleanTargetKind.BrowserCaches => await _cleanAdapter.CleanBrowserCacheAsync(preview, ct),
                    CleanTargetKind.RecycleBin => await _cleanAdapter.EmptyRecycleBinAsync(preview, ct),
                    CleanTargetKind.DeveloperCaches => await _cleanAdapter.CleanDevCacheAsync(preview, ct),
                    _ => new CleanupResult { Success = false, Message = "Unknown clean target" }
                };

                if (result.Success)
                {
                    UpdateRowAfterSuccess(kind, result);
                    await RecordNonReversibleAuditAsync(
                        "clean.smart-cleaner",
                        preview.Items[0].TargetId,
                        preview.Items[0].ActionId,
                        title,
                        $"freedMb={result.ReclaimedMb:F1};deleted={result.DeletedFilesCount}",
                        ct);
                }

                _toastCallback?.Invoke(result.Message, !result.Success);
                return result.Success;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task<bool> AnalyzeDismAsync(CancellationToken ct = default)
        {
            if (IsBusy) return false;
            RefreshPortableState();
            if (IsPortableMode)
            {
                _toastCallback?.Invoke(PortableNoticeText, true);
                return false;
            }

            var preview = _previewEngine.CreatePreview(
                "clean.dism.analyze",
                new[]
                {
                    new PreviewItem(
                        BatchActionAllowlist.CleanDismActionId,
                        "clean:dism-analyze",
                        "DISM Component Store Analysis (/AnalyzeComponentStore)",
                        0,
                        1,
                        SafetyBadgeLevel.RequiresAdmin,
                        IsReversible: false,
                        ExpectedBefore: new StateValue.Missing(),
                        TargetKind: RedListTargetKind.Generic)
                });

            var validation = _previewEngine.ValidateForExecution(preview, preview.Items);
            if (!validation.IsValid)
            {
                _toastCallback?.Invoke(validation.Error ?? "DISM analyze contract validation failed.", true);
                return false;
            }

            IsBusy = true;
            try
            {
                DismStatusText = IsRtl ? "جاري تحليل مكونات WinSxS عبر DISM..." : "Analyzing WinSxS component store via DISM...";
                var res = await _cleanAdapter.AnalyzeDismAsync(preview, ct);
                if (res.Success)
                {
                    DismReclaimableBytes = Math.Max(0, res.ReclaimableBytes);
                    IsDismAnalyzed = true;
                    string sizeText = LocalizationManager.FormatMb(DismReclaimableBytes / (1024.0 * 1024.0));
                    DismStatusText = res.CleanupRecommended
                        ? (IsRtl ? $"جاهز للتنظيف: {sizeText} قابلة للاسترداد" : $"Cleanup recommended: {sizeText} reclaimable")
                        : (IsRtl ? $"تم الفحص: {sizeText} قابلة للاسترداد" : $"Analyzed: {sizeText} reclaimable");
                    UpdateTotalSummaryText();
                }
                else
                {
                    DismStatusText = res.Message;
                }
                _toastCallback?.Invoke(res.Message, !res.Success);
                return res.Success;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task<bool> CleanDismAsync(CancellationToken ct = default)
        {
            if (IsBusy) return false;
            RefreshPortableState();
            if (IsPortableMode || !IsDismAnalyzed)
            {
                _toastCallback?.Invoke(
                    IsPortableMode
                        ? PortableNoticeText
                        : (IsRtl ? "يرجى تشغيل تحليل DISM أولاً." : "Run DISM Analyze before Clean."),
                    true);
                return false;
            }

            var preview = _previewEngine.CreatePreview(
                "clean.dism.cleanup",
                new[]
                {
                    new PreviewItem(
                        BatchActionAllowlist.CleanDismActionId,
                        "clean:dism-cleanup",
                        "DISM /StartComponentCleanup (superseded WinSxS components only)",
                        DismReclaimableBytes,
                        1,
                        SafetyBadgeLevel.RequiresConfirmation,
                        IsReversible: false,
                        ExpectedBefore: new StateValue.Missing(),
                        TargetKind: RedListTargetKind.Generic)
                });

            string title = LocalizationManager.GetString("CleanDismTitle", IsRtl ? "تنظيف مكونات DISM" : "DISM Component Cleanup");
            string badge = LocalizationManager.GetString("BadgeRequiresConfirmation", IsRtl ? "يتطلب تأكيد" : "Requires confirmation");
            string body = IsRtl
                ? $"سيتم تشغيل /StartComponentCleanup بأمان (بدون /ResetBase أبدًا) لاسترداد {LocalizationManager.FormatMb(DismReclaimableBytes / (1024.0 * 1024.0))}."
                : $"Runs /StartComponentCleanup safely (never /ResetBase) to reclaim {LocalizationManager.FormatMb(DismReclaimableBytes / (1024.0 * 1024.0))}.";

            bool confirmed = await _previewHost.ShowPreviewAsync(preview, title, badge, body, isWarning: true);
            if (!confirmed)
                return false;

            var validation = _previewEngine.ValidateForExecution(preview, preview.Items);
            if (!validation.IsValid)
            {
                _toastCallback?.Invoke(validation.Error ?? "DISM clean contract validation failed.", true);
                return false;
            }

            IsBusy = true;
            try
            {
                var res = await _cleanAdapter.CleanDismAsync(preview, IsRestorePointEnabled, ct);
                if (res.Success)
                {
                    DismReclaimableBytes = 0;
                    IsDismAnalyzed = false;
                    DismStatusText = IsRtl ? "تم تنظيف مكونات WinSxS بأمان" : "WinSxS component cleanup complete";
                    UpdateTotalSummaryText();
                    await RecordNonReversibleAuditAsync(
                        "clean.dism",
                        "clean:dism-cleanup",
                        BatchActionAllowlist.CleanDismActionId,
                        "CleanDismTitle",
                        $"reclaimed={res.ReclaimedBytes};rp={res.RestorePointStatus}",
                        ct);
                }
                _toastCallback?.Invoke(res.Message, !res.Success);
                return res.Success;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task<bool> OptimizeRamAsync(CancellationToken ct = default)
        {
            if (IsRamBoosting) return false;
            IsRamBoosting = true;
            try
            {
                var res = await _cleanAdapter.OptimizeRamAsync(ct);
                RamBoostStatusText = res.Message;
                _toastCallback?.Invoke(res.Message, !res.Success);
                return res.Success;
            }
            finally
            {
                IsRamBoosting = false;
            }
        }

        public async Task<bool> CreateRestorePointAsync(CancellationToken ct = default)
        {
            if (IsBusy) return false;
            RefreshPortableState();
            if (IsPortableMode)
            {
                _toastCallback?.Invoke(PortableNoticeText, true);
                return false;
            }

            IsBusy = true;
            try
            {
                var res = await _restorePointAdapter.CreateRestorePointAsync(SystemRestorePointGuard.DefaultDescriptionKey, ct);
                _toastCallback?.Invoke(res.Message, !res.Success);
                return res.Success;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task<bool> LoadBootAndStartupAsync(CancellationToken ct = default)
        {
            RefreshPortableState();
            var snapshot = await _bootAdapter.LoadBootAndStartupAsync(ct);
            ApplyBootInfo(snapshot.BootInfo);

            StartupEntries.Clear();
            foreach (var entry in snapshot.Entries
                .OrderByDescending(e => e.IsSecurityApp || e.IsLockedProtected)
                .ThenByDescending(e => e.IsEnabled)
                .ThenByDescending(e => e.Impact)
                .ThenBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase))
            {
                bool redListed = entry.IsSystemManaged
                    || entry.IsLockedProtected
                    || !HardcodedRedList.ValidateTarget(RedListTargetKind.Startup, entry.TargetId, entry.DisplayName).IsAllowed
                    || !HardcodedRedList.ValidateTarget(RedListTargetKind.Startup,
                        entry.Source == StartupEntrySource.ScheduledTask ? entry.TaskPath : entry.Name,
                        entry.Command).IsAllowed;
                entry.IsLockedProtected = redListed;
                entry.IsDisabledInPortable = IsPortableMode && !entry.IsUserScope;
                StartupEntries.Add(entry);
            }

            ActiveStartupUndoCount = await _transactionAdapter.GetActiveStartupUndoCountAsync(ct);
            UpdateStartupSummary();
            return true;
        }

        public async Task<BootMeasureResult> MeasureBootAsync(CancellationToken ct = default)
        {
            RefreshPortableState();
            if (IsPortableMode)
            {
                _toastCallback?.Invoke(PortableNoticeText, true);
                return BootMeasureResult.Failed;
            }

            if (IsMeasuringBoot)
                return BootMeasureResult.Failed;

            IsMeasuringBoot = true;
            try
            {
                var result = await _bootAdapter.MeasureBootAsync(ct);
                if (result == BootMeasureResult.Success)
                {
                    await LoadBootAndStartupAsync(ct);
                    _toastCallback?.Invoke(IsRtl ? "تم قياس أثر الإقلاع بنجاح" : "Boot impact measured successfully", false);
                }
                else if (result == BootMeasureResult.UserCancelledUac)
                {
                    _toastCallback?.Invoke(LocalizationManager.GetString("BootDeniedUAC", IsRtl ? "تم إلغاء القياس (UAC)" : "Measurement cancelled (Administrator permission was not granted)"), true);
                }
                else
                {
                    _toastCallback?.Invoke(IsRtl ? "تعذر قياس أثر الإقلاع" : "Failed to measure boot impact", true);
                }
                return result;
            }
            finally
            {
                IsMeasuringBoot = false;
            }
        }

        public async Task<bool> ToggleStartupEntryAsync(StartupEntryModel? entry, CancellationToken ct = default)
        {
            if (entry == null || IsBusy) return false;
            RefreshPortableState();

            if (entry.IsLockedProtected || entry.IsSystemManaged
                || !HardcodedRedList.ValidateTarget(RedListTargetKind.Startup, entry.TargetId, entry.DisplayName).IsAllowed
                || !HardcodedRedList.ValidateTarget(RedListTargetKind.Startup,
                    entry.Source == StartupEntrySource.ScheduledTask ? entry.TaskPath : entry.Name,
                    entry.Command).IsAllowed)
            {
                _toastCallback?.Invoke(
                    IsRtl ? "عنصر محمي بواسطة HardcodedRedList ولا يمكن تعديله." : "Protected by HardcodedRedList and locked from modification.",
                    true);
                return false;
            }

            if (IsPortableMode && !entry.IsUserScope)
            {
                _toastCallback?.Invoke(PortableNoticeText, true);
                return false;
            }

            bool targetEnabled = !entry.IsEnabled;
            var preview = _previewEngine.CreatePreview(
                "boot.startup-toggle",
                new[]
                {
                    new PreviewItem(
                        entry.AllowlistActionId,
                        entry.TargetId,
                        $"{entry.DisplayName} ({entry.LocationFriendly}) → {(targetEnabled ? "Enable" : "Disable")}",
                        0,
                        1,
                        entry.IsUserScope ? SafetyBadgeLevel.RequiresConfirmation : SafetyBadgeLevel.RequiresAdmin,
                        IsReversible: true,
                        ExpectedBefore: entry.CurrentStateValue,
                        TargetKind: RedListTargetKind.Startup)
                });

            if (preview.Items.Count == 0)
            {
                _toastCallback?.Invoke(IsRtl ? "تم رفض العنصر بواسطة HardcodedRedList." : "Target blocked by HardcodedRedList.", true);
                return false;
            }

            string title = targetEnabled
                ? (IsRtl ? "تفعيل برنامج بدء التشغيل" : "Enable Startup Item")
                : (IsRtl ? "تعطيل برنامج بدء التشغيل" : "Disable Startup Item");
            string badge = LocalizationManager.GetString("BadgeRequiresConfirmation", IsRtl ? "يتطلب تأكيد" : "Requires confirmation");
            string securityNote = entry.IsSecurityApp
                ? (IsRtl ? "\n⚠️ تحذير: عنصر مرتبط بالحماية." : "\n⚠️ Security-related startup item.")
                : string.Empty;
            string body = (IsRtl
                ? $"{entry.DisplayName} ({entry.LocationFriendly})\nالإجراء: {(targetEnabled ? "تفعيل" : "تعطيل")}\nالحالة الأصلية محفوظة للتراجع الفوري."
                : $"{entry.DisplayName} ({entry.LocationFriendly})\nAction: {(targetEnabled ? "Enable" : "Disable")}\nExact Before/After state is saved for 1-click rollback.") + securityNote;

            bool confirmed = await _previewHost.ShowPreviewAsync(preview, title, badge, body, isWarning: !targetEnabled || entry.IsSecurityApp);
            if (!confirmed)
                return false;

            var validation = _previewEngine.ValidateForExecution(preview, preview.Items);
            if (!validation.IsValid)
            {
                _toastCallback?.Invoke(validation.Error ?? "Startup preview contract validation failed.", true);
                return false;
            }

            IsBusy = true;
            try
            {
                var outcome = await _bootAdapter.ToggleStartupItemAsync(
                    entry,
                    targetEnabled,
                    preview,
                    IsPortableMode,
                    requestRestorePoint: !entry.IsUserScope && IsRestorePointEnabled,
                    ct);

                if (!outcome.Success)
                {
                    _toastCallback?.Invoke(outcome.Message, true);
                    return false;
                }

                if (outcome.RecordedTransaction != null)
                {
                    await _transactionAdapter.RecordBatchAsync(new[] { outcome.RecordedTransaction }, ct);
                    _lastStartupTransactionId = outcome.RecordedTransaction.TransactionId;
                    ActiveStartupUndoCount = await _transactionAdapter.GetActiveStartupUndoCountAsync(ct);
                    UndoStartupSummaryText = IsRtl
                        ? $"تم حفظ الحالة السابقة لـ {entry.DisplayName} (قابل للاستعادة)."
                        : $"Saved previous state for {entry.DisplayName} (reversible).";
                }

                UpdateStartupSummary();
                _toastCallback?.Invoke(outcome.Message, false);
                return true;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task<bool> UndoLastStartupToggleAsync(CancellationToken ct = default)
        {
            if (!_lastStartupTransactionId.HasValue || IsBusy)
                return false;

            IsBusy = true;
            try
            {
                var rb = await _transactionAdapter.RollbackTransactionAsync(_lastStartupTransactionId.Value, ct);
                ActiveStartupUndoCount = await _transactionAdapter.GetActiveStartupUndoCountAsync(ct);
                if (rb.Status == RollbackOperationStatus.Succeeded)
                {
                    _lastStartupTransactionId = null;
                    UndoStartupSummaryText = IsRtl ? "تمت استعادة التعديل الأخير بنجاح." : "Restored last startup change.";
                    await LoadBootAndStartupAsync(ct);
                    _toastCallback?.Invoke(UndoStartupSummaryText, false);
                    return true;
                }
                _toastCallback?.Invoke(rb.Error ?? "Failed to restore startup state.", true);
                return false;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task<bool> RestoreAllStartupAsync(CancellationToken ct = default)
        {
            if (IsBusy) return false;
            IsBusy = true;
            try
            {
                var rb = await _transactionAdapter.RollbackAllStartupAsync(ct);
                ActiveStartupUndoCount = await _transactionAdapter.GetActiveStartupUndoCountAsync(ct);
                if (rb.Status == RollbackOperationStatus.Succeeded || rb.Status == RollbackOperationStatus.PartiallySucceeded)
                {
                    _lastStartupTransactionId = null;
                    UndoStartupSummaryText = IsRtl
                        ? $"تمت استعادة {rb.RestoredCount} تعديل بدء تشغيل."
                        : $"Restored {rb.RestoredCount} startup item(s) to original state.";
                    await LoadBootAndStartupAsync(ct);
                    _toastCallback?.Invoke(UndoStartupSummaryText, rb.FailedCount > 0);
                    return rb.FailedCount == 0;
                }

                string msg = rb.Error ?? (IsRtl ? "لا توجد تعديلات بدء تشغيل للاستعادة." : "No startup changes to restore.");
                _toastCallback?.Invoke(msg, rb.Status == RollbackOperationStatus.Failed);
                return false;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public OperationPreview BuildCleanTargetPreview(CleanTargetKind kind)
        {
            PreviewItem item = kind switch
            {
                CleanTargetKind.TemporaryFiles => new PreviewItem(
                    "clean.user-temp",
                    "clean:user-temp",
                    IsPortableMode
                        ? "User Temporary Files (>24h, Portable user scope)"
                        : "Temporary Files (>24h, User scope)",
                    _lastScan.UserTempBytes,
                    Math.Max(1, _lastScan.UserTempFiles),
                    SafetyBadgeLevel.Safe,
                    IsReversible: false,
                    TargetKind: RedListTargetKind.Generic),

                CleanTargetKind.WindowsUpdateCache => new PreviewItem(
                    BatchActionAllowlist.CleanSystemPurgeActionId,
                    "clean:update-download",
                    @"SoftwareDistribution\Download Cache (>24h)",
                    _lastScan.WindowsUpdateBytes,
                    Math.Max(1, _lastScan.WindowsUpdateFiles),
                    SafetyBadgeLevel.RequiresAdmin,
                    IsReversible: false,
                    ExpectedBefore: new StateValue.Missing(),
                    TargetKind: RedListTargetKind.Generic),

                CleanTargetKind.BrowserCaches => new PreviewItem(
                    "clean.browser-cache",
                    "clean:browser-cache",
                    "Browser Caches (Chrome, Edge, Brave, Firefox — close browser first)",
                    _lastScan.BrowserCacheBytes,
                    Math.Max(1, _lastScan.BrowserCacheFiles),
                    SafetyBadgeLevel.CloseBrowserFirst,
                    IsReversible: false,
                    TargetKind: RedListTargetKind.Generic),

                CleanTargetKind.RecycleBin => new PreviewItem(
                    "clean.recycle-bin",
                    "clean:recycle-bin",
                    "Recycle Bin (Permanent delete — cannot be undone)",
                    _lastScan.RecycleBinBytes,
                    (int)Math.Clamp(_lastScan.RecycleBinItems, 1, int.MaxValue),
                    SafetyBadgeLevel.PermanentDelete,
                    IsReversible: false,
                    TargetKind: RedListTargetKind.Generic),

                _ => new PreviewItem(
                    "clean.dev-cache",
                    "clean:dev-cache",
                    "Developer Caches (npm, NuGet, pip)",
                    _lastScan.DevCacheBytes,
                    Math.Max(1, _lastScan.DevCacheFiles),
                    SafetyBadgeLevel.RequiresConfirmation,
                    IsReversible: false,
                    TargetKind: RedListTargetKind.Generic)
            };

            return _previewEngine.CreatePreview("clean." + kind.ToString().ToLowerInvariant(), new[] { item });
        }

        private (string Title, string Badge, string Body, bool IsWarning) DescribeCleanPreview(
            CleanTargetKind kind,
            OperationPreview preview)
        {
            string sizeStr = LocalizationManager.FormatMb(preview.TotalBytes / (1024.0 * 1024.0));
            return kind switch
            {
                CleanTargetKind.TemporaryFiles => (
                    LocalizationManager.GetString("TileTempTitle", IsRtl ? "الملفات المؤقتة" : "Temporary Files"),
                    LocalizationManager.GetString("HomeBadgeSafe", IsRtl ? "آمن" : "Safe"),
                    IsRtl ? $"حذف الملفات المؤقتة الأقدم من 24 ساعة ({sizeStr})." : $"Clean temporary files older than 24 hours ({sizeStr}).",
                    false),
                CleanTargetKind.WindowsUpdateCache => (
                    LocalizationManager.GetString("CleanWuTitle", IsRtl ? "كاش تحديثات ويندوز" : "Windows Update Cache"),
                    LocalizationManager.GetString("BadgeRequiresConfirmation", IsRtl ? "يتطلب تأكيد" : "Requires confirmation"),
                    IsRtl ? $"تنظيف حزم SoftwareDistribution\\Download الأقدم من 24 ساعة ({sizeStr}) عبر المساعد الموثّق." : $"Purge SoftwareDistribution\\Download files older than 24h ({sizeStr}) via verified helper.",
                    true),
                CleanTargetKind.BrowserCaches => (
                    LocalizationManager.GetString("TileBrowserTitle", IsRtl ? "كاش المتصفحات" : "Browser Cache"),
                    LocalizationManager.GetString("BadgeCloseBrowserFirst", IsRtl ? "أغلق المتصفح أولًا" : "Close browser first"),
                    IsRtl ? $"تنظيف كاش Chrome وEdge وBrave وFirefox ({sizeStr}) بدون المساس بكلمات المرور." : $"Clean Chrome, Edge, Brave & Firefox caches ({sizeStr}); passwords untouched. Close browsers first.",
                    true),
                CleanTargetKind.RecycleBin => (
                    LocalizationManager.GetString("TileRecycleTitle", IsRtl ? "سلة المحذوفات" : "Recycle Bin"),
                    LocalizationManager.GetString("BadgePermanentDelete", IsRtl ? "حذف نهائي" : "Permanent delete"),
                    IsRtl ? $"حذف نهائي: لا يمكن استعادة العناصر من سلة المحذوفات بعد التفريغ ({sizeStr})." : $"Permanent delete: items in Recycle Bin cannot be recovered after emptying ({sizeStr}).",
                    true),
                _ => (
                    LocalizationManager.GetString("TileDevTitle", IsRtl ? "كاش المطورين" : "Developer Cache"),
                    LocalizationManager.GetString("BadgeRequiresConfirmation", IsRtl ? "يتطلب تأكيد" : "Requires confirmation"),
                    IsRtl ? $"تنظيف كاش حزم npm وNuGet وpip ({sizeStr})." : $"Clean npm, NuGet & pip package caches ({sizeStr}).",
                    true)
            };
        }

        private void ApplyScanBreakdown(CleanScanBreakdown scan)
        {
            TempDetailsText = IsRtl
                ? $"{scan.UserTempFiles} ملف مؤقت (\u200E{scan.UserTempBytes / (1024.0 * 1024.0):F1} MB\u200E)"
                : $"{scan.UserTempFiles} temp files (\u200E{scan.UserTempBytes / (1024.0 * 1024.0):F1} MB\u200E)";

            WindowsUpdateDetailsText = IsPortableMode
                ? LocalizationManager.GetString("CleanDisabledPortable", IsRtl ? "معطّل في الوضع المحمول (يتطلب مسؤول)" : "Disabled in Portable mode (Admin required)")
                : (IsRtl
                    ? $"{scan.WindowsUpdateFiles} حزمة (\u200E{scan.WindowsUpdateBytes / (1024.0 * 1024.0):F1} MB\u200E)"
                    : $"{scan.WindowsUpdateFiles} packages (\u200E{scan.WindowsUpdateBytes / (1024.0 * 1024.0):F1} MB\u200E)");

            BrowserDetailsText = IsRtl
                ? $"{scan.BrowserCacheFiles} ملف كاش (\u200E{scan.BrowserCacheBytes / (1024.0 * 1024.0):F1} MB\u200E)"
                : $"{scan.BrowserCacheFiles} cache files (\u200E{scan.BrowserCacheBytes / (1024.0 * 1024.0):F1} MB\u200E)";

            RecycleBinDetailsText = IsRtl
                ? $"{scan.RecycleBinItems} عنصر (\u200E{scan.RecycleBinBytes / (1024.0 * 1024.0):F1} MB\u200E)"
                : $"{scan.RecycleBinItems} items (\u200E{scan.RecycleBinBytes / (1024.0 * 1024.0):F1} MB\u200E)";

            DevCacheDetailsText = IsRtl
                ? $"npm, NuGet, pip ({scan.DevCacheFiles} ملف، \u200E{scan.DevCacheBytes / (1024.0 * 1024.0):F1} MB\u200E)"
                : $"npm, NuGet, pip ({scan.DevCacheFiles} files, \u200E{scan.DevCacheBytes / (1024.0 * 1024.0):F1} MB\u200E)";

            UpdateTotalSummaryText();
        }

        private void UpdateTotalSummaryText()
        {
            double totalMb = Math.Round(TotalReclaimableBytes / (1024.0 * 1024.0), 1);
            int items = _lastScan.TotalItems;
            ScanSummaryText = IsRtl
                ? $"الإجمالي القابل للاسترداد: \u200E{totalMb:F1} MB\u200E ({items} عنصر)"
                : $"Found: \u200E{totalMb:F1} MB\u200E reclaimable ({items} items)";
            OnPropertyChanged(nameof(TotalReclaimableBytes));
        }

        private void UpdateRowAfterSuccess(CleanTargetKind kind, CleanupResult result)
        {
            switch (kind)
            {
                case CleanTargetKind.TemporaryFiles:
                    _lastScan = _lastScan with { UserTempBytes = 0, UserTempFiles = 0 };
                    TempDetailsText = LocalizationManager.GetString("TxtTempDetailsCleaned", IsRtl ? "تم تنظيف الملفات المؤقتة" : "Temporary files cleaned");
                    break;
                case CleanTargetKind.BrowserCaches:
                    _lastScan = _lastScan with { BrowserCacheBytes = 0, BrowserCacheFiles = 0 };
                    BrowserDetailsText = LocalizationManager.GetString("TxtBrowserDetailsCleaned", IsRtl ? "تم تنظيف كاش المتصفح" : "Browser cache cleaned");
                    break;
                case CleanTargetKind.RecycleBin:
                    _lastScan = _lastScan with { RecycleBinBytes = 0, RecycleBinItems = 0 };
                    RecycleBinDetailsText = IsRtl ? "0 عنصر (0.0 MB)" : "0 items (0.0 MB)";
                    break;
                case CleanTargetKind.DeveloperCaches:
                    _lastScan = _lastScan with { DevCacheBytes = 0, DevCacheFiles = 0 };
                    DevCacheDetailsText = LocalizationManager.GetString("TxtDevDetailsCleaned", IsRtl ? "تم تنظيف كاش المطورين" : "Developer cache cleaned");
                    break;
            }
            UpdateTotalSummaryText();
        }

        private void ApplyBootInfo(BootPerformanceInfo boot)
        {
            var fmtCulture = LocalizationManager.GetActiveFormattingCulture();
            BiosTimeText = boot.BiosTimeSeconds.HasValue
                ? $"{boot.BiosTimeSeconds.Value.ToString("F1", CultureInfo.InvariantCulture)}s"
                : "--";
            BootDurationText = boot.MainPathBootSeconds.HasValue
                ? $"{boot.MainPathBootSeconds.Value.ToString("F1", CultureInfo.InvariantCulture)}s"
                : "--";
            AppsDelayText = (boot.IsMeasured && boot.ActiveAppsDelaySeconds.HasValue)
                ? $"+{boot.ActiveAppsDelaySeconds.Value.ToString("F1", CultureInfo.InvariantCulture)}s"
                : "--";

            BootedAtText = boot.LastBootUpTime.HasValue
                ? string.Format(
                    LocalizationManager.GetString("BootAtFormat", IsRtl ? "تم الإقلاع في {0}" : "Booted at {0}"),
                    boot.LastBootUpTime.Value.ToString("g", fmtCulture))
                : "--";

            UptimeText = boot.Uptime.HasValue
                ? string.Format(
                    LocalizationManager.GetString("BootUptimeFormat", IsRtl ? "وقت التشغيل: {0}" : "Uptime: {0}"),
                    $"{(int)boot.Uptime.Value.TotalHours}h {boot.Uptime.Value.Minutes}m")
                : "--";

            IsBootCacheStale = boot.IsCacheStale;
            if (boot.IsMeasured && !string.IsNullOrWhiteSpace(boot.RatingText))
            {
                BootRatingText = boot.IsCacheStale ? $"{boot.RatingText}*" : boot.RatingText;
                BootRatingSeverity = boot.IsCacheStale
                    ? "Moderate"
                    : boot.Rating switch
                    {
                        "Slow" => "Slow",
                        "Moderate" => "Moderate",
                        _ => "Optimal"
                    };
            }
            else
            {
                BootRatingText = LocalizationManager.GetString("BootNA", IsRtl ? "غير متوفر" : "N/A");
                BootRatingSeverity = "Neutral";
            }

            BootRecommendationText = string.IsNullOrWhiteSpace(boot.Recommendation)
                ? LocalizationManager.GetString("TxtBootTipDefault", IsRtl ? "قائمة بدء التشغيل جاهزة." : "Startup list ready.")
                : boot.Recommendation;
        }

        private void UpdateStartupSummary()
        {
            int activeCount = StartupEntries.Count(e => e.IsEnabled);
            int protectedCount = StartupEntries.Count(e => e.IsLockedProtected || e.IsSystemManaged);
            StartupSummaryText = IsRtl
                ? $"{activeCount} مفعّل من {StartupEntries.Count} • {protectedCount} محمي"
                : $"{activeCount} enabled of {StartupEntries.Count} • {protectedCount} protected";
        }

        private Task RecordNonReversibleAuditAsync(
            string category,
            string targetId,
            string actionId,
            string titleKey,
            string afterSummary,
            CancellationToken ct)
        {
            var record = new TransactionRecord(
                TransactionId: Guid.NewGuid(),
                BatchGroupId: Guid.NewGuid(),
                TimestampUtc: _clock(),
                Category: category,
                TargetId: targetId,
                ActionId: actionId,
                DisplayTitleKey: titleKey,
                BeforeState: new StateValue.Missing(),
                AfterState: new StateValue.Text(afterSummary),
                IsReversible: false,
                Status: TransactionRecordStatus.Applied);
            return _transactionAdapter.RecordBatchAsync(new[] { record }, ct);
        }

        private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (Equals(field, value))
                return false;

            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
