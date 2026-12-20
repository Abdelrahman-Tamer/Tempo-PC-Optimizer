using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;
using Tempo.Services.Safety;

namespace Tempo.ViewModels
{
    public sealed record HomeTelemetrySnapshot(
        float CpuPercent,
        float? CpuTempC,
        float CpuClockGhz,
        double RamTotalGb,
        double RamUsedGb,
        double RamFreeGb,
        double RamPercent,
        double? StorageFreeGb = null,
        double? StorageTotalGb = null,
        double? StorageUsedPercent = null);

    public sealed record HomeQuickActionCounters(
        long TempBytes,
        int TempItemCount,
        int StartupEnabledCount,
        long RecycleBinBytes,
        long RecycleBinItemCount,
        int HistoryTransactionCount);

    public sealed record HomeSmartCareExecutionResult(
        double RamFreedMb,
        double TempFreedMb,
        int DeletedTempFiles,
        bool SkippedElevatedScope,
        bool UsedElevation,
        IReadOnlyList<TransactionRecord> RecordedTransactions,
        string? Warning = null);

    public interface IHomeCleanupAdapter
    {
        Task<HomeSmartCareExecutionResult> ExecuteSmartCareAsync(
            bool isPortableMode,
            OperationPreview approvedPreview,
            CancellationToken ct = default);

        Task<CleanupResult> ExecuteTempCleanAsync(
            bool isPortableMode,
            OperationPreview approvedPreview,
            CancellationToken ct = default);

        Task<CleanupResult> ExecuteRecycleBinEmptyAsync(
            OperationPreview approvedPreview,
            CancellationToken ct = default);
    }

    public interface IHomeTransactionAdapter
    {
        Task RecordBatchAsync(IEnumerable<TransactionRecord> records, CancellationToken ct = default);
        Task<int> GetCountAsync(CancellationToken ct = default);
        Task<RollbackExecutionResult> RollbackGroupAsync(Guid batchGroupId, CancellationToken ct = default);
    }

    public interface IHomePreviewHost
    {
        Task<bool> ShowPreviewAsync(
            OperationPreview preview,
            string title,
            string badgeText,
            string summaryBody,
            bool isWarning);
    }

    public sealed class OptimizationEngineHomeAdapter : IHomeTransactionAdapter
    {
        private readonly OptimizationTransactionEngine _engine;

        public OptimizationEngineHomeAdapter(OptimizationTransactionEngine engine)
            => _engine = engine ?? throw new ArgumentNullException(nameof(engine));

        public async Task RecordBatchAsync(IEnumerable<TransactionRecord> records, CancellationToken ct = default)
            => await _engine.RecordBatchAsync(records, ct);

        public async Task<int> GetCountAsync(CancellationToken ct = default)
        {
            var history = await _engine.GetHistoryAsync(ct);
            return history.Count;
        }

        public Task<RollbackExecutionResult> RollbackGroupAsync(Guid batchGroupId, CancellationToken ct = default)
            => _engine.RollbackGroupAsync(batchGroupId, ct);
    }

    /// <summary>
    /// Home page view model: real live telemetry (zero placebo), Preview-as-Contract
    /// gating for Smart Care / Temp / Recycle Bin, transaction logging + inline Undo,
    /// Portable mode fail-closed enforcement, and Quick Actions counters/navigation.
    /// </summary>
    public sealed class HomeViewModel : INotifyPropertyChanged
    {
        private readonly PreviewContractEngine _previewEngine;
        private readonly IHomeCleanupAdapter _cleanupAdapter;
        private readonly IHomeTransactionAdapter _transactionAdapter;
        private readonly IHomePreviewHost _previewHost;
        private readonly Action _navigateToStartup;
        private readonly Action _navigateToHistory;
        private readonly Action<string, bool>? _toastCallback;
        private readonly Func<bool> _isPortableProvider;
        private readonly Func<DateTimeOffset> _clock;

        private bool _isRunning;
        private bool _isSuccess;
        private bool _canUndo;
        private Guid? _lastBatchGroupId;
        private string _undoSummaryText = string.Empty;
        private string _lastRunDeltaText = string.Empty;
        private string _portableNoticeText = string.Empty;
        private bool _hasPortableNotice;
        private string _reclaimableJunkText = string.Empty;
        private string _estimatedDurationText = string.Empty;

        private int _loadPercent;
        private string _loadPercentText = "--";
        private string _loadStatusText = string.Empty;
        private string _loadSeverity = "Optimal";

        private double _cpuPercentValue;
        private string _cpuPercentText = "--";
        private string _cpuSecondaryText = "--";
        private double _ramPercentValue;
        private string _ramPercentText = "--";
        private string _ramUsageText = "--";
        private double _storageUsedPercentValue;
        private string _storageFreeSummaryText = "--";

        private long _tempBytes;
        private int _tempItemCount;
        private int _startupEnabledCount;
        private long _recycleBinBytes;
        private long _recycleBinItemCount;
        private int _historyTransactionCount;

        private string _tempSizeText = string.Empty;
        private string _startupCountText = "--";
        private string _recycleBinSizeText = "0.0 MB";
        private string _historyCountText = "0";

        public event PropertyChangedEventHandler? PropertyChanged;

        public HomeViewModel(
            PreviewContractEngine previewEngine,
            IHomeCleanupAdapter cleanupAdapter,
            IHomeTransactionAdapter transactionAdapter,
            IHomePreviewHost previewHost,
            Action navigateToStartup,
            Action navigateToHistory,
            Func<bool> isPortableProvider,
            Action<string, bool>? toastCallback = null,
            Func<DateTimeOffset>? clock = null)
        {
            _previewEngine = previewEngine ?? throw new ArgumentNullException(nameof(previewEngine));
            _cleanupAdapter = cleanupAdapter ?? throw new ArgumentNullException(nameof(cleanupAdapter));
            _transactionAdapter = transactionAdapter ?? throw new ArgumentNullException(nameof(transactionAdapter));
            _previewHost = previewHost ?? throw new ArgumentNullException(nameof(previewHost));
            _navigateToStartup = navigateToStartup ?? throw new ArgumentNullException(nameof(navigateToStartup));
            _navigateToHistory = navigateToHistory ?? throw new ArgumentNullException(nameof(navigateToHistory));
            _isPortableProvider = isPortableProvider ?? throw new ArgumentNullException(nameof(isPortableProvider));
            _toastCallback = toastCallback;
            _clock = clock ?? (() => DateTimeOffset.UtcNow);

            _reclaimableJunkText = LocalizationManager.GetString("TxtReadyForBoost", IsRtl ? "جاهز للتنظيف" : "Ready to clean");
            _estimatedDurationText = LocalizationManager.GetString("TxtLessThanSecond", IsRtl ? "أقل من ثانية" : "Instant");
            _tempSizeText = LocalizationManager.GetString("TxtReady", IsRtl ? "جاهز" : "Ready");
            _loadStatusText = LocalizationManager.GetString("HomeLoadOptimal", IsRtl ? "استهلاك الموارد: منخفض ومستقر" : "Resource Usage: Low & Optimal");
            RefreshPortableNotice();
            RefreshLocalizedLabels();
        }

        private static bool IsRtl => string.Equals(LocalizationManager.CurrentLanguage, "ar", StringComparison.OrdinalIgnoreCase);

        public bool IsRunning
        {
            get => _isRunning;
            private set => SetField(ref _isRunning, value);
        }

        public bool IsSuccess
        {
            get => _isSuccess;
            private set => SetField(ref _isSuccess, value);
        }

        public bool CanUndo
        {
            get => _canUndo;
            private set => SetField(ref _canUndo, value);
        }

        public Guid? LastBatchGroupId
        {
            get => _lastBatchGroupId;
            private set => SetField(ref _lastBatchGroupId, value);
        }

        public string UndoSummaryText
        {
            get => _undoSummaryText;
            private set => SetField(ref _undoSummaryText, value);
        }

        public string LastRunDeltaText
        {
            get => _lastRunDeltaText;
            private set => SetField(ref _lastRunDeltaText, value);
        }

        public string PortableNoticeText
        {
            get => _portableNoticeText;
            private set => SetField(ref _portableNoticeText, value);
        }

        public bool HasPortableNotice
        {
            get => _hasPortableNotice;
            private set => SetField(ref _hasPortableNotice, value);
        }

        public string ReclaimableJunkText
        {
            get => _reclaimableJunkText;
            private set => SetField(ref _reclaimableJunkText, value);
        }

        public string EstimatedDurationText
        {
            get => _estimatedDurationText;
            private set => SetField(ref _estimatedDurationText, value);
        }

        public int LoadPercent
        {
            get => _loadPercent;
            private set => SetField(ref _loadPercent, value);
        }

        public string LoadPercentText
        {
            get => _loadPercentText;
            private set => SetField(ref _loadPercentText, value);
        }

        public string LoadStatusText
        {
            get => _loadStatusText;
            private set => SetField(ref _loadStatusText, value);
        }

        public string LoadSeverity
        {
            get => _loadSeverity;
            private set => SetField(ref _loadSeverity, value);
        }

        public double CpuPercentValue
        {
            get => _cpuPercentValue;
            private set => SetField(ref _cpuPercentValue, value);
        }

        public string CpuPercentText
        {
            get => _cpuPercentText;
            private set => SetField(ref _cpuPercentText, value);
        }

        public string CpuSecondaryText
        {
            get => _cpuSecondaryText;
            private set => SetField(ref _cpuSecondaryText, value);
        }

        public double RamPercentValue
        {
            get => _ramPercentValue;
            private set => SetField(ref _ramPercentValue, value);
        }

        public string RamPercentText
        {
            get => _ramPercentText;
            private set => SetField(ref _ramPercentText, value);
        }

        public string RamUsageText
        {
            get => _ramUsageText;
            private set => SetField(ref _ramUsageText, value);
        }

        public double StorageUsedPercentValue
        {
            get => _storageUsedPercentValue;
            private set => SetField(ref _storageUsedPercentValue, value);
        }

        public string StorageFreeSummaryText
        {
            get => _storageFreeSummaryText;
            private set => SetField(ref _storageFreeSummaryText, value);
        }

        public string TempSizeText
        {
            get => _tempSizeText;
            private set => SetField(ref _tempSizeText, value);
        }

        public string StartupCountText
        {
            get => _startupCountText;
            private set => SetField(ref _startupCountText, value);
        }

        public string RecycleBinSizeText
        {
            get => _recycleBinSizeText;
            private set => SetField(ref _recycleBinSizeText, value);
        }

        public string HistoryCountText
        {
            get => _historyCountText;
            private set => SetField(ref _historyCountText, value);
        }

        public int HistoryTransactionCount
        {
            get => _historyTransactionCount;
            private set => SetField(ref _historyTransactionCount, value);
        }

        public void RefreshPortableNotice()
        {
            bool portable = _isPortableProvider();
            HasPortableNotice = portable;
            PortableNoticeText = portable
                ? LocalizationManager.GetString(
                    "HomePortableSkippedNotice",
                    IsRtl ? "الوضع المحمول: نطاق المستخدم فقط (تم تخطي ملفات النظام وطلب المسؤول)."
                          : "Portable mode: user-scope only (system temp & UAC skipped).")
                : string.Empty;
        }

        public void ApplyTelemetry(HomeTelemetrySnapshot snapshot)
        {
            double cpu = Math.Clamp(snapshot.CpuPercent, 0, 100);
            double ram = Math.Clamp(snapshot.RamPercent, 0, 100);

            CpuPercentValue = cpu;
            CpuPercentText = LocalizationManager.FormatPercent(cpu);
            CpuSecondaryText = FormatCpuSecondary(snapshot.CpuTempC, snapshot.CpuClockGhz);

            RamPercentValue = ram;
            RamPercentText = LocalizationManager.FormatPercent(ram);
            RamUsageText = LocalizationManager.FormatRamSummary(snapshot.RamUsedGb, snapshot.RamTotalGb);

            int load = (int)Math.Clamp(Math.Round((cpu + ram) * 0.5), 0, 100);
            LoadPercent = load;
            LoadPercentText = $"{load}%";

            if (load <= 50)
            {
                LoadSeverity = "Optimal";
                LoadStatusText = LocalizationManager.GetString(
                    "HomeLoadOptimal",
                    IsRtl ? "استهلاك الموارد: منخفض ومستقر" : "Resource Usage: Low & Optimal");
            }
            else if (load <= 80)
            {
                LoadSeverity = "Moderate";
                LoadStatusText = LocalizationManager.GetString(
                    "HomeLoadModerate",
                    IsRtl ? "استهلاك الموارد: متوسط" : "Resource Usage: Moderate");
            }
            else
            {
                LoadSeverity = "High";
                LoadStatusText = LocalizationManager.GetString(
                    "HomeLoadHigh",
                    IsRtl ? "استهلاك الموارد: مرتفع" : "Resource Usage: High Load");
            }

            if (snapshot.StorageFreeGb.HasValue && snapshot.StorageTotalGb.HasValue && snapshot.StorageTotalGb.Value > 0)
            {
                double free = Math.Max(0, snapshot.StorageFreeGb.Value);
                double total = Math.Max(0, snapshot.StorageTotalGb.Value);
                double usedPct = snapshot.StorageUsedPercent ?? Math.Clamp(((total - free) / total) * 100.0, 0, 100);
                StorageUsedPercentValue = Math.Clamp(usedPct, 0, 100);
                string format = LocalizationManager.GetString(
                    "HomeStorageSummaryFormat",
                    IsRtl ? "{0} متاح من أصل {1}" : "{0} free of {1}");
                string freeText = $"\u200E{free:F1} GB\u200E";
                string totalText = $"\u200E{total:F1} GB\u200E";
                StorageFreeSummaryText = string.Format(CultureInfo.InvariantCulture, format, freeText, totalText);
            }
        }

        public void ApplyCounters(HomeQuickActionCounters counters)
        {
            _tempBytes = Math.Max(0, counters.TempBytes);
            _tempItemCount = Math.Max(0, counters.TempItemCount);
            _startupEnabledCount = Math.Max(0, counters.StartupEnabledCount);
            _recycleBinBytes = Math.Max(0, counters.RecycleBinBytes);
            _recycleBinItemCount = Math.Max(0, counters.RecycleBinItemCount);
            HistoryTransactionCount = Math.Max(0, counters.HistoryTransactionCount);

            long totalReclaimable = _tempBytes + _recycleBinBytes;
            ReclaimableJunkText = totalReclaimable > 0
                ? LocalizationManager.FormatMb(totalReclaimable / (1024.0 * 1024.0))
                : LocalizationManager.GetString("TxtReadyForBoost", IsRtl ? "جاهز للتنظيف" : "Ready to clean");

            TempSizeText = _tempBytes > 0
                ? LocalizationManager.FormatMb(_tempBytes / (1024.0 * 1024.0))
                : LocalizationManager.GetString("TxtReady", IsRtl ? "جاهز" : "Ready");

            StartupCountText = string.Format(
                CultureInfo.InvariantCulture,
                LocalizationManager.GetString("StartupActiveCountFormat", IsRtl ? "{0} مفعّل" : "{0} Active"),
                _startupEnabledCount);

            RecycleBinSizeText = LocalizationManager.FormatMb(_recycleBinBytes / (1024.0 * 1024.0));
            HistoryCountText = string.Format(
                CultureInfo.InvariantCulture,
                LocalizationManager.GetString("HomeHistoryCountFormat", IsRtl ? "{0} معاملة" : "{0} logged"),
                HistoryTransactionCount);
        }

        public void UpdateHistoryCount(int count)
        {
            HistoryTransactionCount = Math.Max(0, count);
            HistoryCountText = string.Format(
                CultureInfo.InvariantCulture,
                LocalizationManager.GetString("HomeHistoryCountFormat", IsRtl ? "{0} معاملة" : "{0} logged"),
                HistoryTransactionCount);
        }

        public void RefreshLocalizedLabels()
        {
            EstimatedDurationText = LocalizationManager.GetString("TxtLessThanSecond", IsRtl ? "أقل من ثانية" : "Instant");
            RefreshPortableNotice();
            StartupCountText = string.Format(
                CultureInfo.InvariantCulture,
                LocalizationManager.GetString("StartupActiveCountFormat", IsRtl ? "{0} مفعّل" : "{0} Active"),
                _startupEnabledCount);
            HistoryCountText = string.Format(
                CultureInfo.InvariantCulture,
                LocalizationManager.GetString("HomeHistoryCountFormat", IsRtl ? "{0} معاملة" : "{0} logged"),
                HistoryTransactionCount);
            LoadStatusText = LoadSeverity switch
            {
                "High" => LocalizationManager.GetString("HomeLoadHigh", IsRtl ? "استهلاك الموارد: مرتفع" : "Resource Usage: High Load"),
                "Moderate" => LocalizationManager.GetString("HomeLoadModerate", IsRtl ? "استهلاك الموارد: متوسط" : "Resource Usage: Moderate"),
                _ => LocalizationManager.GetString("HomeLoadOptimal", IsRtl ? "استهلاك الموارد: منخفض ومستقر" : "Resource Usage: Low & Optimal")
            };
        }

        public OperationPreview BuildSmartCarePreview(bool isPortableMode)
        {
            var items = new List<PreviewItem>
            {
                new(
                    ActionId: "home.user-temp.clean",
                    TargetId: "user-temp",
                    DisplayName: isPortableMode
                        ? "User Temporary Files (Portable — user scope only)"
                        : "User Temporary Files (older than 24 hours)",
                    ByteCount: _tempBytes,
                    ItemCount: Math.Max(1, _tempItemCount),
                    SafetyBadge: SafetyBadgeLevel.Safe,
                    IsReversible: false,
                    TargetKind: RedListTargetKind.Generic),
                new(
                    ActionId: "home.ram.trim",
                    TargetId: "idle-working-sets",
                    DisplayName: "Trim Idle Process Working Sets (Top 10, >40 MB)",
                    ByteCount: 0,
                    ItemCount: 1,
                    SafetyBadge: SafetyBadgeLevel.Safe,
                    IsReversible: false,
                    TargetKind: RedListTargetKind.Generic)
            };

            return _previewEngine.CreatePreview("home.smart-care", items);
        }

        public OperationPreview BuildTempCleanPreview(bool isPortableMode)
        {
            var items = new List<PreviewItem>
            {
                new(
                    ActionId: "home.user-temp.clean",
                    TargetId: "user-temp",
                    DisplayName: isPortableMode
                        ? "User Temporary Files (Portable — zero UAC)"
                        : "Temporary Files (older than 24 hours)",
                    ByteCount: _tempBytes,
                    ItemCount: Math.Max(1, _tempItemCount),
                    SafetyBadge: SafetyBadgeLevel.Safe,
                    IsReversible: false,
                    TargetKind: RedListTargetKind.Generic)
            };

            return _previewEngine.CreatePreview("home.temp-clean", items);
        }

        public OperationPreview BuildRecycleBinPreview()
        {
            var items = new List<PreviewItem>
            {
                new(
                    ActionId: "home.recycle-bin.empty",
                    TargetId: "recycle-bin",
                    DisplayName: "Recycle Bin (Permanent delete)",
                    ByteCount: _recycleBinBytes,
                    ItemCount: (int)Math.Clamp(_recycleBinItemCount, 0, int.MaxValue),
                    SafetyBadge: SafetyBadgeLevel.PermanentDelete,
                    IsReversible: false,
                    TargetKind: RedListTargetKind.Generic)
            };

            return _previewEngine.CreatePreview("home.recycle-bin", items);
        }

        public async Task<bool> RunSmartCareAsync(CancellationToken ct = default)
        {
            if (IsRunning) return false;

            bool isPortable = _isPortableProvider();
            RefreshPortableNotice();

            OperationPreview preview = BuildSmartCarePreview(isPortable);
            string title = LocalizationManager.GetString("HomeSmartCarePreviewTitle", IsRtl ? "معاينة التنظيف والتسريع" : "Clean & Boost Preview");
            string badge = LocalizationManager.GetString("HomeBadgeSafe", IsRtl ? "آمن" : "Safe");
            string body = FormatPreviewBody(preview, isPortable, extraWarning: null);

            bool confirmed = await _previewHost.ShowPreviewAsync(preview, title, badge, body, isWarning: false);
            if (!confirmed)
            {
                _toastCallback?.Invoke(
                    LocalizationManager.GetString("HomeSmartCareCancelledToast", IsRtl ? "تم إلغاء المعاينة — لم يتم إجراء أي تغييرات." : "Preview cancelled — zero changes made."),
                    false);
                return false;
            }

            PreviewValidationResult validation = _previewEngine.ValidateForExecution(preview, preview.Items);
            if (!validation.IsValid)
            {
                _toastCallback?.Invoke(validation.Error ?? "Preview contract validation failed.", true);
                return false;
            }

            IsRunning = true;
            IsSuccess = false;
            try
            {
                HomeSmartCareExecutionResult result = await _cleanupAdapter.ExecuteSmartCareAsync(isPortable, preview, ct);
                Guid batchGroupId = Guid.NewGuid();
                IReadOnlyList<TransactionRecord> records = result.RecordedTransactions.Count > 0
                    ? result.RecordedTransactions.Select(r => r with { BatchGroupId = r.BatchGroupId == Guid.Empty ? batchGroupId : r.BatchGroupId }).ToList()
                    : new[]
                    {
                        new TransactionRecord(
                            TransactionId: Guid.NewGuid(),
                            BatchGroupId: batchGroupId,
                            TimestampUtc: _clock(),
                            Category: "home.smart-care",
                            TargetId: "user-temp+ram",
                            ActionId: "home.smart-care.run",
                            DisplayTitleKey: "HomeSmartCarePreviewTitle",
                            BeforeState: new StateValue.Text($"tempBytes={_tempBytes};portable={isPortable}"),
                            AfterState: new StateValue.Text($"ramFreedMb={result.RamFreedMb:F1};tempFreedMb={result.TempFreedMb:F1};deleted={result.DeletedTempFiles};elevatedSkipped={result.SkippedElevatedScope}"),
                            IsReversible: false,
                            Status: TransactionRecordStatus.Applied)
                    };

                await _transactionAdapter.RecordBatchAsync(records, ct);
                int totalCount = await _transactionAdapter.GetCountAsync(ct);
                UpdateHistoryCount(totalCount);

                Guid effectiveGroupId = records[0].BatchGroupId;
                bool hasReversible = records.Any(r => r.IsReversible && r.Status == TransactionRecordStatus.Applied);
                CanUndo = hasReversible;
                LastBatchGroupId = hasReversible ? effectiveGroupId : null;
                UndoSummaryText = hasReversible
                    ? (IsRtl
                        ? $"تم تسجيل {records.Count(r => r.IsReversible)} تعديل قابل للتراجع."
                        : $"{records.Count(r => r.IsReversible)} reversible change(s) logged.")
                    : LocalizationManager.GetString(
                        "HomeNonReversibleSummary",
                        IsRtl ? "تنظيف المؤقت وتحرير الذاكرة غير قابلين للتراجع؛ تم تسجيلهما للمراجعة."
                              : "Temp purge and RAM trim are not reversible; logged for audit.");

                string format = LocalizationManager.GetString(
                    "HomeSmartCareCompletedFormat",
                    IsRtl ? "تم التسريع: تحرير {0} رام و {1} مؤقت" : "Boosted: {0} RAM & {1} temp freed");
                string ramStr = LocalizationManager.FormatMb(result.RamFreedMb);
                string tempStr = LocalizationManager.FormatMb(result.TempFreedMb);
                LastRunDeltaText = string.Format(CultureInfo.InvariantCulture, format, ramStr, tempStr);

                if (result.SkippedElevatedScope || isPortable)
                {
                    HasPortableNotice = true;
                }

                TempSizeText = LocalizationManager.GetString("HomeCleanedStatus", IsRtl ? "تم التنظيف" : "Cleaned");
                IsSuccess = true;
                _toastCallback?.Invoke(LastRunDeltaText, false);
                return true;
            }
            finally
            {
                IsRunning = false;
            }
        }

        public async Task<bool> RunQuickTempCleanAsync(CancellationToken ct = default)
        {
            if (IsRunning) return false;

            bool isPortable = _isPortableProvider();
            OperationPreview preview = BuildTempCleanPreview(isPortable);
            string title = LocalizationManager.GetString("HomeTempPreviewTitle", IsRtl ? "تنظيف الملفات المؤقتة" : "Clean Temporary Files");
            string badge = LocalizationManager.GetString("HomeBadgeSafe", IsRtl ? "آمن" : "Safe");
            string body = FormatPreviewBody(preview, isPortable, extraWarning: null);

            bool confirmed = await _previewHost.ShowPreviewAsync(preview, title, badge, body, isWarning: false);
            if (!confirmed)
            {
                return false;
            }

            PreviewValidationResult validation = _previewEngine.ValidateForExecution(preview, preview.Items);
            if (!validation.IsValid)
            {
                _toastCallback?.Invoke(validation.Error ?? "Preview contract validation failed.", true);
                return false;
            }

            IsRunning = true;
            try
            {
                CleanupResult res = await _cleanupAdapter.ExecuteTempCleanAsync(isPortable, preview, ct);
                TempSizeText = LocalizationManager.GetString("HomeCleanedStatus", IsRtl ? "تم التنظيف" : "Cleaned");
                _toastCallback?.Invoke(res.Message, !res.Success);
                return res.Success;
            }
            finally
            {
                IsRunning = false;
            }
        }

        public async Task<bool> RunEmptyRecycleBinAsync(CancellationToken ct = default)
        {
            if (IsRunning) return false;

            if (_recycleBinItemCount <= 0)
            {
                _toastCallback?.Invoke(
                    LocalizationManager.GetString("HomeRecycleEmptyToast", IsRtl ? "سلة المحذوفات فارغة بالفعل (0 عنصر)." : "Recycle Bin is already empty (0 items)."),
                    false);
                return false;
            }

            OperationPreview preview = BuildRecycleBinPreview();
            string title = LocalizationManager.GetString("HomeRecyclePreviewTitle", IsRtl ? "تفريغ سلة المحذوفات" : "Empty Recycle Bin");
            string badge = LocalizationManager.GetString("BadgePermanentDelete", IsRtl ? "حذف نهائي" : "Permanent delete");
            string warn = LocalizationManager.GetString(
                "HomeRecyclePermanentWarning",
                IsRtl ? "حذف نهائي: لا يمكن استعادة الملفات من سلة المحذوفات بعد التفريغ."
                      : "Permanent delete: items in the Recycle Bin cannot be recovered after emptying.");
            string body = FormatPreviewBody(preview, isPortable: false, extraWarning: warn);

            bool confirmed = await _previewHost.ShowPreviewAsync(preview, title, badge, body, isWarning: true);
            if (!confirmed)
            {
                return false;
            }

            PreviewValidationResult validation = _previewEngine.ValidateForExecution(preview, preview.Items);
            if (!validation.IsValid)
            {
                _toastCallback?.Invoke(validation.Error ?? "Preview contract validation failed.", true);
                return false;
            }

            IsRunning = true;
            try
            {
                CleanupResult res = await _cleanupAdapter.ExecuteRecycleBinEmptyAsync(preview, ct);
                _toastCallback?.Invoke(res.Message, !res.Success);
                return res.Success;
            }
            finally
            {
                IsRunning = false;
            }
        }

        public async Task<bool> UndoLastSmartCareAsync(CancellationToken ct = default)
        {
            if (!CanUndo || !LastBatchGroupId.HasValue || IsRunning)
            {
                return false;
            }

            IsRunning = true;
            try
            {
                RollbackExecutionResult rollback = await _transactionAdapter.RollbackGroupAsync(LastBatchGroupId.Value, ct);
                int totalCount = await _transactionAdapter.GetCountAsync(ct);
                UpdateHistoryCount(totalCount);

                if (rollback.Status == RollbackOperationStatus.Succeeded)
                {
                    CanUndo = false;
                    LastBatchGroupId = null;
                    string msg = string.Format(
                        CultureInfo.InvariantCulture,
                        LocalizationManager.GetString("HomeUndoRestoredToast", IsRtl ? "تمت استعادة {0} تعديل قابل للتراجع." : "Restored {0} reversible change(s)."),
                        rollback.RestoredCount);
                    UndoSummaryText = msg;
                    _toastCallback?.Invoke(msg, false);
                    return true;
                }

                if (rollback.Status == RollbackOperationStatus.PartiallySucceeded)
                {
                    string msg = string.Format(
                        CultureInfo.InvariantCulture,
                        LocalizationManager.GetString("HomeUndoPartialToast", IsRtl ? "تمت استعادة {0}، وفشل {1}." : "Restored {0}, failed {1}."),
                        rollback.RestoredCount,
                        rollback.FailedCount);
                    UndoSummaryText = msg;
                    _toastCallback?.Invoke(msg, true);
                    return false;
                }

                string failMsg = rollback.Error ?? LocalizationManager.GetString("HomeUndoFailedToast", IsRtl ? "تعذر استعادة الحالة السابقة." : "Could not restore previous state.");
                UndoSummaryText = failMsg;
                _toastCallback?.Invoke(failMsg, true);
                return false;
            }
            finally
            {
                IsRunning = false;
            }
        }

        public void NavigateToStartup() => _navigateToStartup();

        public void NavigateToHistory() => _navigateToHistory();

        public static string FormatCpuSecondary(float? tempC, float clockGhz)
        {
            bool hasClock = clockGhz > 0.05f;
            string clockStr = hasClock ? $"{clockGhz:F2} GHz" : string.Empty;

            if (tempC.HasValue && hasClock)
                return $"{tempC.Value:F0}°C | {clockStr}";

            if (tempC.HasValue)
                return $"{tempC.Value:F0}°C";

            if (hasClock)
                return string.Format(
                    CultureInfo.InvariantCulture,
                    LocalizationManager.GetString("HomeTempUnavailableFallback", IsRtl ? "التردد: {0}" : "Clock: {0}"),
                    clockStr);

            return LocalizationManager.GetString("HomeClockUnavailable", IsRtl ? "المستشعر غير متاح" : "Sensor unavailable");
        }

        private static string FormatPreviewBody(OperationPreview preview, bool isPortable, string? extraWarning)
        {
            var lines = new List<string>();
            if (!string.IsNullOrWhiteSpace(extraWarning))
            {
                lines.Add(extraWarning);
                lines.Add(string.Empty);
            }

            foreach (var item in preview.Items)
            {
                string sizeStr = item.ByteCount > 0 ? $" ({LocalizationManager.FormatMb(item.ByteCount / (1024.0 * 1024.0))})" : string.Empty;
                string revStr = item.IsReversible
                    ? LocalizationManager.GetString("HomeBadgeReversible", IsRtl ? "قابل للتراجع" : "Reversible")
                    : (item.SafetyBadge == SafetyBadgeLevel.PermanentDelete
                        ? LocalizationManager.GetString("BadgePermanentDelete", IsRtl ? "حذف نهائي" : "Permanent delete")
                        : LocalizationManager.GetString("HomeBadgeSafe", IsRtl ? "آمن" : "Safe"));
                lines.Add($"• {item.DisplayName}{sizeStr} [{revStr}]");
            }

            if (isPortable)
            {
                lines.Add(string.Empty);
                lines.Add(LocalizationManager.GetString(
                    "HomePortableSkippedNotice",
                    IsRtl ? "الوضع المحمول: نطاق المستخدم فقط (تم تخطي ملفات النظام وطلب المسؤول)."
                          : "Portable mode: user-scope only (system temp & UAC skipped)."));
            }

            return string.Join(Environment.NewLine, lines);
        }

        private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (Equals(field, value))
                return false;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            return true;
        }
    }
}
