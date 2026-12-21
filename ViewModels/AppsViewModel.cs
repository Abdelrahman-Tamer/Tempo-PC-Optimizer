using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
    public static class AppsConstants
    {
        public const string GamingCategory = "apps.gaming";
        public const string GamingActionId = "apps.gaming.session";
        public const string EndTaskActionId = "apps.process.end";
        public const string WinGetCategory = "apps.winget";
        public const string WinGetActionId = "apps.winget.upgrade";
    }

    public static class AppsSafetyGuard
    {
        private static readonly HashSet<string> AlwaysProtectedProcessNames =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "tempo",
                "tempo.elevatedhelper",
                "csrss",
                "lsass",
                "wininit",
                "services",
                "smss",
                "svchost",
                "dwm",
                "explorer",
                "msmpeng",
                "securityhealthservice"
            };

        public static string NormalizeProcessName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return string.Empty;

            string trimmed = name.Trim();
            if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed.Substring(0, trimmed.Length - 4);
            return trimmed;
        }

        /// <summary>
        /// Fail-closed check used before BOTH End Task and App Sleep.
        /// Rejects HardcodedRedList matches and the mandatory critical process list
        /// regardless of executable path, plus HardwareMonitorService protection.
        /// </summary>
        public static bool IsProtected(string? processName, string? exePath = null, int sessionId = -1, int pid = -1)
        {
            if (string.IsNullOrWhiteSpace(processName))
                return true;

            string normalized = NormalizeProcessName(processName);
            if (string.IsNullOrEmpty(normalized))
                return true;

            if (AlwaysProtectedProcessNames.Contains(normalized))
                return true;

            if (HardcodedRedList.IsRedListed(normalized) || HardcodedRedList.IsRedListed(processName))
                return true;

            if (pid > 0)
            {
                try
                {
                    using var self = Process.GetCurrentProcess();
                    if (pid == self.Id)
                        return true;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) { }
            }

            if (sessionId == 0)
                return true;

            if (!string.IsNullOrWhiteSpace(exePath))
            {
                if (HardwareMonitorService.IsProtectedProcess(normalized, exePath, sessionId))
                    return true;
            }

            return false;
        }

        public static bool IsAppProtected(RunningAppSnapshot snapshot)
        {
            if (snapshot == null)
                return true;

            if (IsProtected(snapshot.MainProcessName, snapshot.MainPath, -1, snapshot.MainPid))
                return true;

            if (snapshot.Instances.Count > 0)
            {
                foreach (var inst in snapshot.Instances)
                {
                    if (IsProtected(inst.Name, inst.Path, inst.SessionId, inst.Pid))
                        return true;
                }
            }

            foreach (var proc in snapshot.AssociatedProcesses)
            {
                if (IsProtected(proc))
                    return true;
            }

            return false;
        }
    }

    public sealed record RunningAppSnapshot(
        string AppKey,
        string DisplayName,
        string MainProcessName,
        double RamMb,
        int InstanceCount,
        bool HasActiveWindow,
        IReadOnlyList<ProcessIdentity> Instances,
        IReadOnlyList<string> AssociatedProcesses,
        ImageSource? IconSource = null,
        int MainPid = 0,
        string MainPath = "",
        double RamPercentOfTotal = 0);

    public interface IRunningAppsAdapter
    {
        Task<IReadOnlyList<RunningAppSnapshot>> GetRunningAppsAsync(CancellationToken ct = default);
        Task<(bool Succeeded, double FreedMb, string Message)> CloseAppsGracefullyAsync(
            IReadOnlyList<ProcessIdentity> instances,
            CancellationToken ct = default);
    }

    public interface IGamingSleepAdapter
    {
        Guid GetActivePowerPlanGuid();
        Guid? FindHighPerformancePlanGuid();
        bool SetPowerPlan(Guid schemeGuid);
        (bool Succeeded, ProcessPriorityClass OriginalPriority, string? Error) SleepProcess(ProcessIdentity identity);
        (bool Succeeded, string? Error) WakeProcess(ProcessIdentity identity, ProcessPriorityClass originalPriority);
    }

    public interface IWinGetAdapter
    {
        Task<(bool Available, string? Reason)> CheckAvailabilityAsync(CancellationToken ct = default);
        Task<IReadOnlyList<WinGetPackageUpdate>> GetAvailableUpdatesAsync(CancellationToken ct = default);
        Task<(bool Succeeded, string Message)> UpgradePackageAsync(string packageId, CancellationToken ct = default);
    }

    public interface IAppsTransactionAdapter
    {
        Task RecordAsync(TransactionRecord record, CancellationToken ct = default);
        Task<IReadOnlyList<TransactionRecord>> GetHistoryAsync(CancellationToken ct = default);
        Task<RollbackExecutionResult> RollbackAsync(Guid transactionId, CancellationToken ct = default);
    }

    public interface IAppsPreviewHost
    {
        Task<bool> ConfirmPreviewAsync(
            string title,
            string badgeText,
            string summaryBody,
            OperationPreview preview,
            bool isWarning,
            CancellationToken ct = default);
    }

    public sealed class HardwareRunningAppsAdapter : IRunningAppsAdapter
    {
        private readonly HardwareMonitorService _hardwareMonitor;

        public HardwareRunningAppsAdapter(HardwareMonitorService hardwareMonitor)
            => _hardwareMonitor = hardwareMonitor ?? throw new ArgumentNullException(nameof(hardwareMonitor));

        public async Task<IReadOnlyList<RunningAppSnapshot>> GetRunningAppsAsync(CancellationToken ct = default)
        {
            var items = await Task.Run(() => _hardwareMonitor.GetAllRunningProcesses(), ct);
            return items.Select(p => new RunningAppSnapshot(
                AppKey: p.AppKey,
                DisplayName: p.DisplayName,
                MainProcessName: p.MainProcessName,
                RamMb: p.RamMb,
                InstanceCount: p.InstanceCount,
                HasActiveWindow: p.HasActiveWindow,
                Instances: p.Instances.ToList(),
                AssociatedProcesses: p.AssociatedProcesses.ToList(),
                IconSource: p.IconSource,
                MainPid: p.MainPid,
                MainPath: p.MainPath,
                RamPercentOfTotal: p.RamPercentOfTotal)).ToList();
        }

        public async Task<(bool Succeeded, double FreedMb, string Message)> CloseAppsGracefullyAsync(
            IReadOnlyList<ProcessIdentity> instances,
            CancellationToken ct = default)
        {
            var safeTargets = instances
                .Where(i => !AppsSafetyGuard.IsProtected(i.Name, i.Path, i.SessionId, i.Pid))
                .ToList();

            if (safeTargets.Count == 0)
                return (false, 0, "Target is protected and cannot be closed.");

            return await Task.Run(() => _hardwareMonitor.TerminateProcesses(safeTargets), ct);
        }
    }

    public sealed class SystemGamingSleepAdapter : IGamingSleepAdapter
    {
        private const int ProcessPowerThrottling = 4;
        private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
        private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_POWER_THROTTLING_STATE
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProcessInformation(
            IntPtr hProcess,
            int processInformationClass,
            ref PROCESS_POWER_THROTTLING_STATE processInformation,
            int processInformationSize);

        private static readonly Guid HighPerformanceGuid = Guid.Parse("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

        public Guid GetActivePowerPlanGuid() => TuneSystemService.GetActivePowerSchemeGuid();

        public Guid? FindHighPerformancePlanGuid()
        {
            try
            {
                var schemes = TuneSystemService.GetAvailablePowerSchemes(out _);
                var high = schemes.FirstOrDefault(s =>
                    s.SchemeGuid == HighPerformanceGuid ||
                    s.FriendlyName.Contains("High performance", StringComparison.OrdinalIgnoreCase) ||
                    s.FriendlyName.Contains("Ultimate Performance", StringComparison.OrdinalIgnoreCase));
                return high?.SchemeGuid;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return null;
            }
        }

        public bool SetPowerPlan(Guid schemeGuid)
        {
            if (schemeGuid == Guid.Empty)
                return false;
            return TuneSystemService.SetActivePowerScheme(schemeGuid);
        }

        public (bool Succeeded, ProcessPriorityClass OriginalPriority, string? Error) SleepProcess(ProcessIdentity identity)
        {
            if (AppsSafetyGuard.IsProtected(identity.Name, identity.Path, identity.SessionId, identity.Pid))
                return (false, ProcessPriorityClass.Normal, "Protected process cannot be slept.");

            try
            {
                using var proc = Process.GetProcessById(identity.Pid);
                ProcessPriorityClass original = proc.PriorityClass;
                proc.PriorityClass = ProcessPriorityClass.BelowNormal;
                ApplyEcoQoS(proc.Handle, enable: true);
                return (true, original, null);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
            {
                return (false, ProcessPriorityClass.Normal, ex.Message);
            }
        }

        public (bool Succeeded, string? Error) WakeProcess(ProcessIdentity identity, ProcessPriorityClass originalPriority)
        {
            try
            {
                using var proc = Process.GetProcessById(identity.Pid);
                ApplyEcoQoS(proc.Handle, enable: false);
                proc.PriorityClass = originalPriority;
                return (true, null);
            }
            catch (ArgumentException)
            {
                // Already exited; nothing left to restore.
                return (true, null);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                return (false, ex.Message);
            }
        }

        private static void ApplyEcoQoS(IntPtr handle, bool enable)
        {
            try
            {
                var state = new PROCESS_POWER_THROTTLING_STATE
                {
                    Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                    ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                    StateMask = enable ? PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0
                };
                SetProcessInformation(handle, ProcessPowerThrottling, ref state, Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
    }

    public sealed class WinGetCliAdapter : IWinGetAdapter
    {
        private readonly WinGetService _service = new();

        public Task<(bool Available, string? Reason)> CheckAvailabilityAsync(CancellationToken ct = default)
            => _service.CheckAvailabilityAsync(ct);

        public Task<IReadOnlyList<WinGetPackageUpdate>> GetAvailableUpdatesAsync(CancellationToken ct = default)
            => _service.GetAvailableUpdatesAsync(ct);

        public Task<(bool Succeeded, string Message)> UpgradePackageAsync(string packageId, CancellationToken ct = default)
            => _service.UpgradePackageAsync(packageId, ct);
    }

    public sealed class OptimizationAppsTransactionAdapter : IAppsTransactionAdapter
    {
        private readonly OptimizationTransactionEngine _engine;

        public OptimizationAppsTransactionAdapter(OptimizationTransactionEngine engine)
            => _engine = engine ?? throw new ArgumentNullException(nameof(engine));

        public Task RecordAsync(TransactionRecord record, CancellationToken ct = default)
            => _engine.RecordAsync(record, ct);

        public Task<IReadOnlyList<TransactionRecord>> GetHistoryAsync(CancellationToken ct = default)
            => _engine.GetHistoryAsync(ct);

        public Task<RollbackExecutionResult> RollbackAsync(Guid transactionId, CancellationToken ct = default)
            => _engine.RollbackAsync(transactionId, ct);
    }

    public sealed class RunningAppItemModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        public RunningAppSnapshot Snapshot { get; }
        public bool IsProtected { get; }

        public RunningAppItemModel(RunningAppSnapshot snapshot)
        {
            Snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
            IsProtected = AppsSafetyGuard.IsAppProtected(snapshot);
        }

        private static bool IsRtl => string.Equals(LocalizationManager.CurrentLanguage, "ar", StringComparison.OrdinalIgnoreCase);

        public string AppKey => Snapshot.AppKey;
        public string DisplayName => Snapshot.DisplayName;
        public string MainProcessName => Snapshot.MainProcessName;
        public double RamMb => Snapshot.RamMb;
        public double RamPercentOfTotal => Snapshot.RamPercentOfTotal;
        public int InstanceCount => Snapshot.InstanceCount;
        public ImageSource? IconSource => Snapshot.IconSource;
        public IReadOnlyList<ProcessIdentity> Instances => Snapshot.Instances;

        public string RamFormatted => AppsViewModel.FormatRam(Snapshot.RamMb);

        public string Monogram => !string.IsNullOrEmpty(DisplayName)
            ? DisplayName.Substring(0, 1).ToUpperInvariant()
            : (!string.IsNullOrEmpty(MainProcessName) ? MainProcessName.Substring(0, 1).ToUpperInvariant() : "A");

        public string BadgeText => Snapshot.HasActiveWindow
            ? (IsRtl ? "نشط" : "Active")
            : (IsRtl ? "خلفية" : "Background");

        public string SubtitleText
        {
            get
            {
                string procPart = IsRtl
                    ? (Snapshot.InstanceCount > 1 ? $"{Snapshot.InstanceCount} عمليات" : "عملية واحدة")
                    : (Snapshot.InstanceCount > 1 ? $"{Snapshot.InstanceCount} processes" : "1 process");
                return procPart;
            }
        }

        public Visibility HasIconVisibility => IconSource != null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility FallbackIconVisibility => IconSource == null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility EndButtonVisibility => IsProtected ? Visibility.Collapsed : Visibility.Visible;
        public Visibility ProtectedBadgeVisibility => IsProtected ? Visibility.Visible : Visibility.Collapsed;
        public string EndButtonText => IsRtl ? "إنهاء" : "End";
        public string ProtectedLabel => IsRtl ? "محمي" : "Protected";

        public void RefreshLocalized()
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    public sealed class SleepAppItemModel : INotifyPropertyChanged
    {
        private bool _isSleeping;
        private bool _isSelectedForGaming;

        public event PropertyChangedEventHandler? PropertyChanged;

        public RunningAppSnapshot Snapshot { get; }
        public bool IsProtected { get; }

        public SleepAppItemModel(RunningAppSnapshot snapshot)
        {
            Snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
            IsProtected = AppsSafetyGuard.IsAppProtected(snapshot);
        }

        private static bool IsRtl => string.Equals(LocalizationManager.CurrentLanguage, "ar", StringComparison.OrdinalIgnoreCase);

        public string AppKey => Snapshot.AppKey;
        public string DisplayName => Snapshot.DisplayName;
        public string MainProcessName => Snapshot.MainProcessName;
        public double RamMb => Snapshot.RamMb;
        public string RamFormatted => AppsViewModel.FormatRam(Snapshot.RamMb);
        public ImageSource? IconSource => Snapshot.IconSource;
        public IReadOnlyList<ProcessIdentity> Instances => Snapshot.Instances;
        public Visibility HasIconVisibility => IconSource != null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility FallbackIconVisibility => IconSource == null ? Visibility.Visible : Visibility.Collapsed;

        public string Monogram => !string.IsNullOrEmpty(DisplayName)
            ? DisplayName.Substring(0, 1).ToUpperInvariant()
            : (!string.IsNullOrEmpty(MainProcessName) ? MainProcessName.Substring(0, 1).ToUpperInvariant() : "A");

        public bool IsSleeping
        {
            get => _isSleeping;
            set
            {
                if (_isSleeping != value)
                {
                    _isSleeping = value;
                    NotifyAll();
                }
            }
        }

        public bool IsSelectedForGaming
        {
            get => _isSelectedForGaming;
            set
            {
                bool clamped = !IsProtected && value;
                if (_isSelectedForGaming != clamped)
                {
                    _isSelectedForGaming = clamped;
                    NotifyAll();
                }
            }
        }

        public string StatusBadgeText => IsProtected
            ? (IsRtl ? "محمي" : "Protected")
            : IsSleeping
                ? (IsRtl ? "سكون" : "EcoQoS")
                : (IsRtl ? "نشط" : "Normal");

        public string ActionButtonText => IsSleeping
            ? (IsRtl ? "إيقاظ" : "Wake")
            : (IsRtl ? "سكون" : "Sleep");

        public bool CanToggleSleep => !IsProtected;
        public Visibility SleepBadgeVisibility => IsSleeping ? Visibility.Visible : Visibility.Collapsed;
        public Visibility NormalBadgeVisibility => (!IsSleeping && !IsProtected) ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ProtectedBadgeVisibility => IsProtected ? Visibility.Visible : Visibility.Collapsed;

        public void RefreshLocalized() => NotifyAll();

        private void NotifyAll()
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    public sealed class WinGetUpdateItemModel : INotifyPropertyChanged
    {
        private bool _isSelected = true;
        private bool _isUpdating;
        private bool _isUpdated;

        public event PropertyChangedEventHandler? PropertyChanged;

        public WinGetPackageUpdate Package { get; }

        public WinGetUpdateItemModel(WinGetPackageUpdate package)
            => Package = package ?? throw new ArgumentNullException(nameof(package));

        private static bool IsRtl => string.Equals(LocalizationManager.CurrentLanguage, "ar", StringComparison.OrdinalIgnoreCase);

        public string Name => Package.Name;
        public string PackageId => Package.PackageId;
        public string CurrentVersion => Package.CurrentVersion;
        public string AvailableVersion => Package.AvailableVersion;
        public string VersionDelta => $"{Package.CurrentVersion} → {Package.AvailableVersion}";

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

        public bool IsUpdating
        {
            get => _isUpdating;
            set
            {
                if (_isUpdating != value)
                {
                    _isUpdating = value;
                    NotifyAll();
                }
            }
        }

        public bool IsUpdated
        {
            get => _isUpdated;
            set
            {
                if (_isUpdated != value)
                {
                    _isUpdated = value;
                    NotifyAll();
                }
            }
        }

        public string UpdateButtonText => IsUpdated
            ? (IsRtl ? "محدّث" : "Updated")
            : (IsRtl ? "تحديث" : "Update");

        public bool CanUpdate => !IsUpdating && !IsUpdated;

        public void RefreshLocalized() => NotifyAll();

        private void NotifyAll()
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    public sealed class AppsViewModel : INotifyPropertyChanged
    {
        private readonly IRunningAppsAdapter _runningAdapter;
        private readonly IGamingSleepAdapter _gamingAdapter;
        private readonly IWinGetAdapter _winGetAdapter;
        private readonly IAppsTransactionAdapter _txAdapter;
        private readonly IAppsPreviewHost _previewHost;
        private readonly PreviewContractEngine _previewEngine;

        private readonly List<RunningAppItemModel> _allRunningApps = new();
        private readonly Dictionary<int, (ProcessIdentity Identity, ProcessPriorityClass OriginalPriority)> _sleptProcesses = new();
        private readonly object _sleepLock = new();

        private string _searchQuery = string.Empty;
        private string _summaryText = string.Empty;
        private bool _isRefreshing;
        private bool _isGamingModeActive;
        private Guid? _priorPowerPlanGuid;
        private Guid? _lastGamingTransactionId;
        private bool _isWinGetAvailable = true;
        private bool _isCheckingWinGet;
        private bool _isUpdatingWinGet;
        private string _winGetStatusText = string.Empty;
        private string _statusMessage = string.Empty;

        public event PropertyChangedEventHandler? PropertyChanged;

        public ObservableCollection<RunningAppItemModel> RunningApps { get; } = new();
        public ObservableCollection<SleepAppItemModel> SleepApps { get; } = new();
        public ObservableCollection<WinGetUpdateItemModel> WinGetUpdates { get; } = new();

        public AppsViewModel(
            IRunningAppsAdapter runningAdapter,
            IGamingSleepAdapter gamingAdapter,
            IWinGetAdapter winGetAdapter,
            IAppsTransactionAdapter txAdapter,
            IAppsPreviewHost previewHost,
            PreviewContractEngine previewEngine)
        {
            _runningAdapter = runningAdapter ?? throw new ArgumentNullException(nameof(runningAdapter));
            _gamingAdapter = gamingAdapter ?? throw new ArgumentNullException(nameof(gamingAdapter));
            _winGetAdapter = winGetAdapter ?? throw new ArgumentNullException(nameof(winGetAdapter));
            _txAdapter = txAdapter ?? throw new ArgumentNullException(nameof(txAdapter));
            _previewHost = previewHost ?? throw new ArgumentNullException(nameof(previewHost));
            _previewEngine = previewEngine ?? throw new ArgumentNullException(nameof(previewEngine));

            UpdateSummaryText();
            UpdateWinGetDefaultStatus();
        }

        private static bool IsRtl => string.Equals(LocalizationManager.CurrentLanguage, "ar", StringComparison.OrdinalIgnoreCase);

        public string SearchQuery
        {
            get => _searchQuery;
            set
            {
                if (SetField(ref _searchQuery, value ?? string.Empty))
                {
                    ApplyRunningFilter();
                    OnPropertyChanged(nameof(HasNoSearchResults));
                    OnPropertyChanged(nameof(NoResultsVisibility));
                }
            }
        }

        public string SummaryText
        {
            get => _summaryText;
            private set => SetField(ref _summaryText, value);
        }

        public bool IsRefreshing
        {
            get => _isRefreshing;
            private set => SetField(ref _isRefreshing, value);
        }

        public bool IsGamingModeActive
        {
            get => _isGamingModeActive;
            private set
            {
                if (SetField(ref _isGamingModeActive, value))
                {
                    OnPropertyChanged(nameof(GamingStatusBadgeText));
                    OnPropertyChanged(nameof(GamingToggleButtonText));
                    OnPropertyChanged(nameof(GamingRestoreBannerVisibility));
                    OnPropertyChanged(nameof(GamingActiveNoteText));
                }
            }
        }

        public int ActiveSleepCount
        {
            get
            {
                lock (_sleepLock)
                    return _sleptProcesses.Count;
            }
        }

        public string GamingStatusBadgeText => IsGamingModeActive
            ? (IsRtl ? "نشط" : "Active")
            : (IsRtl ? "متوقف" : "Off");

        public string GamingToggleButtonText => IsGamingModeActive
            ? (IsRtl ? "إنهاء واستعادة" : "Exit & Restore")
            : (IsRtl ? "تفعيل" : "Enable");

        public string GamingActiveNoteText => IsRtl
            ? $"تم تفعيل خطة الأداء العالي • {ActiveSleepCount} عمليات في وضع EcoQoS"
            : $"High Performance active • {ActiveSleepCount} process(es) throttled to EcoQoS";

        public Visibility GamingRestoreBannerVisibility => IsGamingModeActive ? Visibility.Visible : Visibility.Collapsed;

        public bool IsWinGetAvailable
        {
            get => _isWinGetAvailable;
            private set
            {
                if (SetField(ref _isWinGetAvailable, value))
                {
                    OnPropertyChanged(nameof(WinGetUnavailableVisibility));
                    OnPropertyChanged(nameof(WinGetContentVisibility));
                }
            }
        }

        public bool IsCheckingWinGet
        {
            get => _isCheckingWinGet;
            private set => SetField(ref _isCheckingWinGet, value);
        }

        public bool IsUpdatingWinGet
        {
            get => _isUpdatingWinGet;
            private set => SetField(ref _isUpdatingWinGet, value);
        }

        public string WinGetStatusText
        {
            get => _winGetStatusText;
            private set => SetField(ref _winGetStatusText, value);
        }

        public string StatusMessage
        {
            get => _statusMessage;
            private set => SetField(ref _statusMessage, value);
        }

        public bool HasNoSearchResults => _allRunningApps.Count > 0 && RunningApps.Count == 0;
        public Visibility NoResultsVisibility => HasNoSearchResults ? Visibility.Visible : Visibility.Collapsed;
        public Visibility WinGetUnavailableVisibility => IsWinGetAvailable ? Visibility.Collapsed : Visibility.Visible;
        public Visibility WinGetContentVisibility => IsWinGetAvailable ? Visibility.Visible : Visibility.Collapsed;
        public bool HasWinGetUpdates => WinGetUpdates.Count > 0;
        public Visibility EmptyWinGetVisibility => (IsWinGetAvailable && WinGetUpdates.Count == 0) ? Visibility.Visible : Visibility.Collapsed;
        public Visibility EmptySleepVisibility => SleepApps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        public static string FormatRam(double ramMb)
        {
            if (ramMb >= 1024.0)
                return $"{(ramMb / 1024.0):F2} GB";
            return $"{ramMb:F0} MB";
        }

        public async Task RefreshRunningAppsAsync(CancellationToken ct = default)
        {
            if (IsRefreshing) return;
            IsRefreshing = true;

            try
            {
                var snapshots = await _runningAdapter.GetRunningAppsAsync(ct);
                _allRunningApps.Clear();
                foreach (var snap in snapshots)
                    _allRunningApps.Add(new RunningAppItemModel(snap));

                ApplyRunningFilter();
                SyncSleepApps(snapshots);
                UpdateSummaryText();
                OnPropertyChanged(nameof(HasNoSearchResults));
                OnPropertyChanged(nameof(NoResultsVisibility));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                StatusMessage = ex.Message;
            }
            finally
            {
                IsRefreshing = false;
            }
        }

        public async Task<bool> EndAppAsync(RunningAppItemModel? item, CancellationToken ct = default)
        {
            if (item == null || item.Instances.Count == 0)
            {
                StatusMessage = IsRtl ? "التطبيق لم يعد يعمل." : "Process is no longer running.";
                return false;
            }

            if (item.IsProtected || AppsSafetyGuard.IsAppProtected(item.Snapshot))
            {
                StatusMessage = IsRtl
                    ? $"تم حظر إنهاء {item.DisplayName} لأنه عملية محمية."
                    : $"Blocked: {item.DisplayName} is a protected system process.";
                return false;
            }

            var previewItems = item.Instances.Select(inst => new PreviewItem(
                ActionId: AppsConstants.EndTaskActionId,
                TargetId: $"{inst.Name}:{inst.Pid}",
                DisplayName: item.DisplayName,
                ByteCount: Math.Max(0, (long)(item.RamMb / Math.Max(1, item.Instances.Count) * 1024.0 * 1024.0)),
                ItemCount: 1,
                SafetyBadge: SafetyBadgeLevel.RequiresConfirmation,
                IsReversible: false,
                TargetKind: RedListTargetKind.Generic,
                Notes: "Unsaved work will be lost.")).ToList();

            var preview = _previewEngine.CreatePreview("apps.end", previewItems);
            if (preview.Items.Count == 0)
            {
                StatusMessage = IsRtl ? "الهدف محمي ولا يمكن إنهاؤه." : "Target is protected and cannot be ended.";
                return false;
            }

            string title = IsRtl ? "إنهاء المهمة" : "End Task";
            string badge = IsRtl ? "يتطلب تأكيد" : "Requires Confirmation";
            string body = IsRtl
                ? $"سيتم إغلاق {item.DisplayName} ({item.InstanceCount} عملية • {item.RamFormatted}). أي عمل غير محفوظ سيضيع. هل تريد المتابعة؟"
                : $"Close {item.DisplayName} ({item.InstanceCount} process(es) • {item.RamFormatted})? Any unsaved work will be lost.";

            bool confirmed = await _previewHost.ConfirmPreviewAsync(title, badge, body, preview, isWarning: true, ct);
            if (!confirmed)
                return false;

            var (succeeded, freedMb, message) = await _runningAdapter.CloseAppsGracefullyAsync(item.Instances, ct);
            StatusMessage = succeeded
                ? (IsRtl
                    ? $"تم إغلاق {item.DisplayName} • تم توفير {FormatRam(freedMb)}"
                    : $"Closed {item.DisplayName} • Freed {FormatRam(freedMb)}")
                : message;

            if (succeeded)
                await RefreshRunningAppsAsync(ct);

            return succeeded;
        }

        public async Task ToggleGamingModeAsync(CancellationToken ct = default)
        {
            if (IsGamingModeActive)
            {
                await RestoreAllAsync(ct);
                return;
            }

            var selectedForSleep = SleepApps
                .Where(a => a.IsSelectedForGaming && !a.IsProtected && !AppsSafetyGuard.IsAppProtected(a.Snapshot))
                .ToList();

            Guid priorPlan = _gamingAdapter.GetActivePowerPlanGuid();
            Guid? highPerfPlan = _gamingAdapter.FindHighPerformancePlanGuid();

            var previewCandidates = new List<PreviewItem>();
            if (highPerfPlan.HasValue)
            {
                previewCandidates.Add(new PreviewItem(
                    ActionId: AppsConstants.GamingActionId,
                    TargetId: "powerplan:high-performance",
                    DisplayName: IsRtl ? "خطة الطاقة: الأداء العالي" : "Power Plan: High Performance",
                    ByteCount: 0,
                    ItemCount: 1,
                    SafetyBadge: SafetyBadgeLevel.RequiresConfirmation,
                    IsReversible: true,
                    ExpectedBefore: new StateValue.Text(priorPlan.ToString("D"))));
            }

            foreach (var app in selectedForSleep)
            {
                previewCandidates.Add(new PreviewItem(
                    ActionId: AppsConstants.GamingActionId,
                    TargetId: $"sleep:{app.MainProcessName}",
                    DisplayName: app.DisplayName,
                    ByteCount: (long)(app.RamMb * 1024.0 * 1024.0),
                    ItemCount: app.Instances.Count,
                    SafetyBadge: SafetyBadgeLevel.RequiresConfirmation,
                    IsReversible: true));
            }

            if (previewCandidates.Count == 0)
            {
                StatusMessage = IsRtl
                    ? "اختر تطبيقاً واحداً على الأقل أو تأكد من توفر خطة الأداء العالي."
                    : "Select at least one non-essential app or ensure a High Performance power plan exists.";
                return;
            }

            var preview = _previewEngine.CreatePreview(AppsConstants.GamingCategory, previewCandidates);
            string title = IsRtl ? "تفعيل وضع الألعاب" : "Enable Gaming Mode";
            string badge = IsRtl ? "قابل للاستعادة بالكامل" : "Fully Reversible";
            string body = IsRtl
                ? $"سيتم التبديل إلى خطة الأداء العالي (حفظ الخطة السابقة) وتهدئة {selectedForSleep.Count} تطبيق(ات) بوضع EcoQoS. يتم استعادة كل شيء عند الإيقاف أو إغلاق البرنامج."
                : $"Switch to High Performance power plan (saving your current plan GUID) and throttle {selectedForSleep.Count} selected app(s) using BelowNormal + EcoQoS. Everything restores on OFF or window exit.";

            bool confirmed = await _previewHost.ConfirmPreviewAsync(title, badge, body, preview, isWarning: false, ct);
            if (!confirmed)
                return;

            _priorPowerPlanGuid = priorPlan;
            if (highPerfPlan.HasValue && highPerfPlan.Value != priorPlan)
                _gamingAdapter.SetPowerPlan(highPerfPlan.Value);

            var sleptAppNames = new List<string>();
            foreach (var app in selectedForSleep)
            {
                if (await SleepAppAsync(app, ct))
                    sleptAppNames.Add(app.DisplayName);
            }

            var txId = Guid.NewGuid();
            _lastGamingTransactionId = txId;
            await _txAdapter.RecordAsync(new TransactionRecord(
                TransactionId: txId,
                BatchGroupId: txId,
                TimestampUtc: DateTimeOffset.UtcNow,
                Category: AppsConstants.GamingCategory,
                TargetId: "gaming-session",
                ActionId: AppsConstants.GamingActionId,
                DisplayTitleKey: IsRtl ? "وضع الألعاب" : "Gaming Mode",
                BeforeState: new StateValue.Text(priorPlan.ToString("D")),
                AfterState: new StateValue.Text(highPerfPlan?.ToString("D") ?? priorPlan.ToString("D")),
                IsReversible: true,
                Status: TransactionRecordStatus.Applied,
                Metadata: new Dictionary<string, string>
                {
                    ["sleptApps"] = string.Join(", ", sleptAppNames)
                }), ct);

            IsGamingModeActive = true;
            NotifySleepCounts();
            StatusMessage = IsRtl
                ? $"وضع الألعاب نشط • {sleptAppNames.Count} تطبيق(ات) في وضع السكون"
                : $"Gaming Mode active • {sleptAppNames.Count} app(s) in EcoQoS Sleep";
        }

        public async Task<bool> SleepAppAsync(SleepAppItemModel? item, CancellationToken ct = default)
        {
            if (item == null || item.IsProtected || AppsSafetyGuard.IsAppProtected(item.Snapshot))
            {
                StatusMessage = IsRtl
                    ? "لا يمكن وضع عملية نظام محمية في وضع السكون."
                    : "Protected system processes cannot be put to sleep.";
                return false;
            }

            bool anySlept = false;
            foreach (var inst in item.Instances)
            {
                if (AppsSafetyGuard.IsProtected(inst.Name, inst.Path, inst.SessionId, inst.Pid))
                    continue;

                var (succeeded, originalPriority, _) = _gamingAdapter.SleepProcess(inst);
                if (succeeded)
                {
                    lock (_sleepLock)
                        _sleptProcesses[inst.Pid] = (inst, originalPriority);
                    anySlept = true;
                }
            }

            if (anySlept)
            {
                item.IsSleeping = true;
                NotifySleepCounts();
            }

            return await Task.FromResult(anySlept);
        }

        public async Task WakeAppAsync(SleepAppItemModel? item, CancellationToken ct = default)
        {
            if (item == null) return;

            foreach (var inst in item.Instances)
            {
                (ProcessIdentity Identity, ProcessPriorityClass OriginalPriority)? tracked = null;
                lock (_sleepLock)
                {
                    if (_sleptProcesses.TryGetValue(inst.Pid, out var entry))
                    {
                        tracked = entry;
                        _sleptProcesses.Remove(inst.Pid);
                    }
                }

                if (tracked.HasValue)
                    _gamingAdapter.WakeProcess(tracked.Value.Identity, tracked.Value.OriginalPriority);
            }

            item.IsSleeping = false;
            NotifySleepCounts();
            await Task.CompletedTask;
        }

        public async Task WakeAllAsync(CancellationToken ct = default)
        {
            RestoreSleptProcessesSync();
            await Task.CompletedTask;
        }

        public async Task RestoreAllAsync(CancellationToken ct = default)
        {
            RestoreSleptProcessesSync();

            if (_priorPowerPlanGuid.HasValue && _priorPowerPlanGuid.Value != Guid.Empty)
            {
                _gamingAdapter.SetPowerPlan(_priorPowerPlanGuid.Value);
                _priorPowerPlanGuid = null;
            }

            if (_lastGamingTransactionId.HasValue)
            {
                _lastGamingTransactionId = null;
            }

            IsGamingModeActive = false;
            NotifySleepCounts();
            StatusMessage = IsRtl
                ? "تمت استعادة خطة الطاقة وإيقاظ جميع التطبيقات."
                : "Restored prior power plan and woke all apps.";
            await Task.CompletedTask;
        }

        /// <summary>
        /// Synchronous best-effort cleanup invoked from Window_Closed so App Sleep
        /// and Gaming Mode never leave throttled processes or altered power plans behind.
        /// </summary>
        public void RestoreOnExit()
        {
            try
            {
                RestoreSleptProcessesSync();

                if (_priorPowerPlanGuid.HasValue && _priorPowerPlanGuid.Value != Guid.Empty)
                {
                    _gamingAdapter.SetPowerPlan(_priorPowerPlanGuid.Value);
                    _priorPowerPlanGuid = null;
                }

                IsGamingModeActive = false;
                NotifySleepCounts();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }

        public async Task CheckWinGetUpdatesAsync(CancellationToken ct = default)
        {
            if (IsCheckingWinGet) return;
            IsCheckingWinGet = true;

            try
            {
                var (available, reason) = await _winGetAdapter.CheckAvailabilityAsync(ct);
                IsWinGetAvailable = available;
                WinGetUpdates.Clear();

                if (!available)
                {
                    WinGetStatusText = reason ?? (IsRtl
                        ? "أداة winget.exe غير متوفرة على هذا الجهاز."
                        : "winget.exe is not available on this PC.");
                    NotifyWinGetCounts();
                    return;
                }

                var updates = await _winGetAdapter.GetAvailableUpdatesAsync(ct);
                foreach (var pkg in updates)
                {
                    // Strict package ID validation (fail-closed)
                    if (!WinGetService.IsValidPackageId(pkg.PackageId))
                        continue;

                    WinGetUpdates.Add(new WinGetUpdateItemModel(pkg));
                }

                WinGetStatusText = WinGetUpdates.Count == 0
                    ? (IsRtl ? "جميع الحزم محدّثة." : "All WinGet packages are up to date.")
                    : (IsRtl ? $"{WinGetUpdates.Count} تحديثات متوفرة" : $"{WinGetUpdates.Count} update(s) available");
                NotifyWinGetCounts();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                WinGetStatusText = ex.Message;
            }
            finally
            {
                IsCheckingWinGet = false;
            }
        }

        public async Task UpdateWinGetPackageAsync(WinGetUpdateItemModel? item, CancellationToken ct = default)
        {
            if (item == null || !item.CanUpdate) return;
            await ExecuteWinGetUpgradesAsync(new[] { item }, ct);
        }

        public async Task UpdateSelectedWinGetAsync(CancellationToken ct = default)
        {
            var targets = WinGetUpdates.Where(u => u.IsSelected && u.CanUpdate).ToList();
            if (targets.Count == 0)
            {
                StatusMessage = IsRtl ? "اختر حزمة واحدة على الأقل." : "Select at least one package to update.";
                return;
            }

            await ExecuteWinGetUpgradesAsync(targets, ct);
        }

        public async Task UpdateAllWinGetAsync(CancellationToken ct = default)
        {
            var targets = WinGetUpdates.Where(u => u.CanUpdate).ToList();
            if (targets.Count == 0) return;
            await ExecuteWinGetUpgradesAsync(targets, ct);
        }

        public void RefreshLocalizedLabels()
        {
            UpdateSummaryText();
            foreach (var item in RunningApps)
                item.RefreshLocalized();
            foreach (var item in SleepApps)
                item.RefreshLocalized();
            foreach (var item in WinGetUpdates)
                item.RefreshLocalized();
            OnPropertyChanged(nameof(GamingStatusBadgeText));
            OnPropertyChanged(nameof(GamingToggleButtonText));
            OnPropertyChanged(nameof(GamingActiveNoteText));
            UpdateWinGetDefaultStatus();
        }

        private async Task ExecuteWinGetUpgradesAsync(IReadOnlyList<WinGetUpdateItemModel> targets, CancellationToken ct)
        {
            if (IsUpdatingWinGet) return;

            var validTargets = targets.Where(t => WinGetService.IsValidPackageId(t.PackageId)).ToList();
            if (validTargets.Count == 0)
            {
                StatusMessage = IsRtl ? "تم رفض معرف حزمة غير صالح." : "Rejected invalid package identifier.";
                return;
            }

            var previewItems = validTargets.Select(t => new PreviewItem(
                ActionId: AppsConstants.WinGetActionId,
                TargetId: t.PackageId,
                DisplayName: $"{t.Name} ({t.VersionDelta})",
                ByteCount: 0,
                ItemCount: 1,
                SafetyBadge: SafetyBadgeLevel.RequiresConfirmation,
                IsReversible: false,
                Notes: "External installer may prompt UAC.")).ToList();

            var preview = _previewEngine.CreatePreview(AppsConstants.WinGetCategory, previewItems);
            string title = IsRtl ? "موافقة تحديث WinGet" : "WinGet Update Consent";
            string badge = IsRtl ? "موافقة صريحة مطلوبة" : "Explicit Consent Required";
            string lines = string.Join("\n", validTargets.Select(t => $"• {t.PackageId}: {t.CurrentVersion} → {t.AvailableVersion}"));
            string uacNotice = IsRtl
                ? "\n\nملاحظة: Tempo لا يطلب صلاحية مسؤول، لكن المثبتات الخارجية عبر WinGet قد تعرض نافذة UAC."
                : "\n\nNote: Tempo requests zero UAC, but external WinGet installers may prompt UAC.";

            bool confirmed = await _previewHost.ConfirmPreviewAsync(title, badge, lines + uacNotice, preview, isWarning: true, ct);
            if (!confirmed)
                return;

            IsUpdatingWinGet = true;
            int updatedCount = 0;
            try
            {
                foreach (var target in validTargets)
                {
                    target.IsUpdating = true;
                    try
                    {
                        var (succeeded, message) = await _winGetAdapter.UpgradePackageAsync(target.PackageId, ct);
                        if (succeeded)
                        {
                            target.IsUpdated = true;
                            target.IsSelected = false;
                            updatedCount++;

                            var txId = Guid.NewGuid();
                            await _txAdapter.RecordAsync(new TransactionRecord(
                                TransactionId: txId,
                                BatchGroupId: txId,
                                TimestampUtc: DateTimeOffset.UtcNow,
                                Category: AppsConstants.WinGetCategory,
                                TargetId: target.PackageId,
                                ActionId: AppsConstants.WinGetActionId,
                                DisplayTitleKey: target.Name,
                                BeforeState: new StateValue.Text(target.CurrentVersion),
                                AfterState: new StateValue.Text(target.AvailableVersion),
                                IsReversible: false,
                                Status: TransactionRecordStatus.Applied), ct);
                        }
                        else
                        {
                            StatusMessage = message;
                        }
                    }
                    finally
                    {
                        target.IsUpdating = false;
                    }
                }

                if (updatedCount > 0)
                {
                    StatusMessage = IsRtl
                        ? $"تم تحديث {updatedCount} حزمة بنجاح."
                        : $"Updated {updatedCount} package(s) successfully.";
                }
            }
            finally
            {
                IsUpdatingWinGet = false;
            }
        }

        private void RestoreSleptProcessesSync()
        {
            List<(ProcessIdentity Identity, ProcessPriorityClass OriginalPriority)> entries;
            lock (_sleepLock)
            {
                entries = _sleptProcesses.Values.ToList();
                _sleptProcesses.Clear();
            }

            foreach (var entry in entries)
                _gamingAdapter.WakeProcess(entry.Identity, entry.OriginalPriority);

            foreach (var item in SleepApps)
                item.IsSleeping = false;

            NotifySleepCounts();
        }

        private void ApplyRunningFilter()
        {
            RunningApps.Clear();
            string q = _searchQuery.Trim();
            foreach (var item in _allRunningApps)
            {
                if (string.IsNullOrEmpty(q)
                    || item.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || item.MainProcessName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || item.Snapshot.AssociatedProcesses.Any(ap => ap.Contains(q, StringComparison.OrdinalIgnoreCase)))
                {
                    RunningApps.Add(item);
                }
            }
        }

        private void SyncSleepApps(IReadOnlyList<RunningAppSnapshot> snapshots)
        {
            var previouslySelected = new HashSet<string>(
                SleepApps.Where(s => s.IsSelectedForGaming).Select(s => s.AppKey),
                StringComparer.OrdinalIgnoreCase);

            var sleptPids = new HashSet<int>();
            lock (_sleepLock)
            {
                foreach (int pid in _sleptProcesses.Keys)
                    sleptPids.Add(pid);
            }

            SleepApps.Clear();
            foreach (var snap in snapshots)
            {
                if (AppsSafetyGuard.IsAppProtected(snap))
                    continue;

                var model = new SleepAppItemModel(snap)
                {
                    IsSelectedForGaming = previouslySelected.Contains(snap.AppKey),
                    IsSleeping = snap.Instances.Any(i => sleptPids.Contains(i.Pid))
                };
                SleepApps.Add(model);
            }

            OnPropertyChanged(nameof(EmptySleepVisibility));
        }

        private void UpdateSummaryText()
        {
            double totalRamMb = _allRunningApps.Sum(a => a.RamMb);
            string ramText = FormatRam(totalRamMb);
            SummaryText = IsRtl
                ? $"التطبيقات الشغالة: {_allRunningApps.Count} تطبيق • إجمالي الذاكرة: {ramText}"
                : $"Running Applications: {_allRunningApps.Count} apps • Total RAM: {ramText}";
        }

        private void UpdateWinGetDefaultStatus()
        {
            if (string.IsNullOrWhiteSpace(_winGetStatusText))
            {
                WinGetStatusText = IsRtl
                    ? "اضغط فحص التحديثات لقراءة حزم WinGet المتاحة."
                    : "Click Check Updates to scan available WinGet upgrades.";
            }
        }

        private void NotifySleepCounts()
        {
            OnPropertyChanged(nameof(ActiveSleepCount));
            OnPropertyChanged(nameof(GamingActiveNoteText));
        }

        private void NotifyWinGetCounts()
        {
            OnPropertyChanged(nameof(HasWinGetUpdates));
            OnPropertyChanged(nameof(EmptyWinGetVisibility));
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
