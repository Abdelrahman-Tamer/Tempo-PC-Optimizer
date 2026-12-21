using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Tempo.Services;

namespace Tempo.ViewModels
{
    public sealed record HardwareSpecsSnapshot(
        string DeviceModel,
        string CpuName,
        double CpuClockGhz,
        double CpuPercent,
        double? CpuTempC,
        string GpuName,
        double? GpuLoadPercent,
        double? GpuTempC,
        double VramUsedMb,
        double VramTotalMb,
        string RamSpecs,
        string NetDownDisplay,
        string NetUpDisplay,
        long PingMs,
        string Uptime,
        string PowerSummary);

    public sealed record StorageDriveSnapshot(
        string DriveLetter,
        string VolumeLabel,
        double TotalGb,
        double FreeGb,
        double UsedPercent,
        string MediaType,
        string HealthLabel);

    public interface IHardwareSpecsProvider
    {
        HardwareSpecsSnapshot GetSpecsSnapshot();
    }

    public interface IStorageHealthProvider
    {
        Task<IReadOnlyList<StorageDriveSnapshot>> GetDrivesAsync(CancellationToken ct = default);
    }

    public interface IWindowsToolLauncher
    {
        bool TryLaunch(string toolKey, out string displayName, out string error);
    }

    public sealed class HardwareMonitorStorageHealthProvider : IStorageHealthProvider
    {
        private readonly HardwareMonitorService _hardwareMonitor;

        public HardwareMonitorStorageHealthProvider(HardwareMonitorService hardwareMonitor)
            => _hardwareMonitor = hardwareMonitor ?? throw new ArgumentNullException(nameof(hardwareMonitor));

        public async Task<IReadOnlyList<StorageDriveSnapshot>> GetDrivesAsync(CancellationToken ct = default)
        {
            var drives = await Task.Run(() => _hardwareMonitor.GetStorageMetricsWithDriveType(), ct);
            return drives.Select(d => new StorageDriveSnapshot(
                DriveLetter: d.DriveLetter,
                VolumeLabel: d.VolumeLabel,
                TotalGb: d.TotalGb,
                FreeGb: d.FreeGb,
                UsedPercent: d.UsedPercent,
                MediaType: d.MediaType,
                HealthLabel: LocalizationManager.GetString(
                    "HardwareStorageReadOnlyBadge",
                    LocalizationManager.CurrentLanguage == "ar" ? "قراءة فقط" : "Read-Only"))).ToList();
        }
    }

    /// <summary>
    /// Strict allowlist launcher for built-in Windows System32 diagnostic tools.
    /// Zero shell elevation (runas), zero defrag/TRIM, zero arbitrary commands.
    /// </summary>
    public sealed class System32WindowsToolLauncher : IWindowsToolLauncher
    {
        private static readonly IReadOnlyDictionary<string, string> AllowlistedFiles =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["taskmgr"] = "taskmgr.exe",
                ["diskmgmt"] = "diskmgmt.msc",
                ["resmon"] = "resmon.exe",
                ["eventvwr"] = "eventvwr.msc",
                ["services"] = "services.msc",
                ["devmgmt"] = "devmgmt.msc",
                ["ncpa"] = "ncpa.cpl"
            };

        public static bool IsAllowlisted(string? toolKey)
            => !string.IsNullOrWhiteSpace(toolKey) && AllowlistedFiles.ContainsKey(toolKey.Trim());

        public static string GetDisplayName(string? toolKey)
        {
            bool isAr = LocalizationManager.CurrentLanguage == "ar";
            return (toolKey ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "taskmgr" => LocalizationManager.GetString("ToolTaskMgr", isAr ? "مدير المهام" : "Task Manager"),
                "diskmgmt" => LocalizationManager.GetString("ToolDiskMgmt", isAr ? "إدارة الأقراص" : "Disk Management"),
                "resmon" => LocalizationManager.GetString("ToolResMon", isAr ? "مراقب الموارد" : "Resource Monitor"),
                "eventvwr" => LocalizationManager.GetString("ToolEventVwr", isAr ? "عارض الأحداث" : "Event Viewer"),
                "services" => LocalizationManager.GetString("ToolServices", isAr ? "خدمات ويندوز" : "Services"),
                "devmgmt" => isAr ? "إدارة الأجهزة" : "Device Manager",
                "ncpa" => isAr ? "محولات الشبكة" : "Network Connections",
                _ => isAr ? "الأداة" : "Tool"
            };
        }

        public bool TryLaunch(string toolKey, out string displayName, out string error)
        {
            error = string.Empty;
            string key = (toolKey ?? string.Empty).Trim();
            if (!AllowlistedFiles.TryGetValue(key, out string? fileName))
            {
                displayName = string.Empty;
                error = LocalizationManager.CurrentLanguage == "ar"
                    ? "الأداة غير مسموح بها."
                    : "Tool is not allowlisted.";
                return false;
            }

            displayName = GetDisplayName(key);
            string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            string fullPath = Path.Combine(sysDir, fileName);
            string target = File.Exists(fullPath) ? fullPath : fileName;

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = target,
                    UseShellExecute = true
                });
                return true;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
            {
                error = ex.Message;
                return false;
            }
        }
    }

    public sealed class HardwareTopRamItem
    {
        public string ProcessName { get; }
        public string DisplayName { get; }
        public double RamMb { get; }
        public ImageSource? IconSource { get; }

        public string RamFormatted => LocalizationManager.FormatMb(RamMb);
        public Visibility HasIconVisibility => IconSource != null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility FallbackIconVisibility => IconSource == null ? Visibility.Visible : Visibility.Collapsed;
        public string Monogram => !string.IsNullOrWhiteSpace(DisplayName)
            ? DisplayName.Substring(0, 1).ToUpperInvariant()
            : (!string.IsNullOrWhiteSpace(ProcessName) ? ProcessName.Substring(0, 1).ToUpperInvariant() : "A");

        public HardwareTopRamItem(string processName, string displayName, double ramMb, ImageSource? iconSource)
        {
            ProcessName = processName;
            DisplayName = displayName;
            RamMb = ramMb;
            IconSource = iconSource;
        }
    }

    /// <summary>
    /// Strictly read-only storage drive row. Zero SSD TRIM, zero defrag, zero elevated mutations.
    /// </summary>
    public sealed class StorageDriveItemModel
    {
        public string DriveLetter { get; }
        public string VolumeLabel { get; }
        public double TotalGb { get; }
        public double FreeGb { get; }
        public double UsedPercent { get; }
        public string MediaType { get; }
        public string HealthLabel { get; }
        public bool IsReadOnly => true;

        public string SpaceSummary => LocalizationManager.FormatStorageSummary(FreeGb, TotalGb, UsedPercent);

        public Brush BadgeBg => MediaType switch
        {
            "SSD" or "NVMe" => Application.Current?.TryFindResource("PrimarySoftBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(40, 37, 99, 235)),
            "HDD" => Application.Current?.TryFindResource("GreenSoftBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(40, 16, 185, 129)),
            _ => Application.Current?.TryFindResource("InsetBackgroundBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(40, 140, 150, 165))
        };

        public Brush BadgeBorder => MediaType switch
        {
            "SSD" or "NVMe" => Application.Current?.TryFindResource("PrimaryBorderBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(80, 37, 99, 235)),
            "HDD" => Application.Current?.TryFindResource("GreenBorderBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(80, 16, 185, 129)),
            _ => Application.Current?.TryFindResource("BorderDefaultBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(80, 140, 150, 165))
        };

        public Brush BadgeFg => MediaType switch
        {
            "SSD" or "NVMe" => Application.Current?.TryFindResource("PrimaryTextBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(96, 165, 250)),
            "HDD" => Application.Current?.TryFindResource("GreenBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(16, 185, 129)),
            _ => Application.Current?.TryFindResource("TextSecondaryBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(148, 163, 184))
        };

        public Brush ProgressBrush => UsedPercent switch
        {
            > 85 => Application.Current?.TryFindResource("RedBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(239, 68, 68)),
            > 70 => Application.Current?.TryFindResource("AmberBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(245, 158, 11)),
            _ => Application.Current?.TryFindResource("GreenBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(16, 185, 129))
        };

        public StorageDriveItemModel(StorageDriveSnapshot snapshot)
        {
            DriveLetter = snapshot.DriveLetter;
            VolumeLabel = snapshot.VolumeLabel;
            TotalGb = snapshot.TotalGb;
            FreeGb = snapshot.FreeGb;
            UsedPercent = snapshot.UsedPercent;
            MediaType = string.IsNullOrWhiteSpace(snapshot.MediaType) ? "Unknown" : snapshot.MediaType;
            HealthLabel = snapshot.HealthLabel;
        }
    }

    public sealed class HardwareViewModel : INotifyPropertyChanged
    {
        private readonly IHardwareSpecsProvider _specsProvider;
        private readonly IStorageHealthProvider _storageProvider;
        private readonly IBenchmarkService _benchmarkService;
        private readonly IWindowsToolLauncher _toolLauncher;
        private readonly Action? _navigateToApps;
        private readonly Action<string, bool>? _toastCallback;

        private CancellationTokenSource? _benchmarkCts;

        private string _deviceModel = "Windows PC";
        private string _cpuInfo = "CPU";
        private string _gpuInfo = "GPU";
        private string _vramInfo = "VRAM";
        private bool _showVram;
        private string _ramSpecs = "RAM";
        private string _netDownText = "↓ 0.0 KB/s";
        private string _netUpText = "↑ 0.0 KB/s";
        private string _pingInfo = "";
        private string _uptimeInfo = "—";
        private string _powerInfo = "—";

        private bool _isBenchmarkRunning;
        private BenchmarkResult? _lastBenchmarkResult;
        private string _cpuBenchDisplay = "— MB/s";
        private string _cpuElapsedDisplay = "— ms";
        private string _ramBenchDisplay = "— GB/s";
        private string _ramElapsedDisplay = "— ms";
        private string _diskWriteDisplay = "— MB/s";
        private string _diskReadDisplay = "— MB/s";
        private string _diskElapsedDisplay = "— ms";
        private string _benchmarkStatusText = "";

        public event PropertyChangedEventHandler? PropertyChanged;

        public ObservableCollection<HardwareTopRamItem> TopRamProcesses { get; } = new();
        public ObservableCollection<StorageDriveItemModel> StorageDrives { get; } = new();

        public string DeviceModel { get => _deviceModel; private set => SetField(ref _deviceModel, value); }
        public string CpuInfo { get => _cpuInfo; private set => SetField(ref _cpuInfo, value); }
        public string GpuInfo { get => _gpuInfo; private set => SetField(ref _gpuInfo, value); }
        public string VramInfo { get => _vramInfo; private set => SetField(ref _vramInfo, value); }
        public bool ShowVram { get => _showVram; private set => SetField(ref _showVram, value); }
        public string RamSpecs { get => _ramSpecs; private set => SetField(ref _ramSpecs, value); }
        public string NetDownText { get => _netDownText; private set => SetField(ref _netDownText, value); }
        public string NetUpText { get => _netUpText; private set => SetField(ref _netUpText, value); }
        public string PingInfo { get => _pingInfo; private set => SetField(ref _pingInfo, value); }
        public string UptimeInfo { get => _uptimeInfo; private set => SetField(ref _uptimeInfo, value); }
        public string PowerInfo { get => _powerInfo; private set => SetField(ref _powerInfo, value); }

        public bool IsBenchmarkRunning
        {
            get => _isBenchmarkRunning;
            private set
            {
                if (SetField(ref _isBenchmarkRunning, value))
                {
                    OnPropertyChanged(nameof(BenchmarkActionLabel));
                }
            }
        }

        public BenchmarkResult? LastBenchmarkResult
        {
            get => _lastBenchmarkResult;
            private set
            {
                if (SetField(ref _lastBenchmarkResult, value))
                {
                    OnPropertyChanged(nameof(HasBenchmarkResult));
                }
            }
        }

        public bool HasBenchmarkResult => _lastBenchmarkResult != null;
        public string CpuBenchDisplay { get => _cpuBenchDisplay; private set => SetField(ref _cpuBenchDisplay, value); }
        public string CpuElapsedDisplay { get => _cpuElapsedDisplay; private set => SetField(ref _cpuElapsedDisplay, value); }
        public string RamBenchDisplay { get => _ramBenchDisplay; private set => SetField(ref _ramBenchDisplay, value); }
        public string RamElapsedDisplay { get => _ramElapsedDisplay; private set => SetField(ref _ramElapsedDisplay, value); }
        public string DiskWriteDisplay { get => _diskWriteDisplay; private set => SetField(ref _diskWriteDisplay, value); }
        public string DiskReadDisplay { get => _diskReadDisplay; private set => SetField(ref _diskReadDisplay, value); }
        public string DiskElapsedDisplay { get => _diskElapsedDisplay; private set => SetField(ref _diskElapsedDisplay, value); }
        public string BenchmarkStatusText { get => _benchmarkStatusText; private set => SetField(ref _benchmarkStatusText, value); }

        public string BenchmarkActionLabel => IsBenchmarkRunning
            ? LocalizationManager.GetString("HardwareBenchCancelBtn", LocalizationManager.CurrentLanguage == "ar" ? "إلغاء" : "Cancel")
            : LocalizationManager.GetString("HardwareBenchRunBtn", LocalizationManager.CurrentLanguage == "ar" ? "تشغيل" : "Run");

        public HardwareViewModel(
            IHardwareSpecsProvider specsProvider,
            IStorageHealthProvider storageProvider,
            IBenchmarkService benchmarkService,
            IWindowsToolLauncher toolLauncher,
            Action? navigateToApps = null,
            Action<string, bool>? toastCallback = null)
        {
            _specsProvider = specsProvider ?? throw new ArgumentNullException(nameof(specsProvider));
            _storageProvider = storageProvider ?? throw new ArgumentNullException(nameof(storageProvider));
            _benchmarkService = benchmarkService ?? throw new ArgumentNullException(nameof(benchmarkService));
            _toolLauncher = toolLauncher ?? throw new ArgumentNullException(nameof(toolLauncher));
            _navigateToApps = navigateToApps;
            _toastCallback = toastCallback;
        }

        public void RefreshSpecs()
        {
            var snap = _specsProvider.GetSpecsSnapshot();
            ApplySpecs(snap);
        }

        public void ApplySpecs(HardwareSpecsSnapshot snap)
        {
            if (snap == null) return;

            if (!string.IsNullOrWhiteSpace(snap.DeviceModel))
                DeviceModel = snap.DeviceModel;

            string cpuTempStr = snap.CpuTempC.HasValue ? $"{snap.CpuTempC.Value:F0}°C • " : "";
            CpuInfo = $"{snap.CpuName} ({cpuTempStr}{snap.CpuClockGhz:F2} GHz • {snap.CpuPercent:F0}%)";

            string gpuLoadStr = snap.GpuLoadPercent.HasValue && snap.GpuLoadPercent.Value >= 0
                ? $" • {snap.GpuLoadPercent.Value:F0}% Load"
                : "";
            string gpuTempStr = snap.GpuTempC.HasValue
                ? $" ({snap.GpuTempC.Value:F0}°C{gpuLoadStr})"
                : (gpuLoadStr.Length > 0 ? $" ({gpuLoadStr.TrimStart(' ', '•')})" : "");
            GpuInfo = $"{snap.GpuName}{gpuTempStr}";

            if (snap.VramTotalMb > 0)
            {
                double usedGb = snap.VramUsedMb / 1024.0;
                double totalGb = snap.VramTotalMb / 1024.0;
                double pct = totalGb > 0 ? (usedGb / totalGb) * 100.0 : 0;
                VramInfo = $"{usedGb:F1} GB / {totalGb:F1} GB ({pct:F0}%)";
                ShowVram = true;
            }
            else
            {
                ShowVram = false;
            }

            if (!string.IsNullOrWhiteSpace(snap.RamSpecs))
                RamSpecs = snap.RamSpecs;

            NetDownText = $"↓ {snap.NetDownDisplay}";
            NetUpText = $"↑ {snap.NetUpDisplay}";
            PingInfo = snap.PingMs >= 0 ? $"• {snap.PingMs} ms" : "";
            UptimeInfo = string.IsNullOrWhiteSpace(snap.Uptime) ? "—" : snap.Uptime;
            PowerInfo = string.IsNullOrWhiteSpace(snap.PowerSummary) ? "—" : snap.PowerSummary;
        }

        public void UpdateTopRamProcesses(IEnumerable<HardwareTopRamItem> items)
        {
            TopRamProcesses.Clear();
            if (items == null) return;
            foreach (var item in items)
            {
                TopRamProcesses.Add(item);
            }
        }

        public async Task LoadStorageDrivesAsync(CancellationToken ct = default)
        {
            var drives = await _storageProvider.GetDrivesAsync(ct);
            StorageDrives.Clear();
            foreach (var d in drives)
            {
                StorageDrives.Add(new StorageDriveItemModel(d));
            }
        }

        public void NavigateToApps() => _navigateToApps?.Invoke();

        public async Task RunBenchmarkAsync()
        {
            if (IsBenchmarkRunning)
                return;

            _benchmarkCts?.Dispose();
            _benchmarkCts = new CancellationTokenSource();
            var ct = _benchmarkCts.Token;

            IsBenchmarkRunning = true;
            bool isAr = LocalizationManager.CurrentLanguage == "ar";
            BenchmarkStatusText = LocalizationManager.GetString(
                "HardwareBenchRunningText",
                isAr ? "جارٍ تشغيل الاختبار (CPU / RAM / Disk 32 MB)..." : "Running benchmark (CPU / RAM / Disk 32 MB)...");

            var progress = new Progress<BenchmarkProgress>(p =>
            {
                bool ar = LocalizationManager.CurrentLanguage == "ar";
                BenchmarkStatusText = p.Stage switch
                {
                    "cpu" => ar ? "1/3 • اختبار CPU SHA-256..." : "1/3 • CPU SHA-256...",
                    "ram" => ar ? "2/3 • اختبار نسخ RAM..." : "2/3 • RAM Copy...",
                    "disk" => ar ? "3/3 • اختبار القرص 32 MB..." : "3/3 • Disk 32 MB Seq R/W...",
                    _ => BenchmarkStatusText
                };
            });

            try
            {
                var result = await _benchmarkService.RunAllAsync(progress, ct);
                LastBenchmarkResult = result;
                FormatBenchmarkResult(result);
                BenchmarkStatusText = LocalizationManager.GetString(
                    "HardwareBenchCompleteText",
                    isAr ? "اكتمل الاختبار — تم حذف الملف المؤقت." : "Benchmark complete — temp file deleted.");
            }
            catch (OperationCanceledException)
            {
                BenchmarkStatusText = LocalizationManager.GetString(
                    "HardwareBenchCancelledText",
                    isAr ? "تم إلغاء الاختبار — تم حذف الملف المؤقت." : "Benchmark cancelled — temp file deleted.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                BenchmarkStatusText = (isAr ? "فشل الاختبار: " : "Benchmark failed: ") + ex.Message;
                _toastCallback?.Invoke(BenchmarkStatusText, true);
            }
            finally
            {
                IsBenchmarkRunning = false;
                _benchmarkCts?.Dispose();
                _benchmarkCts = null;
            }
        }

        public void CancelBenchmark()
        {
            try
            {
                _benchmarkCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public string? BuildBenchmarkExportJson()
            => LastBenchmarkResult == null ? null : _benchmarkService.ExportJson(LastBenchmarkResult);

        public async Task<bool> ExportBenchmarkToFileAsync(string filePath, CancellationToken ct = default)
        {
            bool isAr = LocalizationManager.CurrentLanguage == "ar";
            if (LastBenchmarkResult == null)
            {
                string msg = LocalizationManager.GetString(
                    "HardwareBenchNoResultText",
                    isAr ? "شغّل الاختبار أولاً قبل التصدير." : "Run the benchmark first before exporting.");
                BenchmarkStatusText = msg;
                _toastCallback?.Invoke(msg, true);
                return false;
            }

            try
            {
                await _benchmarkService.SaveJsonAsync(LastBenchmarkResult, filePath, ct);
                string okMsg = LocalizationManager.GetString(
                    "HardwareBenchExportedText",
                    isAr ? "تم تصدير JSON بدون بيانات شخصية." : "Exported PII-free JSON report.");
                BenchmarkStatusText = okMsg;
                _toastCallback?.Invoke(okMsg, false);
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                string errPrefix = LocalizationManager.GetString(
                    "HardwareBenchExportFailedText",
                    isAr ? "تعذر التصدير:" : "Export failed:");
                string msg = $"{errPrefix} {ex.Message}";
                BenchmarkStatusText = msg;
                _toastCallback?.Invoke(msg, true);
                return false;
            }
        }

        public bool LaunchWindowsTool(string toolKey)
        {
            bool ok = _toolLauncher.TryLaunch(toolKey, out string displayName, out string error);
            bool isAr = LocalizationManager.CurrentLanguage == "ar";

            if (ok)
            {
                string fmt = LocalizationManager.GetString(
                    "HardwareToolOpenedFmt",
                    isAr ? "تم فتح {0}" : "{0} opened");
                _toastCallback?.Invoke(string.Format(CultureInfo.InvariantCulture, fmt, displayName), false);
            }
            else
            {
                string fmt = LocalizationManager.GetString(
                    "HardwareToolOpenFailedFmt",
                    isAr ? "تعذر فتح الأداة: {0}" : "Could not open tool: {0}");
                _toastCallback?.Invoke(string.Format(CultureInfo.InvariantCulture, fmt, error), true);
            }

            return ok;
        }

        public void RefreshLocalizedLabels()
        {
            OnPropertyChanged(nameof(BenchmarkActionLabel));
            if (LastBenchmarkResult != null)
            {
                FormatBenchmarkResult(LastBenchmarkResult);
            }
        }

        private void FormatBenchmarkResult(BenchmarkResult r)
        {
            CpuBenchDisplay = string.Format(CultureInfo.InvariantCulture, "{0:N1} MB/s", r.CpuSha256MbPerSec);
            CpuElapsedDisplay = string.Format(CultureInfo.InvariantCulture, "{0:F1} ms", r.CpuElapsedMs);
            RamBenchDisplay = string.Format(CultureInfo.InvariantCulture, "{0:F2} GB/s", r.RamCopyGbPerSec);
            RamElapsedDisplay = string.Format(CultureInfo.InvariantCulture, "{0:F1} ms", r.RamElapsedMs);
            DiskWriteDisplay = string.Format(CultureInfo.InvariantCulture, "{0:N1} MB/s", r.DiskSeqWriteMbPerSec);
            DiskReadDisplay = string.Format(CultureInfo.InvariantCulture, "{0:N1} MB/s", r.DiskSeqReadMbPerSec);
            DiskElapsedDisplay = string.Format(CultureInfo.InvariantCulture, "{0:F1} / {1:F1} ms", r.DiskWriteElapsedMs, r.DiskReadElapsedMs);
        }

        private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
                return false;
            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
