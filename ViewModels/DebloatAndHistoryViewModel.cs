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
using Tempo.Services;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;
using Tempo.Services.Safety;

namespace Tempo.ViewModels
{
    public enum HistoryFilterChip
    {
        All = 0,
        Reversible = 1,
        Restored = 2
    }

    public enum HistoryDisplayStatus
    {
        Applied = 0,
        Restored = 1,
        AuditOnly = 2,
        AdminRequiredPortable = 3,
        RestoreFailed = 4
    }

    public interface IDebloatHistoryTransactionAdapter
    {
        Task RecordAsync(TransactionRecord record, CancellationToken ct = default);
        Task<IReadOnlyList<TransactionRecord>> GetHistoryAsync(CancellationToken ct = default);
        Task<RollbackExecutionResult> RollbackTransactionAsync(Guid transactionId, CancellationToken ct = default);
    }

    public sealed class OptimizationEngineHistoryAdapter : IDebloatHistoryTransactionAdapter
    {
        private readonly OptimizationTransactionEngine _engine;

        public OptimizationEngineHistoryAdapter(OptimizationTransactionEngine engine)
            => _engine = engine ?? throw new ArgumentNullException(nameof(engine));

        public Task RecordAsync(TransactionRecord record, CancellationToken ct = default)
            => _engine.RecordAsync(record, ct);

        public Task<IReadOnlyList<TransactionRecord>> GetHistoryAsync(CancellationToken ct = default)
            => _engine.GetHistoryAsync(ct);

        public Task<RollbackExecutionResult> RollbackTransactionAsync(Guid transactionId, CancellationToken ct = default)
            => _engine.RollbackAsync(transactionId, ct);
    }

    public sealed class DebloatAppItemModel : INotifyPropertyChanged
    {
        private bool _isSelected;
        private bool _isRemoving;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string PackageName { get; init; } = string.Empty;
        public string PackageFamilyName { get; init; } = string.Empty;
        public string PackageFullName { get; init; } = string.Empty;
        public string Version { get; init; } = string.Empty;
        public string DisplayNameEn { get; init; } = string.Empty;
        public string DisplayNameAr { get; init; } = string.Empty;
        public string ReinstallReference { get; init; } = string.Empty;

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    NotifyAll();
                }
            }
        }

        public bool IsRemoving
        {
            get => _isRemoving;
            set
            {
                if (_isRemoving != value)
                {
                    _isRemoving = value;
                    NotifyAll();
                }
            }
        }

        private static bool IsRtl => string.Equals(LocalizationManager.CurrentLanguage, "ar", StringComparison.OrdinalIgnoreCase);

        public string DisplayTitle => IsRtl && !string.IsNullOrWhiteSpace(DisplayNameAr) ? DisplayNameAr : DisplayNameEn;

        public string VersionLabel => string.IsNullOrWhiteSpace(Version) ? string.Empty : $"v{Version}";

        public string ReinstallBadgeText => IsRtl ? "قابل لإعادة التثبيت من المتجر" : "Reinstallable via Store";

        public string RemoveButtonText => IsRtl ? "إزالة" : "Remove";

        public void RefreshLocalized() => NotifyAll();

        private void NotifyAll()
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    public sealed class HistoryItemModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        public TransactionRecord Record { get; init; } = null!;
        public bool IsMachineScope { get; init; }
        public HistoryDisplayStatus DisplayStatus { get; init; }

        private static bool IsRtl => string.Equals(LocalizationManager.CurrentLanguage, "ar", StringComparison.OrdinalIgnoreCase);

        public string TimestampText => Record.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

        public string CategoryLabel => Record.Category switch
        {
            "tune.privacy" => IsRtl ? "الخصوصية" : "Privacy",
            "tune.services" => IsRtl ? "الخدمات" : "Services",
            "tune.profiles" => IsRtl ? "الأوضاع" : "Profiles",
            "tune.debloat" => IsRtl ? "إزالة التطبيقات" : "Debloat",
            "boot.startup" => IsRtl ? "بدء التشغيل" : "Startup",
            "apps.gaming" => IsRtl ? "وضع الألعاب" : "Gaming Mode",
            "apps.winget" => "WinGet",
            "clean.smart" => IsRtl ? "التنظيف الذكي" : "Clean",
            "home.smart-care" => IsRtl ? "العناية الذكية" : "Smart Care",
            "Safety" => IsRtl ? "الأمان" : "Safety",
            _ => Record.Category
        };

        public string LocalizedTitle
        {
            get
            {
                string key = Record.DisplayTitleKey;
                if (!string.IsNullOrWhiteSpace(key))
                {
                    string localized = LocalizationManager.GetString(key, string.Empty);
                    if (!string.IsNullOrWhiteSpace(localized))
                        return localized;
                    return key;
                }
                return Record.TargetId;
            }
        }

        public string BeforeAfterText
        {
            get
            {
                string before = FormatStateValue(Record.BeforeState);
                string after = FormatStateValue(Record.AfterState);
                return $"{before} → {after}";
            }
        }

        public string StatusBadgeText => DisplayStatus switch
        {
            HistoryDisplayStatus.Restored => IsRtl ? "تمت الاستعادة" : "Restored",
            HistoryDisplayStatus.AuditOnly => IsRtl ? "للمراجعة فقط" : "Audit Only",
            HistoryDisplayStatus.AdminRequiredPortable => IsRtl ? "أدمن مطلوب (محمول)" : "Admin Required (Portable)",
            HistoryDisplayStatus.RestoreFailed => IsRtl ? "فشلت الاستعادة" : "Restore Failed",
            _ => IsRtl ? "قابل للتراجع" : "Reversible"
        };

        public bool CanRestore => DisplayStatus is HistoryDisplayStatus.Applied or HistoryDisplayStatus.RestoreFailed
            && Record.IsReversible;

        public Visibility RestoreButtonVisibility => CanRestore ? Visibility.Visible : Visibility.Collapsed;
        public Visibility AppliedBadgeVisibility => DisplayStatus == HistoryDisplayStatus.Applied ? Visibility.Visible : Visibility.Collapsed;
        public Visibility RestoredBadgeVisibility => DisplayStatus == HistoryDisplayStatus.Restored ? Visibility.Visible : Visibility.Collapsed;
        public Visibility AuditOnlyBadgeVisibility => DisplayStatus == HistoryDisplayStatus.AuditOnly ? Visibility.Visible : Visibility.Collapsed;
        public Visibility AdminPortableBadgeVisibility => DisplayStatus == HistoryDisplayStatus.AdminRequiredPortable ? Visibility.Visible : Visibility.Collapsed;
        public Visibility RestoreFailedBadgeVisibility => DisplayStatus == HistoryDisplayStatus.RestoreFailed ? Visibility.Visible : Visibility.Collapsed;

        public string RestoreButtonText => IsRtl ? "استعادة" : "Restore";

        public string ReinstallNoteText => Record.Metadata != null && Record.Metadata.TryGetValue("reinstallReference", out string? r) && !string.IsNullOrWhiteSpace(r)
            ? r
            : string.Empty;

        public Visibility ReinstallNoteVisibility => string.IsNullOrWhiteSpace(ReinstallNoteText) ? Visibility.Collapsed : Visibility.Visible;

        public void RefreshLocalized()
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

        private static string FormatStateValue(StateValue? value) => value switch
        {
            null => IsRtl ? "غير محدد" : "—",
            StateValue.Missing => IsRtl ? "غير موجود" : "Missing",
            StateValue.Text t => string.IsNullOrWhiteSpace(t.Value) ? "—" : t.Value,
            StateValue.DWord d => d.Value.ToString(CultureInfo.InvariantCulture),
            StateValue.Binary b => $"{b.Base64.Length}B",
            StateValue.MultiText m => string.Join(", ", m.Values),
            _ => value.ToString() ?? "—"
        };
    }

    /// <summary>
    /// ViewModel for Tune Part 2: strict-allowlist current-user AppX Debloater
    /// and persistent Restore History ledger UI. Preserves UI synchronization context.
    /// </summary>
    public sealed class DebloatAndHistoryViewModel : INotifyPropertyChanged
    {
        private readonly IAppxDebloatAdapter _appxAdapter;
        private readonly PreviewContractEngine _previewEngine;
        private readonly IDebloatHistoryTransactionAdapter _historyAdapter;
        private readonly ITunePreviewHost _previewHost;
        private readonly Func<bool> _isPortableProvider;
        private readonly Action<string, bool>? _toastCallback;
        private readonly Action<int>? _onHistoryCountChanged;

        private bool _isBusy;
        private bool _isDebloatLoaded;
        private bool _isHistoryLoaded;
        private HistoryFilterChip _selectedFilter = HistoryFilterChip.All;

        public event PropertyChangedEventHandler? PropertyChanged;

        public ObservableCollection<DebloatAppItemModel> DebloatItems { get; } = new();
        public ObservableCollection<HistoryItemModel> AllHistoryItems { get; } = new();
        public ObservableCollection<HistoryItemModel> HistoryItems { get; } = new();

        public DebloatAndHistoryViewModel(
            IAppxDebloatAdapter appxAdapter,
            PreviewContractEngine previewEngine,
            IDebloatHistoryTransactionAdapter historyAdapter,
            ITunePreviewHost previewHost,
            Func<bool> isPortableProvider,
            Action<string, bool>? toastCallback = null,
            Action<int>? onHistoryCountChanged = null)
        {
            _appxAdapter = appxAdapter ?? throw new ArgumentNullException(nameof(appxAdapter));
            _previewEngine = previewEngine ?? throw new ArgumentNullException(nameof(previewEngine));
            _historyAdapter = historyAdapter ?? throw new ArgumentNullException(nameof(historyAdapter));
            _previewHost = previewHost ?? throw new ArgumentNullException(nameof(previewHost));
            _isPortableProvider = isPortableProvider ?? (() => false);
            _toastCallback = toastCallback;
            _onHistoryCountChanged = onHistoryCountChanged;
        }

        private static bool IsRtl => string.Equals(LocalizationManager.CurrentLanguage, "ar", StringComparison.OrdinalIgnoreCase);

        public bool IsPortableMode => _isPortableProvider();

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (_isBusy != value)
                {
                    _isBusy = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(CanRestoreAll));
                    OnPropertyChanged(nameof(HasSelectedDebloat));
                }
            }
        }

        public bool IsDebloatLoaded => _isDebloatLoaded;
        public bool IsHistoryLoaded => _isHistoryLoaded;

        public bool IsDebloatEmpty => DebloatItems.Count == 0;
        public bool IsHistoryEmpty => HistoryItems.Count == 0;

        public int SelectedDebloatCount => DebloatItems.Count(i => i.IsSelected);
        public bool HasSelectedDebloat => !IsBusy && SelectedDebloatCount > 0;

        public HistoryFilterChip SelectedFilter => _selectedFilter;

        public int TotalHistoryCount => AllHistoryItems.Count;
        public int ReversibleHistoryCount => AllHistoryItems.Count(i => i.Record.IsReversible && i.Record.Status != TransactionRecordStatus.Restored);
        public int RestoredHistoryCount => AllHistoryItems.Count(i => i.DisplayStatus == HistoryDisplayStatus.Restored);
        public int EligibleRestoreAllCount => AllHistoryItems.Count(i => i.CanRestore);
        public int SkippedPortableCount => AllHistoryItems.Count(i => i.DisplayStatus == HistoryDisplayStatus.AdminRequiredPortable);
        public bool CanRestoreAll => !IsBusy && EligibleRestoreAllCount > 0;

        public static bool IsMachineScopeAction(string? actionId)
        {
            if (string.IsNullOrWhiteSpace(actionId))
                return false;

            return actionId == BatchActionAllowlist.PrivacySystemTweakActionId
                || actionId == BatchActionAllowlist.ServiceStartupTypeActionId
                || actionId == BatchActionAllowlist.BootRunApprovedActionId
                || actionId == BatchActionAllowlist.BootStartupFolderActionId
                || actionId == BatchActionAllowlist.BootScheduledTaskActionId
                || actionId == BatchActionAllowlist.CleanSystemPurgeActionId
                || actionId == BatchActionAllowlist.CleanDismActionId
                || actionId == BatchActionAllowlist.RestorePointActionId;
        }

        public async Task LoadDebloatAsync(CancellationToken ct = default)
        {
            IsBusy = true;
            try
            {
                var installed = await _appxAdapter.GetInstalledPackagesAsync(ct);
                var safe = DebloaterService.FilterToAllowlisted(installed);

                DebloatItems.Clear();
                foreach (var pkg in safe)
                {
                    if (!DebloaterCatalog.TryGetEntry(pkg.PackageFamilyName, out var entry) || entry == null)
                        continue;

                    DebloatItems.Add(new DebloatAppItemModel
                    {
                        PackageName = pkg.PackageName,
                        PackageFamilyName = pkg.PackageFamilyName,
                        PackageFullName = pkg.PackageFullName,
                        Version = pkg.Version,
                        DisplayNameEn = entry.DisplayNameEn,
                        DisplayNameAr = entry.DisplayNameAr,
                        ReinstallReference = entry.ReinstallReference,
                        IsSelected = false
                    });
                }

                _isDebloatLoaded = true;
                NotifyDebloatCounters();
            }
            finally
            {
                IsBusy = false;
            }
        }

        public void ToggleDebloatSelection(string packageFamilyName, bool isSelected)
        {
            var item = DebloatItems.FirstOrDefault(i =>
                string.Equals(i.PackageFamilyName, packageFamilyName, StringComparison.OrdinalIgnoreCase));
            if (item != null)
            {
                item.IsSelected = isSelected;
                NotifyDebloatCounters();
            }
        }

        public Task<bool> RemoveSingleDebloatAsync(string packageFamilyName, CancellationToken ct = default)
        {
            var item = DebloatItems.FirstOrDefault(i =>
                string.Equals(i.PackageFamilyName, packageFamilyName, StringComparison.OrdinalIgnoreCase));
            if (item == null)
                return Task.FromResult(false);

            return RemoveDebloatTargetsAsync(new[] { item }, ct);
        }

        public Task<bool> RemoveSelectedDebloatAsync(CancellationToken ct = default)
        {
            var selected = DebloatItems.Where(i => i.IsSelected).ToList();
            if (selected.Count == 0)
                return Task.FromResult(false);

            return RemoveDebloatTargetsAsync(selected, ct);
        }

        private async Task<bool> RemoveDebloatTargetsAsync(
            IReadOnlyList<DebloatAppItemModel> targets,
            CancellationToken ct)
        {
            if (targets.Count == 0)
                return false;

            // Double-lock fail-closed check before even creating a preview
            foreach (var target in targets)
            {
                if (!DebloaterCatalog.IsAllowedPackage(target.PackageFamilyName)
                    || !DebloaterCatalog.IsExactPackageFullNameSafe(target.PackageFullName))
                {
                    _toastCallback?.Invoke(
                        IsRtl ? "تم رفض الحزمة لأنها خارج القائمة البيضاء الآمنة." : "Blocked: package is outside the closed safe allowlist.",
                        true);
                    return false;
                }
            }

            var previewItems = targets.Select(t => new PreviewItem(
                DebloaterCatalog.ActionId,
                t.PackageName,
                t.DisplayTitle,
                0,
                1,
                SafetyBadgeLevel.RequiresConfirmation,
                IsReversible: false,
                ExpectedBefore: new StateValue.Text(t.PackageFullName),
                TargetKind: RedListTargetKind.Debloat,
                Notes: t.ReinstallReference)).ToList();

            var preview = _previewEngine.CreatePreview(DebloaterCatalog.Category, previewItems);
            if (preview.Items.Count != targets.Count)
            {
                _toastCallback?.Invoke(
                    IsRtl ? "تم حظر هدف أو أكثر بواسطة القائمة الحمراء." : "One or more targets were blocked by HardcodedRedList.",
                    true);
                return false;
            }

            string warningLine = IsRtl
                ? "تحذير: هذه الإزالة للمستخدم الحالي فقط (بدون صلاحيات مسؤول). التطبيق قابل لإعادة التثبيت عبر Microsoft Store / WinGet."
                : "Warning: Current-user removal only (no UAC / no -AllUsers). Reinstallable via Microsoft Store / WinGet.";
            string summary = warningLine + "\n\n" + string.Join("\n", targets.Select(t =>
                $"• {t.DisplayTitle} ({t.PackageFullName})\n  {t.ReinstallReference}"));

            bool confirmed = await _previewHost.ConfirmPreviewAsync(
                IsRtl ? "معاينة إزالة التطبيقات الاختيارية" : "Allowlist Debloater Preview",
                IsRtl ? "قابل لإعادة التثبيت من المتجر" : "Reinstallable via Store",
                summary,
                preview,
                isWarning: true,
                ct);

            if (!confirmed)
                return false;

            var validation = _previewEngine.ValidateForExecution(preview, previewItems);
            if (!validation.IsValid)
            {
                _toastCallback?.Invoke(validation.Error ?? "Preview validation failed.", true);
                return false;
            }

            IsBusy = true;
            int removedCount = 0;
            try
            {
                Guid batchId = Guid.NewGuid();
                foreach (var target in targets.ToList())
                {
                    target.IsRemoving = true;
                    var result = await _appxAdapter.RemoveCurrentUserPackageAsync(target.PackageFullName, ct);
                    target.IsRemoving = false;

                    if (!result.Succeeded)
                    {
                        _toastCallback?.Invoke(
                            IsRtl ? $"تعذرت إزالة {target.DisplayTitle}: {result.Error}" : $"Failed to remove {target.DisplayTitle}: {result.Error}",
                            true);
                        continue;
                    }

                    removedCount++;
                    DebloatItems.Remove(target);

                    var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["packageFullName"] = target.PackageFullName,
                        ["packageFamilyName"] = target.PackageFamilyName,
                        ["reinstallReference"] = target.ReinstallReference,
                        ["scope"] = "current-user"
                    };

                    var auditRecord = new TransactionRecord(
                        Guid.NewGuid(),
                        batchId,
                        DateTimeOffset.UtcNow,
                        DebloaterCatalog.Category,
                        target.PackageName,
                        DebloaterCatalog.ActionId,
                        target.DisplayTitle,
                        new StateValue.Text("Installed"),
                        new StateValue.Text("Removed (Current User)"),
                        IsReversible: false,
                        TransactionRecordStatus.Applied,
                        Metadata: metadata);

                    await _historyAdapter.RecordAsync(auditRecord, ct);
                }

                NotifyDebloatCounters();
                await LoadHistoryAsync(ct);

                if (removedCount > 0)
                {
                    _toastCallback?.Invoke(
                        IsRtl
                            ? $"تمت إزالة {removedCount} تطبيق للمستخدم الحالي. قابل لإعادة التثبيت من المتجر."
                            : $"Removed {removedCount} package(s) for current user. Reinstallable via Microsoft Store / WinGet.",
                        false);
                }

                return removedCount > 0;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task LoadHistoryAsync(CancellationToken ct = default)
        {
            var records = await _historyAdapter.GetHistoryAsync(ct);
            bool isPortable = _isPortableProvider();

            AllHistoryItems.Clear();
            foreach (var rec in records.OrderByDescending(r => r.TimestampUtc))
            {
                bool isMachine = IsMachineScopeAction(rec.ActionId);
                HistoryDisplayStatus status;

                if (rec.Status == TransactionRecordStatus.Restored)
                {
                    status = HistoryDisplayStatus.Restored;
                }
                else if (!rec.IsReversible)
                {
                    status = HistoryDisplayStatus.AuditOnly;
                }
                else if (isPortable && isMachine)
                {
                    status = HistoryDisplayStatus.AdminRequiredPortable;
                }
                else if (rec.Status == TransactionRecordStatus.RestoreFailed)
                {
                    status = HistoryDisplayStatus.RestoreFailed;
                }
                else
                {
                    status = HistoryDisplayStatus.Applied;
                }

                AllHistoryItems.Add(new HistoryItemModel
                {
                    Record = rec,
                    IsMachineScope = isMachine,
                    DisplayStatus = status
                });
            }

            _isHistoryLoaded = true;
            ApplyHistoryFilter();
            _onHistoryCountChanged?.Invoke(AllHistoryItems.Count);
        }

        public void SetHistoryFilter(HistoryFilterChip chip)
        {
            _selectedFilter = chip;
            ApplyHistoryFilter();
            OnPropertyChanged(nameof(SelectedFilter));
        }

        private void ApplyHistoryFilter()
        {
            HistoryItems.Clear();
            IEnumerable<HistoryItemModel> filtered = _selectedFilter switch
            {
                HistoryFilterChip.Reversible => AllHistoryItems.Where(i => i.Record.IsReversible && i.Record.Status != TransactionRecordStatus.Restored),
                HistoryFilterChip.Restored => AllHistoryItems.Where(i => i.DisplayStatus == HistoryDisplayStatus.Restored),
                _ => AllHistoryItems
            };

            foreach (var item in filtered)
                HistoryItems.Add(item);

            OnPropertyChanged(nameof(IsHistoryEmpty));
            OnPropertyChanged(nameof(TotalHistoryCount));
            OnPropertyChanged(nameof(ReversibleHistoryCount));
            OnPropertyChanged(nameof(RestoredHistoryCount));
            OnPropertyChanged(nameof(EligibleRestoreAllCount));
            OnPropertyChanged(nameof(SkippedPortableCount));
            OnPropertyChanged(nameof(CanRestoreAll));
            OnPropertyChanged(nameof(IsPortableMode));
        }

        public async Task<bool> RestoreSingleHistoryAsync(Guid transactionId, CancellationToken ct = default)
        {
            var item = AllHistoryItems.FirstOrDefault(i => i.Record.TransactionId == transactionId);
            if (item == null || !item.CanRestore)
            {
                if (item?.DisplayStatus == HistoryDisplayStatus.AdminRequiredPortable)
                {
                    _toastCallback?.Invoke(
                        IsRtl ? "الوضع المحمول: استعادة تعديلات النظام تتطلب صلاحية مسؤول (تم التخطي بدون UAC)." : "Portable mode: machine-scope rollback requires Admin (skipped, zero UAC).",
                        true);
                }
                return false;
            }

            var previewItem = new PreviewItem(
                item.Record.ActionId,
                item.Record.TargetId,
                item.LocalizedTitle,
                0,
                1,
                item.IsMachineScope ? SafetyBadgeLevel.RequiresAdmin : SafetyBadgeLevel.Safe,
                IsReversible: true,
                ExpectedBefore: item.Record.AfterState,
                TargetKind: RedListTargetKind.Generic,
                Notes: item.BeforeAfterText);

            var preview = _previewEngine.CreatePreview("tune.history.restore", new[] { previewItem });
            string summary = IsRtl
                ? $"سيتم التراجع عن التغيير التالي:\n• {item.LocalizedTitle}\n  {item.BeforeAfterText}"
                : $"The following change will be rolled back:\n• {item.LocalizedTitle}\n  {item.BeforeAfterText}";

            bool confirmed = await _previewHost.ConfirmPreviewAsync(
                IsRtl ? "معاينة الاستعادة" : "Confirm Restore",
                IsRtl ? "قابل للتراجع" : "Reversible",
                summary,
                preview,
                isWarning: item.IsMachineScope,
                ct);

            if (!confirmed)
                return false;

            IsBusy = true;
            try
            {
                var result = await _historyAdapter.RollbackTransactionAsync(transactionId, ct);
                await LoadHistoryAsync(ct);

                if (result.Status == RollbackOperationStatus.Succeeded)
                {
                    _toastCallback?.Invoke(
                        IsRtl ? $"تمت استعادة {item.LocalizedTitle}." : $"Restored {item.LocalizedTitle}.",
                        false);
                    return true;
                }

                _toastCallback?.Invoke(
                    result.Error ?? (IsRtl ? "تعذرت الاستعادة." : "Restore failed."),
                    true);
                return false;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task<int> RestoreAllHistoryAsync(CancellationToken ct = default)
        {
            var eligible = AllHistoryItems
                .Where(i => i.CanRestore)
                .OrderByDescending(i => i.Record.TimestampUtc)
                .ToList();

            int skippedPortable = SkippedPortableCount;

            if (eligible.Count == 0)
            {
                if (skippedPortable > 0)
                {
                    _toastCallback?.Invoke(
                        IsRtl
                            ? $"الوضع المحمول: تم تخطي {skippedPortable} تعديل نظام يتطلب مسؤول (بدون UAC)."
                            : $"Portable mode: skipped {skippedPortable} machine-scope change(s) requiring Admin (zero UAC).",
                        true);
                }
                return 0;
            }

            var previewItems = eligible.Select(i => new PreviewItem(
                i.Record.ActionId,
                i.Record.TargetId,
                i.LocalizedTitle,
                0,
                1,
                i.IsMachineScope ? SafetyBadgeLevel.RequiresAdmin : SafetyBadgeLevel.Safe,
                IsReversible: true,
                ExpectedBefore: i.Record.AfterState,
                TargetKind: RedListTargetKind.Generic,
                Notes: i.BeforeAfterText)).ToList();

            var preview = _previewEngine.CreatePreview("tune.history.restore-all", previewItems);

            var lines = eligible.Select(i => $"• {i.LocalizedTitle}: {i.BeforeAfterText}").ToList();
            if (skippedPortable > 0)
            {
                lines.Add(IsRtl
                    ? $"\n(سيتم تخطي {skippedPortable} تعديل نظام في الوضع المحمول بدون UAC.)"
                    : $"\n(Skipping {skippedPortable} machine-scope change(s) in Portable mode, zero UAC.)");
            }

            bool confirmed = await _previewHost.ConfirmPreviewAsync(
                IsRtl ? "معاينة استعادة الكل" : "Restore All Preview",
                IsRtl ? $"{eligible.Count} عنصر" : $"{eligible.Count} item(s)",
                string.Join("\n", lines),
                preview,
                isWarning: true,
                ct);

            if (!confirmed)
                return 0;

            IsBusy = true;
            int restoredCount = 0;
            int failedCount = 0;
            try
            {
                foreach (var item in eligible)
                {
                    var res = await _historyAdapter.RollbackTransactionAsync(item.Record.TransactionId, ct);
                    if (res.Status == RollbackOperationStatus.Succeeded)
                        restoredCount++;
                    else
                        failedCount++;
                }

                await LoadHistoryAsync(ct);

                string msg;
                if (skippedPortable > 0)
                {
                    msg = IsRtl
                        ? $"تمت استعادة {restoredCount} تغيير. الوضع المحمول: تم تخطي {skippedPortable} تعديل نظام يتطلب مسؤول (بدون UAC)."
                        : $"Restored {restoredCount} change(s). Portable mode: skipped {skippedPortable} admin-required machine-scope item(s) (zero UAC).";
                }
                else if (failedCount > 0)
                {
                    msg = IsRtl
                        ? $"تمت استعادة {restoredCount}، وفشل {failedCount}."
                        : $"Restored {restoredCount}, failed {failedCount}.";
                }
                else
                {
                    msg = IsRtl
                        ? $"تمت استعادة جميع التغييرات القابلة للتراجع ({restoredCount})."
                        : $"Restored all {restoredCount} reversible change(s).";
                }

                _toastCallback?.Invoke(msg, failedCount > 0 || skippedPortable > 0);
                return restoredCount;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public void RefreshLocalizedStrings()
        {
            foreach (var item in DebloatItems)
                item.RefreshLocalized();
            foreach (var item in AllHistoryItems)
                item.RefreshLocalized();
            OnPropertyChanged(string.Empty);
        }

        private void NotifyDebloatCounters()
        {
            OnPropertyChanged(nameof(IsDebloatEmpty));
            OnPropertyChanged(nameof(SelectedDebloatCount));
            OnPropertyChanged(nameof(HasSelectedDebloat));
        }

        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
