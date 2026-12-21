using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Tempo.Services;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;
using Tempo.Services.Safety;

namespace Tempo.ViewModels
{
    public sealed record TuneOperationOutcome(
        bool Success,
        IReadOnlyList<TransactionRecord> RecordedTransactions,
        string Message);

    public sealed record PrivacyTweakDefinition(
        string TweakId,
        bool IsMachineScope,
        string TitleEn,
        string TitleAr,
        string DescEn,
        string DescAr)
    {
        public PrivacyTweakModel ToModel(bool isPrivacyEnabled, StateValue currentState, bool isPortableMode) => new()
        {
            TweakId = TweakId,
            IsMachineScope = IsMachineScope,
            TitleEn = TitleEn,
            TitleAr = TitleAr,
            DescEn = DescEn,
            DescAr = DescAr,
            IsPrivacyEnabled = isPrivacyEnabled,
            CurrentState = currentState,
            IsDisabledInPortable = IsMachineScope && isPortableMode
        };
    }

    public sealed class PrivacyTweakModel : INotifyPropertyChanged
    {
        private bool _isPrivacyEnabled;
        private bool _isDisabledInPortable;
        private StateValue _currentState = new StateValue.Missing();

        public event PropertyChangedEventHandler? PropertyChanged;

        public string TweakId { get; init; } = string.Empty;
        public bool IsMachineScope { get; init; }
        public string TitleEn { get; init; } = string.Empty;
        public string TitleAr { get; init; } = string.Empty;
        public string DescEn { get; init; } = string.Empty;
        public string DescAr { get; init; } = string.Empty;

        public bool IsPrivacyEnabled
        {
            get => _isPrivacyEnabled;
            set
            {
                if (_isPrivacyEnabled != value)
                {
                    _isPrivacyEnabled = value;
                    NotifyAll();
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
                    NotifyAll();
                }
            }
        }

        public StateValue CurrentState
        {
            get => _currentState;
            set => _currentState = value ?? new StateValue.Missing();
        }

        public bool CanToggle => !IsDisabledInPortable;

        public string DisplayTitle => IsRtl ? TitleAr : TitleEn;

        public string DisplayDescription => IsDisabledInPortable
            ? (IsRtl ? "معطّل في الوضع المحمول (يتطلب صلاحية مسؤول لإعدادات HKLM)." : "Disabled in Portable mode (Admin required for machine HKLM policy).")
            : (IsRtl ? DescAr : DescEn);

        public string ScopeBadgeText => IsMachineScope
            ? (IsRtl ? "آمن • أدمن" : "Safe • Admin")
            : (IsRtl ? "آمن • قابل للتراجع" : "Safe • Reversible");

        public string StatusBadgeText => IsPrivacyEnabled
            ? (IsRtl ? "مفعّل" : "Active")
            : (IsRtl ? "افتراضي" : "Default");

        public Visibility AdminBadgeVisibility => IsMachineScope ? Visibility.Visible : Visibility.Collapsed;
        public Visibility UserBadgeVisibility => IsMachineScope ? Visibility.Collapsed : Visibility.Visible;

        private static bool IsRtl => string.Equals(LocalizationManager.CurrentLanguage, "ar", StringComparison.OrdinalIgnoreCase);

        public void RefreshLocalized() => NotifyAll();

        private void NotifyAll()
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }

    public sealed class SafeServiceModel : INotifyPropertyChanged
    {
        private string _currentStartType = "manual";
        private bool _isRunning;
        private bool _isDisabledInPortable;
        private bool _canRestore;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string ServiceName { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string DisplayNameAr { get; init; } = string.Empty;
        public string ImpactEn { get; init; } = string.Empty;
        public string ImpactAr { get; init; } = string.Empty;
        public bool ExistsOnSystem { get; init; } = true;

        public string CurrentStartType
        {
            get => _currentStartType;
            set
            {
                if (!string.Equals(_currentStartType, value, StringComparison.Ordinal))
                {
                    _currentStartType = value;
                    NotifyAll();
                }
            }
        }

        public bool IsRunning
        {
            get => _isRunning;
            set
            {
                if (_isRunning != value)
                {
                    _isRunning = value;
                    NotifyAll();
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
                    NotifyAll();
                }
            }
        }

        public bool CanRestore
        {
            get => _canRestore;
            set
            {
                if (_canRestore != value)
                {
                    _canRestore = value;
                    NotifyAll();
                }
            }
        }

        public bool IsAlreadyManual => string.Equals(CurrentStartType, "manual", StringComparison.Ordinal);

        public bool CanSetManual => ExistsOnSystem && !IsDisabledInPortable && !IsAlreadyManual;

        public bool CanRestoreAction => ExistsOnSystem && !IsDisabledInPortable && CanRestore;

        public Visibility RestoreVisibility => CanRestoreAction ? Visibility.Visible : Visibility.Collapsed;

        public string LocalizedTitle => IsRtl && !string.IsNullOrWhiteSpace(DisplayNameAr) ? DisplayNameAr : DisplayName;

        public string LocalizedImpact => IsRtl && !string.IsNullOrWhiteSpace(ImpactAr) ? ImpactAr : ImpactEn;

        public string StartTypeBadgeText => !ExistsOnSystem
            ? (IsRtl ? "غير مثبتة" : "Not Installed")
            : CurrentStartType switch
            {
                "automatic" => IsRtl ? "تلقائي" : "Automatic",
                "automatic-delayed" => IsRtl ? "تلقائي (مؤجل)" : "Auto (Delayed)",
                "disabled" => IsRtl ? "معطّلة" : "Disabled",
                _ => IsRtl ? "يدوي (Manual)" : "Manual"
            };

        public string RunningStatusText => !ExistsOnSystem
            ? (IsRtl ? "غير موجودة" : "Unavailable")
            : (IsRunning ? (IsRtl ? "تعمل الآن" : "Running") : (IsRtl ? "متوقفة" : "Stopped"));

        public string ActionButtonText => IsDisabledInPortable
            ? (IsRtl ? "أدمن" : "Admin")
            : IsAlreadyManual
                ? (IsRtl ? "يدوي ✓" : "Manual ✓")
                : (IsRtl ? "تحويل إلى Manual" : "Set Manual");

        public string RestoreButtonText => IsRtl ? "استعادة" : "Restore";

        public Brush StatusDotBrush => !ExistsOnSystem
            ? ResolveBrush("TextMutedBrush", Color.FromRgb(100, 116, 139))
            : IsAlreadyManual
                ? ResolveBrush("GreenBrush", Color.FromRgb(16, 185, 129))
                : ResolveBrush("AmberBrush", Color.FromRgb(245, 158, 11));

        private static bool IsRtl => string.Equals(LocalizationManager.CurrentLanguage, "ar", StringComparison.OrdinalIgnoreCase);

        public static SafeServiceModel Create(
            SafeServiceCatalogItem item,
            string startType,
            bool isRunning,
            bool exists,
            bool isPortableMode,
            bool canRestore = false) => new()
        {
            ServiceName = item.ServiceName,
            DisplayName = item.DisplayNameEn,
            DisplayNameAr = item.DisplayNameAr,
            ImpactEn = item.ImpactEn,
            ImpactAr = item.ImpactAr,
            ExistsOnSystem = exists,
            CurrentStartType = startType,
            IsRunning = isRunning,
            IsDisabledInPortable = isPortableMode,
            CanRestore = canRestore
        };

        public void RefreshLocalized() => NotifyAll();

        private void NotifyAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

        private static Brush ResolveBrush(string key, Color fallback)
        {
            try
            {
                if (Application.Current?.TryFindResource(key) is Brush brush)
                    return brush;
            }
            catch { }
            return new SolidColorBrush(fallback);
        }
    }

    public sealed record PowerPlanModel(
        Guid SchemeGuid,
        string FriendlyName,
        bool IsActive)
    {
        public bool CanActivate => !IsActive;
        public Visibility ActiveBadgeVisibility => IsActive ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ActivateButtonVisibility => IsActive ? Visibility.Collapsed : Visibility.Visible;
        public string ActiveBadgeText => string.Equals(LocalizationManager.CurrentLanguage, "ar", StringComparison.OrdinalIgnoreCase)
            ? "نشط"
            : "Active";
        public string ActivateButtonText => string.Equals(LocalizationManager.CurrentLanguage, "ar", StringComparison.OrdinalIgnoreCase)
            ? "تفعيل"
            : "Activate";
    }

    public sealed record ProfilesSnapshot(
        IReadOnlyList<PowerPlanModel> PowerPlans,
        Guid ActivePowerPlanGuid,
        VisualEffectsPreset ActiveVisualPreset,
        StateValue CurrentVisualState);

    public interface ITunePrivacyAdapter
    {
        Task<IReadOnlyList<PrivacyTweakModel>> LoadPrivacyTweaksAsync(bool isPortableMode, CancellationToken ct = default);
        Task<TuneOperationOutcome> SetPrivacyTweakAsync(
            PrivacyTweakModel tweak,
            bool enablePrivacy,
            OperationPreview approvedPreview,
            bool isPortableMode,
            CancellationToken ct = default);
        Task<TuneOperationOutcome> SetPrivacyBatchAsync(
            IReadOnlyList<PrivacyTweakModel> tweaks,
            bool enablePrivacy,
            OperationPreview approvedPreview,
            bool isPortableMode,
            CancellationToken ct = default);
    }

    public interface ITuneServicesAdapter
    {
        Task<IReadOnlyList<SafeServiceModel>> LoadServicesAsync(bool isPortableMode, CancellationToken ct = default);
        Task<TuneOperationOutcome> SetServiceManualAsync(
            SafeServiceModel service,
            OperationPreview approvedPreview,
            bool isPortableMode,
            CancellationToken ct = default);
    }

    public interface ITuneProfilesAdapter
    {
        Task<ProfilesSnapshot> LoadProfilesSnapshotAsync(CancellationToken ct = default);
        Task<TuneOperationOutcome> SetPowerPlanAsync(
            PowerPlanModel targetPlan,
            OperationPreview approvedPreview,
            CancellationToken ct = default);
        Task<TuneOperationOutcome> SetVisualEffectsAsync(
            VisualEffectsPreset preset,
            OperationPreview approvedPreview,
            CancellationToken ct = default);
    }

    public interface ITuneTransactionAdapter
    {
        Task RecordBatchAsync(IEnumerable<TransactionRecord> records, CancellationToken ct = default);
        Task<IReadOnlyList<TransactionRecord>> GetActiveTransactionsAsync(string? categoryPrefix = null, CancellationToken ct = default);
        Task<RollbackExecutionResult> RollbackTransactionAsync(Guid transactionId, CancellationToken ct = default);
    }

    public interface ITunePreviewHost
    {
        Task<bool> ConfirmPreviewAsync(
            string title,
            string badgeText,
            string summaryBody,
            OperationPreview preview,
            bool isWarning,
            CancellationToken ct = default);
    }

    public sealed class OptimizationEngineTuneAdapter : ITuneTransactionAdapter
    {
        private readonly OptimizationTransactionEngine _engine;

        public OptimizationEngineTuneAdapter(OptimizationTransactionEngine engine)
            => _engine = engine ?? throw new ArgumentNullException(nameof(engine));

        public Task RecordBatchAsync(IEnumerable<TransactionRecord> records, CancellationToken ct = default)
            => _engine.RecordBatchAsync(records, ct);

        public async Task<IReadOnlyList<TransactionRecord>> GetActiveTransactionsAsync(
            string? categoryPrefix = null,
            CancellationToken ct = default)
        {
            var active = await _engine.GetActiveHistoryAsync(ct);
            return active
                .Where(r => r.IsReversible && r.Status == TransactionRecordStatus.Applied
                    && (string.IsNullOrEmpty(categoryPrefix) || r.Category.StartsWith(categoryPrefix, StringComparison.Ordinal)))
                .ToList();
        }

        public Task<RollbackExecutionResult> RollbackTransactionAsync(Guid transactionId, CancellationToken ct = default)
            => _engine.RollbackAsync(transactionId, ct);
    }

    /// <summary>
    /// ViewModel for Tune Part 1 (Privacy 8 Reversible Toggles, Safe Services
    /// Manual-Only with HardcodedRedList fail-closed, and Zero-Placebo Power &amp;
    /// Visual Profiles). Marshals async continuations to the UI synchronization context.
    /// </summary>
    public sealed class TuneViewModel : INotifyPropertyChanged
    {
        private readonly PreviewContractEngine _previewEngine;
        private readonly ITunePrivacyAdapter _privacyAdapter;
        private readonly ITuneServicesAdapter _servicesAdapter;
        private readonly ITuneProfilesAdapter _profilesAdapter;
        private readonly ITuneTransactionAdapter _txAdapter;
        private readonly ITunePreviewHost _previewHost;
        private readonly Func<bool> _isPortableProvider;
        private readonly Action<string, bool>? _toastCallback;

        private string _activeSubTab = "Privacy";
        private bool _isBusy;
        private bool _isLoaded;
        private bool _isPortableMode;
        private Guid _activePowerPlanGuid;
        private string _activePowerPlanName = "--";
        private VisualEffectsPreset _activeVisualPreset = VisualEffectsPreset.Balanced;
        private StateValue _currentVisualState = new StateValue.Missing();
        private int _privacyUndoCount;
        private int _profileUndoCount;

        public event PropertyChangedEventHandler? PropertyChanged;

        public ObservableCollection<PrivacyTweakModel> PrivacyTweaks { get; } = new();
        public ObservableCollection<SafeServiceModel> SafeServices { get; } = new();
        public ObservableCollection<PowerPlanModel> PowerPlans { get; } = new();

        public TuneViewModel(
            PreviewContractEngine previewEngine,
            ITunePrivacyAdapter privacyAdapter,
            ITuneServicesAdapter servicesAdapter,
            ITuneProfilesAdapter profilesAdapter,
            ITuneTransactionAdapter txAdapter,
            ITunePreviewHost previewHost,
            Func<bool>? isPortableProvider = null,
            Action<string, bool>? toastCallback = null)
        {
            _previewEngine = previewEngine ?? throw new ArgumentNullException(nameof(previewEngine));
            _privacyAdapter = privacyAdapter ?? throw new ArgumentNullException(nameof(privacyAdapter));
            _servicesAdapter = servicesAdapter ?? throw new ArgumentNullException(nameof(servicesAdapter));
            _profilesAdapter = profilesAdapter ?? throw new ArgumentNullException(nameof(profilesAdapter));
            _txAdapter = txAdapter ?? throw new ArgumentNullException(nameof(txAdapter));
            _previewHost = previewHost ?? throw new ArgumentNullException(nameof(previewHost));
            _isPortableProvider = isPortableProvider ?? (() => false);
            _toastCallback = toastCallback;
            _isPortableMode = _isPortableProvider();
        }

        public string ActiveSubTab
        {
            get => _activeSubTab;
            private set => SetField(ref _activeSubTab, value);
        }

        public bool IsBusy
        {
            get => _isBusy;
            private set => SetField(ref _isBusy, value);
        }

        public bool IsLoaded
        {
            get => _isLoaded;
            private set => SetField(ref _isLoaded, value);
        }

        public bool IsPortableMode
        {
            get => _isPortableMode;
            private set
            {
                if (SetField(ref _isPortableMode, value))
                    OnPropertyChanged(nameof(PortableNoticeVisibility));
            }
        }

        public Visibility PortableNoticeVisibility => IsPortableMode ? Visibility.Visible : Visibility.Collapsed;

        public Guid ActivePowerPlanGuid
        {
            get => _activePowerPlanGuid;
            private set => SetField(ref _activePowerPlanGuid, value);
        }

        public string ActivePowerPlanName
        {
            get => _activePowerPlanName;
            private set => SetField(ref _activePowerPlanName, value);
        }

        public VisualEffectsPreset ActiveVisualPreset
        {
            get => _activeVisualPreset;
            private set
            {
                if (SetField(ref _activeVisualPreset, value))
                {
                    OnPropertyChanged(nameof(IsVisualAppearanceActive));
                    OnPropertyChanged(nameof(IsVisualBalancedActive));
                    OnPropertyChanged(nameof(IsVisualPerformanceActive));
                    OnPropertyChanged(nameof(ActiveVisualPresetText));
                }
            }
        }

        public bool IsVisualAppearanceActive => ActiveVisualPreset == VisualEffectsPreset.BestAppearance;
        public bool IsVisualBalancedActive => ActiveVisualPreset == VisualEffectsPreset.Balanced;
        public bool IsVisualPerformanceActive => ActiveVisualPreset == VisualEffectsPreset.BestPerformance;

        public string ActiveVisualPresetText => ActiveVisualPreset switch
        {
            VisualEffectsPreset.BestAppearance => IsRtl ? "أفضل مظهر" : "Best Appearance",
            VisualEffectsPreset.BestPerformance => IsRtl ? "أفضل أداء" : "Best Performance",
            VisualEffectsPreset.Custom => IsRtl ? "مخصص" : "Custom",
            _ => IsRtl ? "متوازن (تلقائي)" : "Balanced (Windows)"
        };

        public int PrivacyUndoCount
        {
            get => _privacyUndoCount;
            private set
            {
                if (SetField(ref _privacyUndoCount, value))
                {
                    OnPropertyChanged(nameof(PrivacyUndoVisibility));
                    OnPropertyChanged(nameof(PrivacyUndoSummary));
                }
            }
        }

        public Visibility PrivacyUndoVisibility => PrivacyUndoCount > 0 ? Visibility.Visible : Visibility.Collapsed;

        public string PrivacyUndoSummary => IsRtl
            ? $"التعديلات المسجلة للخصوصية: {PrivacyUndoCount} (قابلة للاستعادة)"
            : $"Privacy ledger: {PrivacyUndoCount} reversible change(s) logged";

        public int ProfileUndoCount
        {
            get => _profileUndoCount;
            private set
            {
                if (SetField(ref _profileUndoCount, value))
                {
                    OnPropertyChanged(nameof(ProfileUndoVisibility));
                    OnPropertyChanged(nameof(ProfileUndoSummary));
                }
            }
        }

        public Visibility ProfileUndoVisibility => ProfileUndoCount > 0 ? Visibility.Visible : Visibility.Collapsed;

        public string ProfileUndoSummary => IsRtl
            ? $"تعديلات الأوضاع المسجلة: {ProfileUndoCount} (قابلة للتراجع)"
            : $"Profile ledger: {ProfileUndoCount} reversible change(s) logged";

        public string PrivacyActiveCountBadge => IsRtl
            ? $"{PrivacyTweaks.Count(t => t.IsPrivacyEnabled)}/8 مفعّل"
            : $"{PrivacyTweaks.Count(t => t.IsPrivacyEnabled)}/8 Active";

        private static bool IsRtl => string.Equals(LocalizationManager.CurrentLanguage, "ar", StringComparison.OrdinalIgnoreCase);

        public static IReadOnlyList<PrivacyTweakDefinition> BuildDefaultPrivacyDefinitions() => new[]
        {
            new PrivacyTweakDefinition(
                "advertising-id-off", false,
                "Disable Advertising ID", "تعطيل معرّف الإعلانات",
                "Stops apps from using your Windows advertising ID for personalized ads (HKCU).",
                "يمنع التطبيقات من استخدام معرّف الإعلانات لتخصيص الإعلانات (نطاق المستخدم)."),
            new PrivacyTweakDefinition(
                "tailored-experiences-off", false,
                "Disable Tailored Experiences", "تعطيل التجارب المخصصة",
                "Stops Microsoft from using diagnostic data for personalized tips and ads (HKCU).",
                "يمنع استخدام بيانات التشخيص لتقديم نصائح وإعلانات مخصصة (نطاق المستخدم)."),
            new PrivacyTweakDefinition(
                "start-bing-search-off", false,
                "Disable Bing Web Search in Start", "تعطيل بحث Bing في قائمة ابدأ",
                "Keeps Start menu search local to your PC without Bing web suggestions (HKCU).",
                "يبقي البحث في قائمة ابدأ محليًا بدون اقتراحات ويب من Bing (نطاق المستخدم)."),
            new PrivacyTweakDefinition(
                "feedback-frequency-never", false,
                "Silence Windows Feedback Prompts", "إيقاف استطلاعات ويندوز",
                "Sets Windows Feedback prompt frequency to Never (HKCU).",
                "يوقف ظهور طلبات تقييم وملاحظات ويندوز المزعجة (نطاق المستخدم)."),
            new PrivacyTweakDefinition(
                "tips-and-lockscreen-off", false,
                "Disable Tips & Lock Screen Spotlight Tips", "إيقاف نصائح ويندوز وشاشة القفل",
                "Turns off Windows suggestions, tips, and lock screen overlay prompts (HKCU).",
                "يوقف إشعارات النصائح والاقتراحات على شاشة القفل وسطح المكتب (نطاق المستخدم)."),
            new PrivacyTweakDefinition(
                "telemetry-required-only", true,
                "Diagnostic Telemetry (Required Only)", "بيانات التشخيص (الحد الأدنى)",
                "Sets Windows diagnostic telemetry policy to Basic/Required minimum (HKLM Policy).",
                "يضبط سياسة بيانات التشخيص على الحد الأدنى الأساسي فقط (سياسة النظام HKLM)."),
            new PrivacyTweakDefinition(
                "delivery-optimization-no-peering", true,
                "Delivery Optimization (No P2P Sharing)", "تحسين التسليم (منع المشاركة P2P)",
                "Downloads Windows Updates via HTTP only without sharing bandwidth to peers (HKLM Policy).",
                "يقصر تنزيل التحديثات على HTTP دون مشاركة اتصالك مع أجهزة أخرى (سياسة النظام HKLM)."),
            new PrivacyTweakDefinition(
                "activity-history-off", true,
                "Stop Activity History & Timeline Sync", "إيقاف سجل النشاط والمزامنة",
                "Disables Windows Activity Feed, publishing, and cloud upload (HKLM Policy).",
                "يوقف تتبع سجل النشاط ومزامنته مع السحابة (سياسة النظام HKLM).")
        };

        public void SelectSubTab(string? subTab)
        {
            ActiveSubTab = subTab switch
            {
                "Services" => "Services",
                "Profiles" => "Profiles",
                "Debloat" => "Debloat",
                "History" => "History",
                _ => "Privacy"
            };
        }

        public async Task LoadAsync(CancellationToken ct = default)
        {
            IsBusy = true;
            try
            {
                IsPortableMode = _isPortableProvider();

                var privacyItems = await _privacyAdapter.LoadPrivacyTweaksAsync(IsPortableMode, ct);
                PrivacyTweaks.Clear();
                foreach (var item in privacyItems)
                    PrivacyTweaks.Add(item);

                var activeServiceTx = await _txAdapter.GetActiveTransactionsAsync("tune.services", ct);
                var restorableServiceNames = activeServiceTx.Select(r => r.TargetId).ToHashSet(StringComparer.OrdinalIgnoreCase);

                var serviceItems = await _servicesAdapter.LoadServicesAsync(IsPortableMode, ct);
                SafeServices.Clear();
                foreach (var svc in serviceItems)
                {
                    if (HardcodedRedList.IsCriticalService(svc.ServiceName)
                        || !HardcodedRedList.ValidateTarget(RedListTargetKind.Service, svc.ServiceName).IsAllowed)
                    {
                        continue;
                    }
                    svc.CanRestore = restorableServiceNames.Contains(svc.ServiceName);
                    SafeServices.Add(svc);
                }

                var profileSnap = await _profilesAdapter.LoadProfilesSnapshotAsync(ct);
                PowerPlans.Clear();
                foreach (var plan in profileSnap.PowerPlans)
                    PowerPlans.Add(plan);

                ActivePowerPlanGuid = profileSnap.ActivePowerPlanGuid;
                ActivePowerPlanName = profileSnap.PowerPlans.FirstOrDefault(p => p.IsActive)?.FriendlyName
                    ?? (profileSnap.ActivePowerPlanGuid != Guid.Empty ? profileSnap.ActivePowerPlanGuid.ToString("D") : "--");
                ActiveVisualPreset = profileSnap.ActiveVisualPreset;
                _currentVisualState = profileSnap.CurrentVisualState;

                await RefreshUndoCountersAsync(ct);
                IsLoaded = true;
                OnPropertyChanged(nameof(PrivacyActiveCountBadge));
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task<bool> TogglePrivacyTweakAsync(
            PrivacyTweakModel? tweak,
            bool enablePrivacy,
            CancellationToken ct = default)
        {
            if (tweak == null || IsBusy)
                return false;

            IsPortableMode = _isPortableProvider();
            if (tweak.IsMachineScope && IsPortableMode)
            {
                _toastCallback?.Invoke(
                    IsRtl ? "الوضع المحمول: إعدادات HKLM معطّلة بدون صلاحية أدمن." : "Portable mode: HKLM privacy policies are disabled (zero UAC).",
                    true);
                return false;
            }

            if (HardcodedRedList.IsRedListed(tweak.TweakId)
                || !HardcodedRedList.ValidateTarget(RedListTargetKind.PrivacyTweak, tweak.TweakId, tweak.DisplayTitle).IsAllowed)
            {
                _toastCallback?.Invoke("Blocked by HardcodedRedList.", true);
                return false;
            }

            string actionId = tweak.IsMachineScope ? BatchActionAllowlist.PrivacySystemTweakActionId : TuneConstants.PrivacyHkcuActionId;
            var candidate = new PreviewItem(
                actionId,
                tweak.TweakId,
                tweak.DisplayTitle,
                0,
                1,
                tweak.IsMachineScope ? SafetyBadgeLevel.RequiresConfirmation : SafetyBadgeLevel.Safe,
                IsReversible: true,
                ExpectedBefore: tweak.CurrentState,
                TargetKind: RedListTargetKind.PrivacyTweak);

            var preview = _previewEngine.CreatePreview("tune.privacy", new[] { candidate });
            if (preview.Items.Count == 0)
            {
                _toastCallback?.Invoke("Blocked by safety filter.", true);
                return false;
            }

            string modalTitle = IsRtl ? $"معاينة الخصوصية: {tweak.DisplayTitle}" : $"Privacy Preview: {tweak.DisplayTitle}";
            string badge = tweak.ScopeBadgeText;
            string body = IsRtl
                ? $"{tweak.DisplayDescription}\nالحالة المطلوبة: {(enablePrivacy ? "تفعيل الخصوصية" : "العودة للافتراضي")}\nيتم حفظ القيمة الأصلية تلقائيًا في سجل الاستعادة."
                : $"{tweak.DisplayDescription}\nTarget state: {(enablePrivacy ? "Privacy Enabled" : "Windows Default")}\nExact original registry state will be logged for 1-click Undo.";

            bool confirmed = await _previewHost.ConfirmPreviewAsync(modalTitle, badge, body, preview, tweak.IsMachineScope, ct);
            if (!confirmed)
            {
                _toastCallback?.Invoke(IsRtl ? "تم إلغاء المعاينة — لم يتم تعديل السجل." : "Preview cancelled — zero registry changes made.", false);
                return false;
            }

            var validation = _previewEngine.ValidateForExecution(preview, preview.Items);
            if (!validation.IsValid)
            {
                _toastCallback?.Invoke(validation.Error ?? "Validation failed.", true);
                return false;
            }

            IsBusy = true;
            try
            {
                var outcome = await _privacyAdapter.SetPrivacyTweakAsync(tweak, enablePrivacy, preview, IsPortableMode, ct);
                if (!outcome.Success)
                {
                    _toastCallback?.Invoke(outcome.Message, true);
                    return false;
                }

                if (outcome.RecordedTransactions.Count > 0)
                    await _txAdapter.RecordBatchAsync(outcome.RecordedTransactions, ct);

                tweak.IsPrivacyEnabled = enablePrivacy;
                if (outcome.RecordedTransactions.LastOrDefault()?.AfterState is StateValue after)
                    tweak.CurrentState = after;

                await RefreshUndoCountersAsync(ct);
                OnPropertyChanged(nameof(PrivacyActiveCountBadge));
                _toastCallback?.Invoke(outcome.Message, false);
                return true;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task<bool> ApplyRecommendedPrivacyAsync(CancellationToken ct = default)
        {
            if (IsBusy)
                return false;

            IsPortableMode = _isPortableProvider();
            var targets = PrivacyTweaks
                .Where(t => !t.IsPrivacyEnabled && !(t.IsMachineScope && IsPortableMode))
                .ToList();

            if (targets.Count == 0)
            {
                _toastCallback?.Invoke(
                    IsRtl ? "جميع مفاتيح الخصوصية المتاحة مفعّلة بالفعل." : "All available privacy controls are already active.",
                    false);
                return false;
            }

            var previewItems = targets.Select(t => new PreviewItem(
                t.IsMachineScope ? BatchActionAllowlist.PrivacySystemTweakActionId : TuneConstants.PrivacyHkcuActionId,
                t.TweakId,
                t.DisplayTitle,
                0,
                1,
                t.IsMachineScope ? SafetyBadgeLevel.RequiresConfirmation : SafetyBadgeLevel.Safe,
                IsReversible: true,
                ExpectedBefore: t.CurrentState,
                TargetKind: RedListTargetKind.PrivacyTweak)).ToList();

            var preview = _previewEngine.CreatePreview("tune.privacy.batch", previewItems);
            if (preview.Items.Count == 0)
                return false;

            string title = IsRtl ? "تطبيق مفاتيح الخصوصية الآمنة" : "Apply Safe Privacy Controls";
            string badge = IsRtl ? "قابل للتراجع" : "Reversible";
            string body = IsRtl
                ? $"سيتم تفعيل {preview.Items.Count} مفتاح خصوصية متاح مع حفظ الحالة الأصلية لكل قيمة."
                : $"Enable {preview.Items.Count} available privacy control(s) and log exact original registry values for 1-click Undo.";

            if (!await _previewHost.ConfirmPreviewAsync(title, badge, body, preview, isWarning: targets.Any(t => t.IsMachineScope), ct))
            {
                _toastCallback?.Invoke(IsRtl ? "تم إلغاء المعاينة." : "Preview cancelled — zero changes made.", false);
                return false;
            }

            var validation = _previewEngine.ValidateForExecution(preview, preview.Items);
            if (!validation.IsValid)
            {
                _toastCallback?.Invoke(validation.Error ?? "Validation failed.", true);
                return false;
            }

            IsBusy = true;
            try
            {
                var outcome = await _privacyAdapter.SetPrivacyBatchAsync(targets, true, preview, IsPortableMode, ct);
                if (outcome.RecordedTransactions.Count > 0)
                {
                    await _txAdapter.RecordBatchAsync(outcome.RecordedTransactions, ct);
                    var byTarget = outcome.RecordedTransactions.ToDictionary(r => r.TargetId, StringComparer.Ordinal);
                    foreach (var tweak in targets)
                    {
                        if (byTarget.TryGetValue(tweak.TweakId, out var rec))
                        {
                            tweak.IsPrivacyEnabled = true;
                            if (rec.AfterState is StateValue after)
                                tweak.CurrentState = after;
                        }
                    }
                }

                await RefreshUndoCountersAsync(ct);
                OnPropertyChanged(nameof(PrivacyActiveCountBadge));
                _toastCallback?.Invoke(outcome.Message, !outcome.Success);
                return outcome.Success;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task<bool> UndoLastPrivacyAsync(CancellationToken ct = default)
        {
            if (IsBusy)
                return false;

            var active = await _txAdapter.GetActiveTransactionsAsync("tune.privacy", ct);
            var latest = active.FirstOrDefault();
            if (latest == null)
            {
                _toastCallback?.Invoke(IsRtl ? "لا توجد تعديلات خصوصية للتراجع عنها." : "No active privacy change to undo.", false);
                return false;
            }

            IsBusy = true;
            try
            {
                var res = await _txAdapter.RollbackTransactionAsync(latest.TransactionId, ct);
                bool ok = res.Status == RollbackOperationStatus.Succeeded;
                if (ok)
                {
                    var reloaded = await _privacyAdapter.LoadPrivacyTweaksAsync(_isPortableProvider(), ct);
                    PrivacyTweaks.Clear();
                    foreach (var item in reloaded)
                        PrivacyTweaks.Add(item);
                    OnPropertyChanged(nameof(PrivacyActiveCountBadge));
                }
                await RefreshUndoCountersAsync(ct);
                _toastCallback?.Invoke(
                    ok ? (IsRtl ? "تم التراجع عن آخر تعديل خصوصية." : "Restored previous privacy setting.") : (res.Error ?? "Undo failed."),
                    !ok);
                return ok;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task<bool> RestoreAllPrivacyAsync(CancellationToken ct = default)
        {
            if (IsBusy)
                return false;

            var active = await _txAdapter.GetActiveTransactionsAsync("tune.privacy", ct);
            if (active.Count == 0)
                return false;

            IsBusy = true;
            try
            {
                int restored = 0;
                foreach (var rec in active)
                {
                    var res = await _txAdapter.RollbackTransactionAsync(rec.TransactionId, ct);
                    if (res.Status == RollbackOperationStatus.Succeeded)
                        restored++;
                }

                var reloaded = await _privacyAdapter.LoadPrivacyTweaksAsync(_isPortableProvider(), ct);
                PrivacyTweaks.Clear();
                foreach (var item in reloaded)
                    PrivacyTweaks.Add(item);

                await RefreshUndoCountersAsync(ct);
                OnPropertyChanged(nameof(PrivacyActiveCountBadge));
                _toastCallback?.Invoke(
                    IsRtl ? $"تمت استعادة {restored} إعداد خصوصية." : $"Restored {restored} privacy setting(s).",
                    restored == 0);
                return restored > 0;
            }
            finally
            {
                IsBusy = false;
            }
        }

        /// <summary>
        /// Validates service startup requests fail-closed: rejects all 27
        /// HardcodedRedList services, non-curated services, and any state other
        /// than "manual" on apply (never "disabled").
        /// </summary>
        public Task<bool> ValidateServiceStartupRequestAsync(SafeServiceModel? service, string? desiredStartType)
        {
            if (service == null || string.IsNullOrWhiteSpace(service.ServiceName))
                return Task.FromResult(false);

            if (HardcodedRedList.IsCriticalService(service.ServiceName)
                || !HardcodedRedList.ValidateTarget(RedListTargetKind.Service, service.ServiceName, service.DisplayName).IsAllowed)
            {
                return Task.FromResult(false);
            }

            if (!TuneCatalog.IsCuratedSafeService(service.ServiceName))
                return Task.FromResult(false);

            if (!string.Equals(desiredStartType, "manual", StringComparison.Ordinal))
                return Task.FromResult(false);

            return Task.FromResult(true);
        }

        public async Task<bool> SetServiceManualAsync(SafeServiceModel? service, CancellationToken ct = default)
        {
            if (service == null || IsBusy)
                return false;

            IsPortableMode = _isPortableProvider();
            if (IsPortableMode)
            {
                _toastCallback?.Invoke(
                    IsRtl ? "الوضع المحمول: تعديل خدمات ويندوز معطّل بدون UAC." : "Portable mode: Windows service changes are disabled (zero UAC).",
                    true);
                return false;
            }

            if (!await ValidateServiceStartupRequestAsync(service, "manual"))
            {
                _toastCallback?.Invoke(
                    IsRtl ? "مرفوض: الخدمة محمية بالقائمة الحمراء أو خارج النطاق المسموح." : "Blocked: service is protected by HardcodedRedList or outside curated allowlist.",
                    true);
                return false;
            }

            if (service.IsAlreadyManual)
                return false;

            var candidate = new PreviewItem(
                BatchActionAllowlist.ServiceStartupTypeActionId,
                service.ServiceName,
                service.LocalizedTitle,
                0,
                1,
                SafetyBadgeLevel.ManualOnly,
                IsReversible: true,
                ExpectedBefore: new StateValue.Text(service.CurrentStartType),
                TargetKind: RedListTargetKind.Service);

            var preview = _previewEngine.CreatePreview("tune.services", new[] { candidate });
            if (preview.Items.Count == 0)
            {
                _toastCallback?.Invoke("Blocked by HardcodedRedList.", true);
                return false;
            }

            string title = IsRtl ? $"تحويل الخدمة إلى Manual: {service.ServiceName}" : $"Set Service to Manual: {service.ServiceName}";
            string badge = IsRtl ? "Manual فقط" : "Manual Only";
            string body = IsRtl
                ? $"{service.LocalizedImpact}\nالحالة الحالية: {service.StartTypeBadgeText} → Manual (بدء عند الطلب فقط، بدون تعطيل نهائي)."
                : $"{service.LocalizedImpact}\nStart type: {service.StartTypeBadgeText} → Manual (on-demand only, never Disabled).";

            if (!await _previewHost.ConfirmPreviewAsync(title, badge, body, preview, isWarning: true, ct))
            {
                _toastCallback?.Invoke(IsRtl ? "تم إلغاء المعاينة." : "Preview cancelled — service unchanged.", false);
                return false;
            }

            var validation = _previewEngine.ValidateForExecution(preview, preview.Items);
            if (!validation.IsValid)
            {
                _toastCallback?.Invoke(validation.Error ?? "Validation failed.", true);
                return false;
            }

            IsBusy = true;
            try
            {
                var outcome = await _servicesAdapter.SetServiceManualAsync(service, preview, IsPortableMode, ct);
                if (!outcome.Success)
                {
                    _toastCallback?.Invoke(outcome.Message, true);
                    return false;
                }

                if (outcome.RecordedTransactions.Count > 0)
                    await _txAdapter.RecordBatchAsync(outcome.RecordedTransactions, ct);

                service.CurrentStartType = "manual";
                service.CanRestore = true;
                _toastCallback?.Invoke(outcome.Message, false);
                return true;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task<bool> RestoreServiceAsync(SafeServiceModel? service, CancellationToken ct = default)
        {
            if (service == null || IsBusy)
                return false;

            IsPortableMode = _isPortableProvider();
            if (IsPortableMode)
            {
                _toastCallback?.Invoke(
                    IsRtl ? "الوضع المحمول: استعادة الخدمات معطّلة بدون UAC." : "Portable mode: service restore is disabled (zero UAC).",
                    true);
                return false;
            }

            if (HardcodedRedList.IsCriticalService(service.ServiceName)
                || !TuneCatalog.IsCuratedSafeService(service.ServiceName))
            {
                return false;
            }

            var active = await _txAdapter.GetActiveTransactionsAsync("tune.services", ct);
            var rec = active.FirstOrDefault(r => string.Equals(r.TargetId, service.ServiceName, StringComparison.OrdinalIgnoreCase));
            if (rec == null)
                return false;

            IsBusy = true;
            try
            {
                var res = await _txAdapter.RollbackTransactionAsync(rec.TransactionId, ct);
                bool ok = res.Status == RollbackOperationStatus.Succeeded;
                if (ok)
                {
                    if (rec.BeforeState is StateValue.Text prev)
                        service.CurrentStartType = prev.Value;
                    var remaining = await _txAdapter.GetActiveTransactionsAsync("tune.services", ct);
                    service.CanRestore = remaining.Any(r => string.Equals(r.TargetId, service.ServiceName, StringComparison.OrdinalIgnoreCase));
                }

                _toastCallback?.Invoke(
                    ok ? (IsRtl ? $"تمت استعادة {service.ServiceName}." : $"Restored {service.ServiceName} to original startup type.") : (res.Error ?? "Restore failed."),
                    !ok);
                return ok;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task<bool> SelectPowerPlanAsync(PowerPlanModel? targetPlan, CancellationToken ct = default)
        {
            if (targetPlan == null || targetPlan.SchemeGuid == Guid.Empty || IsBusy)
                return false;
            if (targetPlan.SchemeGuid == ActivePowerPlanGuid)
                return false;

            var candidate = new PreviewItem(
                TuneConstants.PowerPlanActionId,
                "active-powerplan",
                $"PowerScheme:{targetPlan.SchemeGuid:N}",
                0,
                1,
                SafetyBadgeLevel.Safe,
                IsReversible: true,
                ExpectedBefore: new StateValue.Text(ActivePowerPlanGuid.ToString("D")),
                TargetKind: RedListTargetKind.Generic);

            var preview = _previewEngine.CreatePreview("tune.profiles.power", new[] { candidate });
            if (preview.Items.Count == 0)
                return false;

            string title = IsRtl ? $"تبديل خطة الطاقة: {targetPlan.FriendlyName}" : $"Switch Power Plan: {targetPlan.FriendlyName}";
            string badge = IsRtl ? "خطة حقيقية" : "OS Power Plan";
            string body = IsRtl
                ? $"سيتم تفعيل خطة طاقة ويندوز الحقيقية \"{targetPlan.FriendlyName}\" مع حفظ الخطة السابقة للتراجع السريع."
                : $"Switch active Windows Power Plan from \"{ActivePowerPlanName}\" to \"{targetPlan.FriendlyName}\". Previous scheme GUID is logged for 1-click Undo.";

            if (!await _previewHost.ConfirmPreviewAsync(title, badge, body, preview, isWarning: false, ct))
            {
                _toastCallback?.Invoke(IsRtl ? "تم إلغاء المعاينة." : "Preview cancelled — power plan unchanged.", false);
                return false;
            }

            var validation = _previewEngine.ValidateForExecution(preview, preview.Items);
            if (!validation.IsValid)
            {
                _toastCallback?.Invoke(validation.Error ?? "Validation failed.", true);
                return false;
            }

            IsBusy = true;
            try
            {
                var outcome = await _profilesAdapter.SetPowerPlanAsync(targetPlan, preview, ct);
                if (!outcome.Success)
                {
                    _toastCallback?.Invoke(outcome.Message, true);
                    return false;
                }

                if (outcome.RecordedTransactions.Count > 0)
                    await _txAdapter.RecordBatchAsync(outcome.RecordedTransactions, ct);

                await RefreshProfilesOnlyAsync(ct);
                await RefreshUndoCountersAsync(ct);
                _toastCallback?.Invoke(outcome.Message, false);
                return true;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task<bool> SelectVisualEffectsAsync(VisualEffectsPreset preset, CancellationToken ct = default)
        {
            if (IsBusy || preset == VisualEffectsPreset.Custom)
                return false;
            if (preset == ActiveVisualPreset)
                return false;

            string presetName = preset switch
            {
                VisualEffectsPreset.BestAppearance => IsRtl ? "أفضل مظهر" : "Best Appearance",
                VisualEffectsPreset.BestPerformance => IsRtl ? "أفضل أداء" : "Best Performance",
                _ => IsRtl ? "متوازن (إعداد ويندوز)" : "Balanced (Windows Default)"
            };

            var candidate = new PreviewItem(
                TuneConstants.VisualFxActionId,
                "visual-fx",
                presetName,
                0,
                1,
                SafetyBadgeLevel.Safe,
                IsReversible: true,
                ExpectedBefore: _currentVisualState,
                TargetKind: RedListTargetKind.Generic);

            var preview = _previewEngine.CreatePreview("tune.profiles.visual", new[] { candidate });
            if (preview.Items.Count == 0)
                return false;

            string title = IsRtl ? $"المؤثرات البصرية: {presetName}" : $"Visual Effects: {presetName}";
            string badge = IsRtl ? "آمن • HKCU" : "Safe • HKCU";
            string body = IsRtl
                ? $"تعديل إعدادات VisualFXSetting وUserPreferencesMask الحقيقية في نطاق المستخدم ({presetName}) بدون صلاحية مسؤول."
                : $"Apply real Windows HKCU Visual Effects preset \"{presetName}\" (VisualFXSetting & UserPreferencesMask) with zero UAC. Prior flags are saved for 1-click Undo.";

            if (!await _previewHost.ConfirmPreviewAsync(title, badge, body, preview, isWarning: false, ct))
            {
                _toastCallback?.Invoke(IsRtl ? "تم إلغاء المعاينة." : "Preview cancelled — visual effects unchanged.", false);
                return false;
            }

            var validation = _previewEngine.ValidateForExecution(preview, preview.Items);
            if (!validation.IsValid)
            {
                _toastCallback?.Invoke(validation.Error ?? "Validation failed.", true);
                return false;
            }

            IsBusy = true;
            try
            {
                var outcome = await _profilesAdapter.SetVisualEffectsAsync(preset, preview, ct);
                if (!outcome.Success)
                {
                    _toastCallback?.Invoke(outcome.Message, true);
                    return false;
                }

                if (outcome.RecordedTransactions.Count > 0)
                    await _txAdapter.RecordBatchAsync(outcome.RecordedTransactions, ct);

                await RefreshProfilesOnlyAsync(ct);
                await RefreshUndoCountersAsync(ct);
                _toastCallback?.Invoke(outcome.Message, false);
                return true;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task<bool> UndoLastProfileAsync(CancellationToken ct = default)
        {
            if (IsBusy)
                return false;

            var active = await _txAdapter.GetActiveTransactionsAsync("tune.profiles", ct);
            var latest = active.FirstOrDefault();
            if (latest == null)
                return false;

            IsBusy = true;
            try
            {
                var res = await _txAdapter.RollbackTransactionAsync(latest.TransactionId, ct);
                bool ok = res.Status == RollbackOperationStatus.Succeeded;
                if (ok)
                    await RefreshProfilesOnlyAsync(ct);
                await RefreshUndoCountersAsync(ct);
                _toastCallback?.Invoke(
                    ok ? (IsRtl ? "تمت استعادة الوضع السابق." : "Restored previous profile setting.") : (res.Error ?? "Undo failed."),
                    !ok);
                return ok;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public void RefreshLocalizedLabels()
        {
            foreach (var p in PrivacyTweaks)
                p.RefreshLocalized();
            foreach (var s in SafeServices)
                s.RefreshLocalized();
            OnPropertyChanged(nameof(ActiveVisualPresetText));
            OnPropertyChanged(nameof(PrivacyUndoSummary));
            OnPropertyChanged(nameof(ProfileUndoSummary));
            OnPropertyChanged(nameof(PrivacyActiveCountBadge));
        }

        private async Task RefreshProfilesOnlyAsync(CancellationToken ct)
        {
            var snap = await _profilesAdapter.LoadProfilesSnapshotAsync(ct);
            PowerPlans.Clear();
            foreach (var plan in snap.PowerPlans)
                PowerPlans.Add(plan);

            ActivePowerPlanGuid = snap.ActivePowerPlanGuid;
            ActivePowerPlanName = snap.PowerPlans.FirstOrDefault(p => p.IsActive)?.FriendlyName
                ?? (snap.ActivePowerPlanGuid != Guid.Empty ? snap.ActivePowerPlanGuid.ToString("D") : "--");
            ActiveVisualPreset = snap.ActiveVisualPreset;
            _currentVisualState = snap.CurrentVisualState;
        }

        private async Task RefreshUndoCountersAsync(CancellationToken ct)
        {
            var privacyActive = await _txAdapter.GetActiveTransactionsAsync("tune.privacy", ct);
            PrivacyUndoCount = privacyActive.Count;

            var profileActive = await _txAdapter.GetActiveTransactionsAsync("tune.profiles", ct);
            ProfileUndoCount = profileActive.Count;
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
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
