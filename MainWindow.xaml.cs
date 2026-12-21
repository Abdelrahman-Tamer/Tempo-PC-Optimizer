using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Security;
using System.ComponentModel;
using System.Text.RegularExpressions;
using Tempo.Controls;
using Tempo.Services;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;
using Tempo.Services.Safety;
using Tempo.Models;
using Tempo.ViewModels;
using Microsoft.Win32;

// Disambiguate System.Windows.Forms types
using TrayNotifyIcon = System.Windows.Forms.NotifyIcon;
using TrayContextMenuStrip = System.Windows.Forms.ContextMenuStrip;
using TrayToolStripSeparator = System.Windows.Forms.ToolStripSeparator;
using TrayMouseButtons = System.Windows.Forms.MouseButtons;

namespace Tempo
{
    public enum DockPosition
    {
        TopToolbar,
        Side
    }

    public enum AppViewMode
    {
        Dashboard,
        Toolbar
    }

    public class StorageDriveViewModel
    {
        public string DriveLetter { get; set; } = "";
        public string VolumeLabel { get; set; } = "";
        public double TotalGb { get; set; }
        public double FreeGb { get; set; }
        public double UsedPercent { get; set; }
        public string MediaType { get; set; } = "Unknown";
        public string HealthLabel => LocalizationManager.GetString(
            "HardwareStorageReadOnlyBadge",
            LocalizationManager.CurrentLanguage == "ar" ? "قراءة فقط" : "Read-Only");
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
    }

    public class ProcessViewModel
    {
        public string ProcessName { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public double RamMb { get; set; }
        public string RamFormatted => LocalizationManager.FormatMb(RamMb);
        public ImageSource? IconSource { get; set; }
        public Visibility HasIconVisibility => IconSource != null ? Visibility.Visible : Visibility.Collapsed;
        public Visibility FallbackIconVisibility => IconSource == null ? Visibility.Visible : Visibility.Collapsed;
        public string Monogram => !string.IsNullOrEmpty(DisplayName)
            ? DisplayName.Substring(0, 1).ToUpperInvariant()
            : (!string.IsNullOrEmpty(ProcessName) ? ProcessName.Substring(0, 1).ToUpperInvariant() : "A");
    }

    public class AppSettings
    {
        public bool IsToolbarEnabled { get; set; } = true;
        public DockPosition ToolbarDock { get; set; } = DockPosition.TopToolbar;
        public string SelectedLanguage { get; set; } = "en"; // Default is English!
        public string SelectedTheme { get; set; } = "dark";
    }

    public partial class MainWindow : Window
    {
        private static readonly object _errorLogLock = new();
        private const long MaxLogSizeBytes = 5 * 1024 * 1024; // 5 MB rotation threshold
        private static void LogError(string context, Exception ex)
        {
            try
            {
                lock (_errorLogLock)
                {
                    string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Tempo");
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    string logFile = Path.Combine(dir, "error.log");

                    var fi = new FileInfo(logFile);
                    if (fi.Exists && fi.Length > MaxLogSizeBytes)
                    {
                        string oldLog = logFile + ".old";
                        File.Move(logFile, oldLog, overwrite: true);
                    }

                    string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [ERROR] [{context}] ({ex.GetType().Name}): {ex.Message}";
                    File.AppendAllText(logFile, line + Environment.NewLine);
                }
            }
            catch (Exception logEx) when (logEx is IOException or UnauthorizedAccessException or SecurityException) { }
        }

        public readonly HardwareMonitorService _hardwareMonitor;
        public readonly CleanupService _cleanupService;
        private readonly DispatcherTimer _telemetryTimer;
        private readonly DispatcherTimer _autoHideTimer;
        private readonly DispatcherTimer _processesRefreshTimer;
        private readonly UpdateService _updateService = new UpdateService();
        private UpdateInfo? _availableUpdate;
        private TrayNotifyIcon? _trayIcon;

        public MainShellViewModel ShellViewModel { get; } = new();
        public HomeViewModel HomeViewModel { get; private set; } = null!;
        public CleanViewModel CleanViewModel { get; private set; } = null!;
        public TuneViewModel TuneViewModel { get; private set; } = null!;
        public DebloatAndHistoryViewModel DebloatHistoryViewModel { get; private set; } = null!;
        public AppsViewModel AppsViewModel { get; private set; } = null!;
        public HardwareViewModel HardwareViewModel { get; private set; } = null!;
        public SettingsAndFeedbackViewModel SettingsFeedbackViewModel { get; private set; } = null!;
        private HardwareSpecsSnapshot? _latestHardwareSpecs;
        private readonly PreviewContractEngine _previewContractEngine = new();
        private readonly OptimizationTransactionEngine _transactionEngine = new();
        private BatchElevationClient _batchElevationClient = null!;
        private SystemRestorePointGuard _restorePointGuard = null!;
        private long _homeTempBytes;
        private int _homeTempItems;
        private int _homeStartupEnabledCount;
        private long _homeRecycleBytes;
        private long _homeRecycleItems;
        public AppViewMode _currentView { get; private set; } = AppViewMode.Dashboard;
        public bool _isToolbarEnabled { get; set; } = true;
        public DockPosition _toolbarDock { get; set; } = DockPosition.TopToolbar;
        public string _selectedLanguage { get; set; } = "en";
        public string _selectedTheme { get; set; } = "dark";
        public bool IsShowcaseMode { get; set; } = false;
        private bool _isPeeked = false;
        // Single-flight telemetry gate: flag resets in finally, so an
        // exception in collection or UI update cannot freeze counters.
        private readonly SingleFlightGate _telemetryGate = new();
        private CancellationTokenSource? _trayOptimizeCts;
        private TaskCompletionSource<bool>? _previewModalTcs;
        // Set on Closed: in-flight telemetry/tray work must no-op
        // instead of touching a closed window (PR #4 follow-up).
        private volatile bool _isClosed;
        private bool _isPinned = false;
        private int _telemetryTickCount = 0;

        private const double DashboardWidth = 520.0;
        private const double DashboardHeight = 826.0;
        private const double DashboardMinWidth = 480.0;
        private const double DashboardMinHeight = 640.0;
        // Floating Companion Bar Dimensions (Clean Minimalist Pill with KPI Gauges)
        private const double BarWidthH = 375.0;
        private const double BarHeightH = 38.0;
        private const double BarWidthV = 38.0;
        private const double BarHeightV = 295.0;

        public MainWindow()
        {
            InitializeComponent();
            DataContext = ShellViewModel;

            LoadAppIconAndLogos();

            _hardwareMonitor = new HardwareMonitorService();
            _cleanupService = new CleanupService();
            _batchElevationClient = new BatchElevationClient(exePathOverride: App.GetOwnExePath());
            _restorePointGuard = new SystemRestorePointGuard(App.GetOwnExePath());
            foreach (var handler in StartupTransactionRollbackHandler.CreateAll(
                         () => ShellViewModel.IsPortableMode,
                         _batchElevationClient))
            {
                _transactionEngine.RegisterHandler(handler);
            }
            foreach (var handler in TuneTransactionRollbackHandler.CreateAll(
                         () => ShellViewModel.IsPortableMode,
                         _batchElevationClient))
            {
                _transactionEngine.RegisterHandler(handler);
            }

            HomeViewModel = new HomeViewModel(
                _previewContractEngine,
                new WindowHomeCleanupAdapter(this),
                new OptimizationEngineHomeAdapter(_transactionEngine),
                new WindowHomePreviewHost(this),
                navigateToStartup: () =>
                {
                    SelectTab("Clean");
                    SelectCleanSubTab("Boot");
                },
                navigateToHistory: () =>
                {
                    SelectTab("Tune");
                    SelectTuneSubTab("History");
                },
                isPortableProvider: () => ShellViewModel.IsPortableMode,
                toastCallback: (msg, warn) => ShowToast(msg, warn));

            CleanViewModel = new CleanViewModel(
                _previewContractEngine,
                new WindowCleanOperationsAdapter(this),
                new WindowRestorePointAdapter(this),
                new WindowBootStartupAdapter(this),
                new OptimizationEngineCleanAdapter(_transactionEngine),
                new WindowCleanPreviewHost(this),
                isPortableProvider: () => ShellViewModel.IsPortableMode,
                toastCallback: (msg, warn) => ShowToast(msg, warn));

            TuneViewModel = new TuneViewModel(
                _previewContractEngine,
                new WindowTunePrivacyAdapter(this),
                new WindowTuneServicesAdapter(this),
                new WindowTuneProfilesAdapter(this),
                new OptimizationEngineTuneAdapter(_transactionEngine),
                new WindowTunePreviewHost(this),
                isPortableProvider: () => ShellViewModel.IsPortableMode,
                toastCallback: (msg, warn) => ShowToast(msg, warn));

            if (ListPrivacyTweaks != null) ListPrivacyTweaks.ItemsSource = TuneViewModel.PrivacyTweaks;
            if (ListSafeServices != null) ListSafeServices.ItemsSource = TuneViewModel.SafeServices;
            if (ListPowerPlans != null) ListPowerPlans.ItemsSource = TuneViewModel.PowerPlans;

            DebloatHistoryViewModel = new DebloatAndHistoryViewModel(
                new WindowsAppxDebloatAdapter(),
                _previewContractEngine,
                new OptimizationEngineHistoryAdapter(_transactionEngine),
                new WindowTunePreviewHost(this),
                isPortableProvider: () => ShellViewModel.IsPortableMode,
                toastCallback: (msg, warn) => ShowToast(msg, warn),
                onHistoryCountChanged: count =>
                {
                    if (_isClosed) return;
                    Dispatcher.InvokeAsync(() =>
                    {
                        if (_isClosed) return;
                        HomeViewModel.UpdateHistoryCount(count);
                        if (TxtRecHistoryCount != null) TxtRecHistoryCount.Text = HomeViewModel.HistoryCountText;
                    });
                });

            if (ListDebloatApps != null) ListDebloatApps.ItemsSource = DebloatHistoryViewModel.DebloatItems;
            if (ListRestoreHistory != null) ListRestoreHistory.ItemsSource = DebloatHistoryViewModel.HistoryItems;

            AppsViewModel = new AppsViewModel(
                new HardwareRunningAppsAdapter(_hardwareMonitor),
                new SystemGamingSleepAdapter(),
                new WinGetCliAdapter(),
                new OptimizationAppsTransactionAdapter(_transactionEngine),
                new WindowAppsPreviewHost(this),
                _previewContractEngine);
            if (ListAllProcesses != null) ListAllProcesses.ItemsSource = AppsViewModel.RunningApps;
            if (ListSleepApps != null) ListSleepApps.ItemsSource = AppsViewModel.SleepApps;
            if (ListWinGetUpdates != null) ListWinGetUpdates.ItemsSource = AppsViewModel.WinGetUpdates;
            SyncAppsUiFromViewModel();

            HardwareViewModel = new HardwareViewModel(
                new WindowHardwareSpecsProvider(this),
                new HardwareMonitorStorageHealthProvider(_hardwareMonitor),
                new BenchmarkService(),
                new System32WindowsToolLauncher(),
                navigateToApps: () => SelectTab("Apps"),
                toastCallback: (msg, warn) => ShowToast(msg, warn));
            if (ListTopProcesses != null) ListTopProcesses.ItemsSource = HardwareViewModel.TopRamProcesses;
            if (ListStorageDrives != null) ListStorageDrives.ItemsSource = HardwareViewModel.StorageDrives;
            SyncHardwareUiFromViewModel();

            SettingsFeedbackViewModel = new SettingsAndFeedbackViewModel(
                new WindowSettingsStore(this),
                new WpfDiagnosticsClipboardAdapter(),
                new HttpFeedbackSubmitter(),
                onThemeChanged: theme =>
                {
                    _selectedTheme = theme;
                    ThemeManager.SetTheme(theme);
                    ShellViewModel.SyncTheme(theme);
                },
                onLanguageChanged: lang =>
                {
                    _selectedLanguage = lang;
                    LocalizationManager.SetLanguage(lang);
                });

            this.Closed += Window_Closed;

            SettingsFeedbackViewModel.LoadSettings();
            ThemeManager.Initialize(_selectedTheme);
            ThemeManager.ThemeChanged += OnThemeChanged;
            LocalizationManager.Initialize(_selectedLanguage);
            LocalizationManager.LanguageChanged += OnLanguageChanged;
            ShellViewModel.SyncTheme(ThemeManager.CurrentTheme);
            ShellViewModel.SyncLanguage(LocalizationManager.CurrentLanguage);
            ShellViewModel.RefreshRuntimeMode();
            UpdateRuntimeModeUi();
            InitSystemTray();

            // 1. Hardware Telemetry Polling (1.5s interval, fully paused when minimized)
            _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            _telemetryTimer.Tick += (s, e) => {
                if (this.WindowState != WindowState.Minimized && this.Visibility == Visibility.Visible)
                {
                    FetchTelemetryAsync();
                }
            };
            _telemetryTimer.Start();

            // Smart Apps Periodic Refresh Timer (4s interval, only active when Apps tab is open and user not searching)
            _processesRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            _processesRefreshTimer.Tick += (s, e) => {
                if (this.WindowState != WindowState.Minimized &&
                    this.Visibility == Visibility.Visible &&
                    PanelProcesses.Visibility == Visibility.Visible &&
                    SubPaneAppsRunning.Visibility == Visibility.Visible &&
                    string.IsNullOrWhiteSpace(AppsViewModel?.SearchQuery) &&
                    !_isLoadingProcesses)
                {
                    LoadRunningProcessesFast();
                }
            };

            // Pause polling completely during minimize (0% idle CPU)
            this.StateChanged += (s, e) =>
            {
                if (this.WindowState == WindowState.Minimized)
                {
                    _telemetryTimer.Stop();
                    _processesRefreshTimer.Stop();
                }
                else if (this.WindowState == WindowState.Normal)
                {
                    _telemetryTimer.Start();
                    if (PanelProcesses.Visibility == Visibility.Visible)
                    {
                        _processesRefreshTimer.Start();
                    }
                    FetchTelemetryAsync();
                }
            };

            // 2. Auto-Hide Timer for Companion Toolbar (2.5s idle)
            _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
            _autoHideTimer.Tick += AutoHideTimer_Tick;

            // 3. Window Dragging with Button-Click Isolation
            DashboardHeader.PreviewMouseLeftButtonDown += (s, e) =>
            {
                if (e.OriginalSource is DependencyObject dep)
                {
                    DependencyObject? current = dep;
                    while (current != null && current != DashboardHeader)
                    {
                        if (current is Button) return; // Allow button click
                        current = VisualTreeHelper.GetParent(current);
                    }
                }

                if (e.ClickCount == 2)
                {
                    PositionAtBottomRight();
                    SaveWindowPosition();
                }
                else if (e.ChangedButton == MouseButton.Left)
                {
                    try { this.DragMove(); } catch (InvalidOperationException) { }
                    SaveWindowPosition();
                }
            };

            CompanionBarHorizontal.PreviewMouseLeftButtonDown += CompanionBar_PreviewMouseLeftButtonDown;
            CompanionBarHorizontal.MouseEnter += CompanionBar_MouseEnter;
            CompanionBarHorizontal.MouseLeave += CompanionBar_MouseLeave;

            CompanionBarVertical.PreviewMouseLeftButtonDown += CompanionBar_PreviewMouseLeftButtonDown;
            CompanionBarVertical.MouseEnter += CompanionBar_MouseEnter;
            CompanionBarVertical.MouseLeave += CompanionBar_MouseLeave;

            // 4. Default: Open in Bottom-Right corner
            ShowDashboardView();

            // 5. Initial fast data load (All asynchronous)
            FetchTelemetryAsync();
            LoadStorageDrivesFast();
            LoadRecycleBinInfo();
            LoadStartupApps();
            _ = RefreshHomeHistoryCountAsync();

            // 6. Check for updates in background (Cached every 6-12 hours)
            _ = CheckForUpdatesBackgroundAsync(force: false);

            // 7. Apply Language & Layout Alignment (English Default or Saved Language)
            ApplyLanguageUi(_selectedLanguage);


        }

        private void LoadAppIconAndLogos()
        {
            bool isAr = (LocalizationManager.CurrentLanguage == "ar");
            if (TxtAboutVersion != null)
            {
                TxtAboutVersion.Text = isAr
                    ? $"الإصدار {UpdateService.GetCurrentVersion()} (ويندوز x64)"
                    : $"Version {UpdateService.GetCurrentVersion()} (Windows Native x64)";
            }
            if (TxtAboutAuthor != null)
            {
                TxtAboutAuthor.Text = isAr
                    ? "تصميم وتطوير: م. عبدالرحمن إمام"
                    : "Designed & Engineered by Eng. Abdelrahman Emam";
            }

            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string icoPath = Path.Combine(baseDir, "app.ico");
                if (File.Exists(icoPath))
                {
                    this.Icon = BitmapFrame.Create(new Uri(icoPath, UriKind.Absolute));
                }

                string pngPath = Path.Combine(baseDir, "app.png");
                if (File.Exists(pngPath))
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.UriSource = new Uri(pngPath, UriKind.Absolute);
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.EndInit();
                    bmp.Freeze();

                    if (ImgHeaderLogo != null) ImgHeaderLogo.Source = bmp;
                    if (ImgToolbarLogoH != null) ImgToolbarLogoH.Source = bmp;
                    if (ImgToolbarLogoV != null) ImgToolbarLogoV.Source = bmp;
                    if (ImgAboutLogo != null) ImgAboutLogo.Source = bmp;
                }
            }
            catch (Exception ex)
            {
                LogError("LoadAppIconAndLogos", ex);
            }
        }

        #region Multi-Monitor Win32 P/Invoke & Work Area

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private class MONITORINFO
        {
            public int cbSize = Marshal.SizeOf(typeof(MONITORINFO));
            public RECT rcMonitor;
            public RECT rcWork;
            public int dwFlags;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, [In, Out] MONITORINFO lpmi);

        private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        // Fix 7: Allows finding the monitor that contains a specific point (e.g. saved coordinates)
        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        public (double left, double top, double right, double bottom, double width, double height) GetCurrentMonitorWorkArea()
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    IntPtr hMonitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                    if (hMonitor != IntPtr.Zero)
                    {
                        var mi = new MONITORINFO();
                        if (GetMonitorInfo(hMonitor, mi))
                        {
                            var dpi = VisualTreeHelper.GetDpi(this);
                            double dpiX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
                            double dpiY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

                            double left = mi.rcWork.Left / dpiX;
                            double top = mi.rcWork.Top / dpiY;
                            double right = mi.rcWork.Right / dpiX;
                            double bottom = mi.rcWork.Bottom / dpiY;
                            double width = right - left;
                            double height = bottom - top;

                            return (left, top, right, bottom, width, height);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogError("GetCurrentMonitorWorkArea", ex);
            }

            return (
                SystemParameters.WorkArea.Left,
                SystemParameters.WorkArea.Top,
                SystemParameters.WorkArea.Right,
                SystemParameters.WorkArea.Bottom,
                SystemParameters.WorkArea.Width,
                SystemParameters.WorkArea.Height
            );
        }

        #endregion

        #region Window Positioning & Persistence (position.json)

        public string GetPositionFilePath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string dir = Path.Combine(appData, "Tempo");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            return Path.Combine(dir, "position.json");
        }

        public void SaveWindowPosition()
        {
            if (_currentView != AppViewMode.Dashboard) return;
            try
            {
                var pos = new { X = this.Left, Y = this.Top };
                string json = JsonSerializer.Serialize(pos, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(GetPositionFilePath(), json);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or JsonException)
            {
                LogError("SaveWindowPosition", ex);
            }
        }

        public void RestoreSavedDashboardPosition()
        {
            try
            {
                string path = GetPositionFilePath();
                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path);
                    var pos = JsonSerializer.Deserialize<Dictionary<string, double>>(json);
                    if (pos != null && pos.TryGetValue("X", out double x) && pos.TryGetValue("Y", out double y))
                    {
                        // Fix 7: Use MonitorFromPoint on the SAVED coordinates so we clamp to
                        // the correct monitor (not the primary which is the HWND default at startup).
                        var wa = GetWorkAreaForPoint(x, y);
                        // Clamp coordinates so window is guaranteed to be fully on-screen
                        double clampedX = Math.Max(wa.left, Math.Min(x, wa.right - DashboardWidth));
                        double clampedY = Math.Max(wa.top, Math.Min(y, wa.bottom - DashboardHeight));
                        this.Left = clampedX;
                        this.Top = clampedY;
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or JsonException)
            {
                LogError("RestoreSavedDashboardPosition", ex);
            }

            PositionAtBottomRight();
        }

        /// <summary>
        /// Returns the work area of the monitor that contains (or is nearest to) the given WPF coordinates.
        /// Falls back to GetCurrentMonitorWorkArea if the P/Invoke fails.
        /// </summary>
        private (double left, double top, double right, double bottom) GetWorkAreaForPoint(double wpfX, double wpfY)
        {
            try
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                double dpiX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
                double dpiY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

                var pt = new POINT { X = (int)(wpfX * dpiX), Y = (int)(wpfY * dpiY) };
                IntPtr hMonitor = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
                if (hMonitor != IntPtr.Zero)
                {
                    var mi = new MONITORINFO();
                    if (GetMonitorInfo(hMonitor, mi))
                    {
                        return (
                            mi.rcWork.Left / dpiX,
                            mi.rcWork.Top / dpiY,
                            mi.rcWork.Right / dpiX,
                            mi.rcWork.Bottom / dpiY
                        );
                    }
                }
            }
            catch (Exception ex)
            {
                LogError("GetWorkAreaForPoint", ex);
            }

            // Fallback to primary work area via existing method
            var wa = GetCurrentMonitorWorkArea();
            return (wa.left, wa.top, wa.right, wa.bottom);
        }

        public void PositionAtBottomRight()
        {
            this.Width = DashboardWidth;
            this.Height = DashboardHeight;

            var wa = GetCurrentMonitorWorkArea();
            const double margin = 6.0;

            this.Left = wa.right - DashboardWidth - margin;
            this.Top = wa.bottom - DashboardHeight - margin;
            SaveWindowPosition();
        }

        #endregion

        #region Window Controls

        public void BtnMinimize_Click(object sender, RoutedEventArgs e)
        {
            this.WindowState = WindowState.Minimized;
        }

        public void BtnCloseApp_Click(object sender, RoutedEventArgs e)
        {
            ExitApp();
        }

        private void OnLanguageChanged(string lang) => ApplyLanguageUi(lang);

        private void OnThemeChanged(string theme)
        {
            ShellViewModel.SyncTheme(theme);
            UpdateSettingsActiveButtonVisuals();
            SelectTab(ShellViewModel.CurrentSection);
        }

        internal void PauseBackgroundTimers()
        {
            _telemetryTimer?.Stop();
            _processesRefreshTimer?.Stop();
        }

        private void Window_Closed(object? sender, EventArgs e)
        {
            _isClosed = true;
            _previewModalTcs?.TrySetResult(false);
            ThemeManager.ThemeChanged -= OnThemeChanged;
            LocalizationManager.LanguageChanged -= OnLanguageChanged;
            _telemetryTimer?.Stop();
            _processesRefreshTimer?.Stop();
            _autoHideTimer?.Stop();
            _toastTimer?.Stop();

            try { _trayOptimizeCts?.Cancel(); } catch (Exception ex) when (ex is not OutOfMemoryException) { LogError("CancelTrayOptimize", ex); }

            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                var trayMenu = _trayIcon.ContextMenuStrip;
                _trayIcon.ContextMenuStrip = null;
                trayMenu?.Dispose();
                _trayIcon.Dispose();
                _trayIcon = null;
            }

            try { AppsViewModel?.RestoreOnExit(); } catch (Exception ex) when (ex is not OutOfMemoryException) { LogError("AppsRestoreOnExit", ex); }
            try { _hardwareMonitor?.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { LogError("DisposeHardwareMonitor", ex); }
            try { _transactionEngine?.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { LogError("DisposeTransactionEngine", ex); }
        }

        public void ExitApp()
        {
            // Immediate visual vanishing (<1ms)
            this.Hide();

            Window_Closed(this, EventArgs.Empty);

            // Graceful WPF Application Shutdown (DEF-17)
            System.Windows.Application.Current.Shutdown();
        }

        #endregion

        #region View Switching & Navigation Tabs (100% Instant, Zero Lag)

        public void ShowDashboardView()
        {
            this.WindowState = WindowState.Normal;
            this.Show();

            _currentView = AppViewMode.Dashboard;
            _autoHideTimer.Stop();

            this.BeginAnimation(LeftProperty, null);
            this.BeginAnimation(TopProperty, null);
            this.BeginAnimation(OpacityProperty, null);

            CompanionBarHorizontal.Visibility = Visibility.Collapsed;
            CompanionBarVertical.Visibility = Visibility.Collapsed;
            MainDashboardView.Visibility = Visibility.Visible;
            this.ShowInTaskbar = true;
            this.Topmost = false;
            this.Opacity = 1.0;
            this.ResizeMode = ResizeMode.CanResizeWithGrip;
            this.MinWidth = DashboardMinWidth;
            this.MinHeight = DashboardMinHeight;
            this.Width = DashboardWidth;
            this.Height = DashboardHeight;

            RestoreSavedDashboardPosition();
            SelectTab(ShellViewModel.CurrentSection);
            UpdateToolbarSettingsUI();
        }

        public void ShowToolbarView()
        {
            if (!_isToolbarEnabled)
            {
                this.Hide();
                this.WindowState = WindowState.Normal;
                return;
            }

            if (_currentView == AppViewMode.Dashboard)
            {
                SaveWindowPosition();
            }

            this.WindowState = WindowState.Normal;
            this.Show();

            this.BeginAnimation(LeftProperty, null);
            this.BeginAnimation(TopProperty, null);
            this.BeginAnimation(OpacityProperty, null);

            _toastTimer?.Stop();
            if (ToastBanner != null) ToastBanner.Visibility = Visibility.Collapsed;

            _currentView = AppViewMode.Toolbar;
            MainDashboardView.Visibility = Visibility.Collapsed;
            this.ShowInTaskbar = false;
            this.Topmost = true;
            this.Opacity = 1.0;
            this.MinWidth = 0;
            this.MinHeight = 0;
            this.ResizeMode = ResizeMode.NoResize;

            var wa = GetCurrentMonitorWorkArea();
            var dockMode = (_toolbarDock == DockPosition.Side) ? MiniBarDockMode.Side : MiniBarDockMode.Top;

            if (_toolbarDock == DockPosition.Side)
            {
                CompanionBarHorizontal.Visibility = Visibility.Collapsed;
                CompanionBarVertical.Visibility = Visibility.Visible;
                this.Width = BarWidthV;
                this.Height = BarHeightV;
            }
            else
            {
                CompanionBarVertical.Visibility = Visibility.Collapsed;
                CompanionBarHorizontal.Visibility = Visibility.Visible;
                this.Width = BarWidthH;
                this.Height = BarHeightH;
            }

            var pos = SettingsAndFeedbackViewModel.ClampMiniBarPosition(
                dockMode,
                wa.left, wa.top, wa.right, wa.bottom,
                this.Width, this.Height);
            this.Left = pos.Left;
            this.Top = pos.Top;

            RevealFromPeek();
            if (!_isPinned) _autoHideTimer.Start();
        }

        private void BtnOpenDashboard_Click(object sender, RoutedEventArgs e)
        {
            ShowDashboardView();
        }

        // Dedicated Tab Button Handlers
        public void TabNavOverview_Click(object sender, RoutedEventArgs e) => SelectTab("Home");
        public void TabNavOptimize_Click(object sender, RoutedEventArgs e) => SelectTab("Clean");
        public void TabNavTune_Click(object sender, RoutedEventArgs e) => SelectTab("Tune");
        public void TabNavDiagnostic_Click(object sender, RoutedEventArgs e) => SelectTab("Hardware");
        public void TabNavProcesses_Click(object sender, RoutedEventArgs e) => SelectTab("Apps");
        public void BtnGoToProcesses_Click(object sender, RoutedEventArgs e) => SelectTab("Apps");
        public void TabNavSettings_Click(object sender, RoutedEventArgs e) => SelectTab("Settings");
        public void TabNavFeedback_Click(object sender, RoutedEventArgs e) => SelectTab("Feedback");

        private void CleanSubTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton rb && rb.Tag is string sub)
            {
                SelectCleanSubTab(sub);
            }
        }

        public void SelectCleanSubTab(string subTab)
        {
            ShellViewModel.SelectCleanSubTab(subTab);
            CleanViewModel?.SelectSubTab(subTab);
            string active = ShellViewModel.ActiveCleanSubTab;

            if (SubPaneCleanCleaner != null)
                SubPaneCleanCleaner.Visibility = active == "Cleaner" ? Visibility.Visible : Visibility.Collapsed;
            if (SubPaneCleanBoot != null)
                SubPaneCleanBoot.Visibility = active == "Boot" ? Visibility.Visible : Visibility.Collapsed;

            if (SubTabCleanCleaner != null) SubTabCleanCleaner.IsChecked = active == "Cleaner";
            if (SubTabCleanBoot != null) SubTabCleanBoot.IsChecked = active == "Boot";

            MainContentScrollViewer?.ScrollToTop();

            if (active == "Boot" && !IsShowcaseMode)
            {
                LoadStartupApps();
            }
        }

        private void BtnOpenBootManager_Click(object sender, RoutedEventArgs e)
        {
            SelectTab("Clean");
            SelectCleanSubTab("Boot");
        }

        private void BtnOpenRestoreHistory_Click(object sender, RoutedEventArgs e)
        {
            SelectTab("Tune");
            SelectTuneSubTab("History");
        }

        private void TuneSubTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton rb && rb.Tag is string sub)
            {
                SelectTuneSubTab(sub);
            }
        }

        public void SelectTuneSubTab(string subTab)
        {
            ShellViewModel.SelectTuneSubTab(subTab);
            TuneViewModel?.SelectSubTab(subTab);
            string active = ShellViewModel.ActiveTuneSubTab;

            if (SubPaneTunePrivacy != null) SubPaneTunePrivacy.Visibility = active == "Privacy" ? Visibility.Visible : Visibility.Collapsed;
            if (SubPaneTuneServices != null) SubPaneTuneServices.Visibility = active == "Services" ? Visibility.Visible : Visibility.Collapsed;
            if (SubPaneTuneProfiles != null) SubPaneTuneProfiles.Visibility = active == "Profiles" ? Visibility.Visible : Visibility.Collapsed;
            if (SubPaneTuneDebloat != null) SubPaneTuneDebloat.Visibility = active == "Debloat" ? Visibility.Visible : Visibility.Collapsed;
            if (SubPaneTuneHistory != null) SubPaneTuneHistory.Visibility = active == "History" ? Visibility.Visible : Visibility.Collapsed;

            if (SubTabTunePrivacy != null) SubTabTunePrivacy.IsChecked = active == "Privacy";
            if (SubTabTuneServices != null) SubTabTuneServices.IsChecked = active == "Services";
            if (SubTabTuneProfiles != null) SubTabTuneProfiles.IsChecked = active == "Profiles";
            if (SubTabTuneDebloat != null) SubTabTuneDebloat.IsChecked = active == "Debloat";
            if (SubTabTuneHistory != null) SubTabTuneHistory.IsChecked = active == "History";

            SyncTuneUiFromViewModel();

            if (!IsShowcaseMode && active is "Privacy" or "Services" or "Profiles" && TuneViewModel != null && !TuneViewModel.IsLoaded)
            {
                _ = LoadTuneAsync();
            }

            if (active == "Debloat" && !IsShowcaseMode && DebloatHistoryViewModel != null && !DebloatHistoryViewModel.IsDebloatLoaded)
            {
                _ = LoadDebloatAsync();
            }

            if (active == "History" && !IsShowcaseMode)
            {
                _ = RefreshTuneHistorySummaryAsync();
            }

            SyncDebloatAndHistoryUiFromViewModel();
        }

        private async Task LoadTuneAsync()
        {
            try
            {
                if (TuneViewModel == null) return;
                await TuneViewModel.LoadAsync();
                if (!_isClosed)
                {
                    SyncTuneUiFromViewModel();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("LoadTune", ex);
            }
        }

        private void SyncTuneUiFromViewModel()
        {
            if (TuneViewModel == null) return;
            if (BannerTunePortableNotice != null)
                BannerTunePortableNotice.Visibility = TuneViewModel.PortableNoticeVisibility;
            if (TxtTunePrivacyCount != null)
                TxtTunePrivacyCount.Text = TuneViewModel.PrivacyActiveCountBadge;
            if (PanelTunePrivacyUndo != null)
                PanelTunePrivacyUndo.Visibility = TuneViewModel.PrivacyUndoVisibility;
            if (TxtTunePrivacyUndoSummary != null)
                TxtTunePrivacyUndoSummary.Text = TuneViewModel.PrivacyUndoSummary;
            if (PanelTuneProfileUndo != null)
                PanelTuneProfileUndo.Visibility = TuneViewModel.ProfileUndoVisibility;
            if (TxtTuneProfileUndoSummary != null)
                TxtTuneProfileUndoSummary.Text = TuneViewModel.ProfileUndoSummary;
            if (TxtActivePowerPlanName != null)
                TxtActivePowerPlanName.Text = TuneViewModel.ActivePowerPlanName;
            if (TxtActiveVisualPreset != null)
                TxtActiveVisualPreset.Text = TuneViewModel.ActiveVisualPresetText;

            UpdateVisualPresetButtonVisual(BtnVisualAppearance, TuneViewModel.IsVisualAppearanceActive);
            UpdateVisualPresetButtonVisual(BtnVisualBalanced, TuneViewModel.IsVisualBalancedActive);
            UpdateVisualPresetButtonVisual(BtnVisualPerformance, TuneViewModel.IsVisualPerformanceActive);
        }

        private void UpdateVisualPresetButtonVisual(Button? btn, bool isActive)
        {
            if (btn == null) return;
            btn.Background = (Brush)FindResource(isActive ? "PrimarySoftBrush" : "ElevatedBackgroundBrush");
            btn.BorderBrush = (Brush)FindResource(isActive ? "PrimaryBrush" : "BorderStrongBrush");
            btn.Foreground = (Brush)FindResource(isActive ? "PrimaryTextBrush" : "TextPrimaryBrush");
        }

        private async Task RefreshTuneHistorySummaryAsync()
        {
            try
            {
                if (DebloatHistoryViewModel != null)
                {
                    await DebloatHistoryViewModel.LoadHistoryAsync();
                }
                if (_isClosed) return;
                bool isAr = LocalizationManager.CurrentLanguage == "ar";
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_isClosed || TxtTuneHistorySummary == null) return;
                    SyncDebloatAndHistoryUiFromViewModel();
                    int total = DebloatHistoryViewModel?.TotalHistoryCount ?? 0;
                    int activeCount = DebloatHistoryViewModel?.EligibleRestoreAllCount ?? 0;
                    if (total == 0)
                    {
                        TxtTuneHistorySummary.Text = LocalizationManager.GetString(
                            "TuneHistoryEmpty",
                            isAr ? "لا توجد تعديلات مسجلة بعد. ستظهر التعديلات المنفذة عبر محركات v3 هنا." : "No recorded transactions yet. Reversible changes applied through v3 engines will appear here.");
                    }
                    else
                    {
                        TxtTuneHistorySummary.Text = isAr
                            ? $"السجل: {total} معاملة ({activeCount} قابلة للاستعادة الآن)."
                            : $"Ledger: {total} transaction(s) recorded ({activeCount} eligible to restore).";
                    }
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("RefreshTuneHistory", ex);
            }
        }

        private void SyncDebloatAndHistoryUiFromViewModel()
        {
            if (DebloatHistoryViewModel == null) return;
            if (PanelDebloatEmpty != null)
                PanelDebloatEmpty.Visibility = DebloatHistoryViewModel.IsDebloatEmpty ? Visibility.Visible : Visibility.Collapsed;
            if (ListDebloatApps != null)
                ListDebloatApps.Visibility = DebloatHistoryViewModel.IsDebloatEmpty ? Visibility.Collapsed : Visibility.Visible;
            if (BtnDebloatRemoveSelected != null)
                BtnDebloatRemoveSelected.IsEnabled = DebloatHistoryViewModel.HasSelectedDebloat;
            if (BtnHistoryRestoreAll != null)
                BtnHistoryRestoreAll.IsEnabled = DebloatHistoryViewModel.CanRestoreAll;
            if (BannerHistoryPortableNote != null)
                BannerHistoryPortableNote.Visibility = DebloatHistoryViewModel.IsPortableMode ? Visibility.Visible : Visibility.Collapsed;
        }

        private async Task LoadDebloatAsync()
        {
            try
            {
                if (DebloatHistoryViewModel == null) return;
                await DebloatHistoryViewModel.LoadDebloatAsync();
                if (!_isClosed)
                    SyncDebloatAndHistoryUiFromViewModel();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("LoadDebloat", ex);
            }
        }

        private async void BtnRefreshDebloat_Click(object sender, RoutedEventArgs e)
        {
            if (BtnRefreshDebloat != null) BtnRefreshDebloat.IsEnabled = false;
            try
            {
                await LoadDebloatAsync();
            }
            finally
            {
                if (BtnRefreshDebloat != null) BtnRefreshDebloat.IsEnabled = true;
            }
        }

        private void ChkDebloatSelect_Click(object sender, RoutedEventArgs e)
        {
            if (sender is CheckBox cb && cb.Tag is string family)
            {
                DebloatHistoryViewModel?.ToggleDebloatSelection(family, cb.IsChecked == true);
                SyncDebloatAndHistoryUiFromViewModel();
            }
        }

        private async void BtnDebloatRemoveSelected_Click(object sender, RoutedEventArgs e)
        {
            if (DebloatHistoryViewModel == null || BtnDebloatRemoveSelected == null) return;
            ButtonProgress.SetIsSuccess(BtnDebloatRemoveSelected, false);
            ButtonProgress.SetIsRunning(BtnDebloatRemoveSelected, true);
            try
            {
                bool ok = await DebloatHistoryViewModel.RemoveSelectedDebloatAsync();
                ButtonProgress.SetIsRunning(BtnDebloatRemoveSelected, false);
                ButtonProgress.SetIsSuccess(BtnDebloatRemoveSelected, ok);
                SyncDebloatAndHistoryUiFromViewModel();
                _ = RefreshHomeHistoryCountAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ButtonProgress.SetIsRunning(BtnDebloatRemoveSelected, false);
                LogError("BtnDebloatRemoveSelected", ex);
            }
        }

        private async void BtnRemoveSingleDebloat_Click(object sender, RoutedEventArgs e)
        {
            if (DebloatHistoryViewModel == null) return;
            if (sender is not Button btn || btn.Tag is not string family) return;
            btn.IsEnabled = false;
            try
            {
                await DebloatHistoryViewModel.RemoveSingleDebloatAsync(family);
                SyncDebloatAndHistoryUiFromViewModel();
                _ = RefreshHomeHistoryCountAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnRemoveSingleDebloat", ex);
            }
            finally
            {
                btn.IsEnabled = true;
            }
        }

        private void HistoryFilter_Click(object sender, RoutedEventArgs e)
        {
            if (DebloatHistoryViewModel == null || sender is not RadioButton rb || rb.Tag is not string tag) return;
            var chip = tag switch
            {
                "Reversible" => HistoryFilterChip.Reversible,
                "Restored" => HistoryFilterChip.Restored,
                _ => HistoryFilterChip.All
            };
            DebloatHistoryViewModel.SetHistoryFilter(chip);
            SyncDebloatAndHistoryUiFromViewModel();
        }

        private async void BtnHistoryRestoreAll_Click(object sender, RoutedEventArgs e)
        {
            if (DebloatHistoryViewModel == null || BtnHistoryRestoreAll == null) return;
            ButtonProgress.SetIsSuccess(BtnHistoryRestoreAll, false);
            ButtonProgress.SetIsRunning(BtnHistoryRestoreAll, true);
            try
            {
                int restored = await DebloatHistoryViewModel.RestoreAllHistoryAsync();
                ButtonProgress.SetIsRunning(BtnHistoryRestoreAll, false);
                ButtonProgress.SetIsSuccess(BtnHistoryRestoreAll, restored > 0);
                await RefreshTuneHistorySummaryAsync();
                _ = RefreshHomeHistoryCountAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ButtonProgress.SetIsRunning(BtnHistoryRestoreAll, false);
                LogError("BtnHistoryRestoreAll", ex);
            }
        }

        private async void BtnRestoreSingleHistory_Click(object sender, RoutedEventArgs e)
        {
            if (DebloatHistoryViewModel == null) return;
            if (sender is not Button btn || btn.Tag is not Guid txId) return;
            btn.IsEnabled = false;
            try
            {
                await DebloatHistoryViewModel.RestoreSingleHistoryAsync(txId);
                await RefreshTuneHistorySummaryAsync();
                _ = RefreshHomeHistoryCountAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnRestoreSingleHistory", ex);
            }
            finally
            {
                btn.IsEnabled = true;
            }
        }

        public void SelectTab(string tabName)
        {
            string normalized = MainShellViewModel.NormalizeSection(tabName);
            ShellViewModel.SelectSection(normalized);

            // 1. Instantly toggle visibility (0ms UI latency)
            PanelOverview.Visibility = Visibility.Collapsed;
            PanelOptimize.Visibility = Visibility.Collapsed;
            PanelTune.Visibility = Visibility.Collapsed;
            PanelDiagnostic.Visibility = Visibility.Collapsed;
            PanelProcesses.Visibility = Visibility.Collapsed;
            PanelSettings.Visibility = Visibility.Collapsed;
            PanelFeedback.Visibility = Visibility.Collapsed;

            // 2. Reset Indicators and colors
            IndOverview.Visibility = Visibility.Collapsed;
            IndOptimize.Visibility = Visibility.Collapsed;
            IndTune.Visibility = Visibility.Collapsed;
            IndDiagnostic.Visibility = Visibility.Collapsed;
            IndProcesses.Visibility = Visibility.Collapsed;
            IndSettings.Visibility = Visibility.Collapsed;
            IndFeedback.Visibility = Visibility.Collapsed;

            var muted = (SolidColorBrush)FindResource("TextSecondaryBrush");
            var accent = (SolidColorBrush)FindResource("PrimaryTextBrush");

            IconNavOverview.Fill = muted; TxtNavOverview.Foreground = muted;
            IconNavOptimize.Fill = muted; TxtNavOptimize.Foreground = muted;
            IconNavTune.Stroke = muted; TxtNavTune.Foreground = muted;
            IconNavDiagnostic.Fill = muted; TxtNavDiagnostic.Foreground = muted;
            IconNavProcesses.Fill = muted; TxtNavProcesses.Foreground = muted;
            IconNavSettings.Fill = muted; TxtNavSettings.Foreground = muted;
            IconNavFeedback.Fill = muted; TxtNavFeedback.Foreground = muted;

            _processesRefreshTimer?.Stop();
            MainContentScrollViewer?.ScrollToTop();

            switch (normalized)
            {
                case "Home":
                    PanelOverview.Visibility = Visibility.Visible;
                    IndOverview.Visibility = Visibility.Visible;
                    IconNavOverview.Fill = accent; TxtNavOverview.Foreground = accent;
                    break;

                case "Clean":
                    PanelOptimize.Visibility = Visibility.Visible;
                    IndOptimize.Visibility = Visibility.Visible;
                    IconNavOptimize.Fill = accent; TxtNavOptimize.Foreground = accent;
                    SelectCleanSubTab(ShellViewModel.ActiveCleanSubTab);
                    SyncCleanUiFromViewModel();
                    if (!IsShowcaseMode) LoadRecycleBinInfo();
                    break;

                case "Tune":
                    PanelTune.Visibility = Visibility.Visible;
                    IndTune.Visibility = Visibility.Visible;
                    IconNavTune.Stroke = accent; TxtNavTune.Foreground = accent;
                    SelectTuneSubTab(ShellViewModel.ActiveTuneSubTab);
                    break;

                case "Apps":
                    PanelProcesses.Visibility = Visibility.Visible;
                    IndProcesses.Visibility = Visibility.Visible;
                    IconNavProcesses.Fill = accent; TxtNavProcesses.Foreground = accent;
                    SelectAppsSubTab(ShellViewModel.ActiveAppsSubTab);
                    if (!IsShowcaseMode)
                    {
                        LoadRunningProcessesFast();
                        _processesRefreshTimer?.Start();
                    }
                    break;

                case "Hardware":
                    PanelDiagnostic.Visibility = Visibility.Visible;
                    IndDiagnostic.Visibility = Visibility.Visible;
                    IconNavDiagnostic.Fill = accent; TxtNavDiagnostic.Foreground = accent;
                    if (!IsShowcaseMode) LoadStorageDrivesFast();
                    break;

                case "Settings":
                    PanelSettings.Visibility = Visibility.Visible;
                    IndSettings.Visibility = Visibility.Visible;
                    IconNavSettings.Fill = accent; TxtNavSettings.Foreground = accent;
                    UpdateSettingsActiveButtonVisuals();
                    UpdateRuntimeModeUi();
                    if (ChkStartWithWindows != null && !IsShowcaseMode)
                    {
                        ChkStartWithWindows.IsChecked = HardwareMonitorService.IsRunAtStartupEnabled();
                    }
                    break;

                case "Feedback":
                    PanelFeedback.Visibility = Visibility.Visible;
                    IndFeedback.Visibility = Visibility.Visible;
                    IconNavFeedback.Fill = accent; TxtNavFeedback.Foreground = accent;
                    break;
            }
        }

        #endregion

        #region Background Telemetry

        private async void FetchTelemetryAsync()
        {
            if (_isClosed)
                return;
            // The gate catches and logs failures and always resets its
            // flag in finally (P1 #11); this async void cannot throw
            // for non-fatal exceptions.
            await _telemetryGate.TryRunAsync(async () =>
            {
                // All data collection, including first-tick WMI queries
                // (device model, RAM specs), runs off the UI thread.
                var data = await Task.Run(() =>
                {
                    var (cpuPercent, cpuTemp, cpuClock) = _hardwareMonitor.GetCpuMetrics();
                    var (totalRam, usedRam, freeRam, ramPercent) = _hardwareMonitor.GetRamMetrics();
                    var (gpuName, gpuTemp, gpuLoad, vramUsed, vramTotal) = _hardwareMonitor.GetGpuMetrics();
                    var (downKb, upKb, downStr, upStr) = _hardwareMonitor.GetNetworkMetrics();
                    var topProcs = (_telemetryTickCount++ % 3 == 0) ? _hardwareMonitor.GetTop5RamProcesses() : Array.Empty<(string, double)>();
                    string deviceModel = _hardwareMonitor.GetDeviceModel();
                    string cpuName = _hardwareMonitor.GetCpuName();
                    string ramSpecs = _hardwareMonitor.GetRamHardwareSpecs();
                    long pingMs = _hardwareMonitor.GetNetworkPingMs();
                    string uptime = _hardwareMonitor.GetSystemUptimeFormatted();
                    var (_, powerStr) = _hardwareMonitor.GetPowerAndBatteryStatus();
                    return (cpuPercent, cpuTemp, cpuClock, totalRam, usedRam, freeRam, ramPercent,
                        gpuName, gpuTemp, gpuLoad, vramUsed, vramTotal, downStr, upStr, topProcs,
                        deviceModel, cpuName, ramSpecs, pingMs, uptime, powerStr);
                });

                if (_isClosed)
                    return;
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_isClosed)
                        return;
                    UpdateTelemetryUI(data.cpuPercent, data.cpuClock, data.cpuTemp, data.totalRam, data.usedRam, data.freeRam, data.ramPercent, data.gpuName, data.gpuTemp, data.gpuLoad, data.vramUsed, data.vramTotal, data.downStr, data.upStr, data.topProcs, data.deviceModel, data.cpuName, data.ramSpecs, data.pingMs, data.uptime, data.powerStr);
                }, DispatcherPriority.Render);
            }, ex => LogError("TelemetryFetch", ex));
        }

        private void UpdateTelemetryUI(
            float cpuPercent, float cpuClock, float? cpuTemp,
            double totalRam, double usedRam, double freeRam, double ramPercent,
            string gpuName, float? gpuTemp, float? gpuLoad, float vramUsed, float vramTotal,
            string downStr, string upStr,
            (string processName, double ramMb)[] topProcs,
            string deviceModel, string cpuName, string ramSpecs,
            long pingMs, string uptime, string powerStr)
        {
            // Status-based dynamic coloring: Green < 60%, Amber 60-85%, Red > 85%
            SolidColorBrush GetLoadBrush(double percent)
            {
                if (percent < 60) return (SolidColorBrush)FindResource("TealHealth");
                if (percent <= 85) return (SolidColorBrush)FindResource("AmberWarn");
                return (SolidColorBrush)FindResource("RedAlert");
            }

            var cpuBrush = GetLoadBrush(cpuPercent);
            var ramBrush = GetLoadBrush(ramPercent);

            // Overview Tab: CPU with Theme-Aware Threshold Warnings (>85% Alert, 65-85% Warning)
            if (TxtCpuPercent != null)
            {
                TxtCpuPercent.Text = LocalizationManager.FormatPercent(cpuPercent);
                TxtCpuPercent.Foreground = cpuBrush;
            }
            if (CardCpuBorder != null)
            {
                if (cpuPercent >= 85)
                {
                    CardCpuBorder.SetResourceReference(Border.BorderBrushProperty, "RedBorderBrush");
                    CardCpuBorder.SetResourceReference(Border.BackgroundProperty, "RedSoftBrush");
                }
                else if (cpuPercent >= 65)
                {
                    CardCpuBorder.SetResourceReference(Border.BorderBrushProperty, "AmberBorderBrush");
                    CardCpuBorder.SetResourceReference(Border.BackgroundProperty, "AmberSoftBrush");
                }
                else
                {
                    CardCpuBorder.SetResourceReference(Border.BorderBrushProperty, "BorderDefaultBrush");
                    CardCpuBorder.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
                }
            }
            if (ProgCpuPercent != null)
            {
                ProgCpuPercent.Value = cpuPercent;
                ProgCpuPercent.Foreground = cpuBrush;
            }
            if (TxtCpuClockTemp != null)
            {
                TxtCpuClockTemp.Text = HomeViewModel.FormatCpuSecondary(cpuTemp, cpuClock);
            }

            // Overview Tab: RAM with Theme-Aware Threshold Warnings (>85% Alert, 65-85% Warning)
            if (TxtRamPercentValue != null)
            {
                TxtRamPercentValue.Text = LocalizationManager.FormatPercent(ramPercent);
                TxtRamPercentValue.Foreground = ramBrush;
            }
            if (CardRamBorder != null)
            {
                if (ramPercent >= 85)
                {
                    CardRamBorder.SetResourceReference(Border.BorderBrushProperty, "RedBorderBrush");
                    CardRamBorder.SetResourceReference(Border.BackgroundProperty, "RedSoftBrush");
                }
                else if (ramPercent >= 65)
                {
                    CardRamBorder.SetResourceReference(Border.BorderBrushProperty, "AmberBorderBrush");
                    CardRamBorder.SetResourceReference(Border.BackgroundProperty, "AmberSoftBrush");
                }
                else
                {
                    CardRamBorder.SetResourceReference(Border.BorderBrushProperty, "BorderDefaultBrush");
                    CardRamBorder.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
                }
            }
            if (ProgRamPercent != null)
            {
                ProgRamPercent.Value = ramPercent;
                ProgRamPercent.Foreground = ramBrush;
            }
            if (TxtRamUsageFormatted != null)
            {
                TxtRamUsageFormatted.Text = LocalizationManager.FormatRamSummary(usedRam, totalRam);
            }

            // Diagnostic Tab - Extended Hardware & System Stats
            _latestHardwareSpecs = new HardwareSpecsSnapshot(
                DeviceModel: deviceModel,
                CpuName: cpuName,
                CpuClockGhz: cpuClock,
                CpuPercent: cpuPercent,
                CpuTempC: cpuTemp,
                GpuName: gpuName,
                GpuLoadPercent: gpuLoad,
                GpuTempC: gpuTemp,
                VramUsedMb: vramUsed,
                VramTotalMb: vramTotal,
                RamSpecs: ramSpecs,
                NetDownDisplay: downStr.Replace(" ", ""),
                NetUpDisplay: upStr.Replace(" ", ""),
                PingMs: pingMs,
                Uptime: uptime,
                PowerSummary: powerStr);

            if (HardwareViewModel != null)
            {
                HardwareViewModel.ApplySpecs(_latestHardwareSpecs);

                if (topProcs.Length > 0)
                {
                    HardwareViewModel.UpdateTopRamProcesses(topProcs.Select(p =>
                    {
                        var (icon, friendlyName) = HardwareMonitorService.GetCachedProcessMetadata(p.processName, null);
                        string disp = !string.IsNullOrWhiteSpace(friendlyName) && !friendlyName.Equals(p.processName, StringComparison.OrdinalIgnoreCase)
                            ? friendlyName
                            : p.processName;
                        return new HardwareTopRamItem(p.processName, disp, p.ramMb, icon);
                    }));
                }

                SyncHardwareSpecsToUi();
            }

            // Companion Bar Telemetry (Horizontal & Vertical)
            if (BarRamTextH != null) { BarRamTextH.Text = $"{ramPercent:F0}%"; BarRamTextH.Foreground = ramBrush; }
            if (BarCpuTextH != null) { BarCpuTextH.Text = $"{cpuPercent:F0}%"; BarCpuTextH.Foreground = cpuBrush; }

            // Update Circular KPI Gauges for Horizontal Pill
            if (BarCpuKpiArcH != null)
            {
                BarCpuKpiArcH.Data = CreateArcGeometry(14.0, 14.0, 11.25, cpuPercent);
                BarCpuKpiArcH.Stroke = cpuBrush;
            }
            if (BarRamKpiArcH != null)
            {
                BarRamKpiArcH.Data = CreateArcGeometry(14.0, 14.0, 11.25, ramPercent);
                BarRamKpiArcH.Stroke = ramBrush;
            }

            // Update Circular KPI Gauges for Vertical Pill
            if (BarCpuKpiArcV != null)
            {
                BarCpuKpiArcV.Data = CreateArcGeometry(14.0, 14.0, 11.25, cpuPercent);
                BarCpuKpiArcV.Stroke = cpuBrush;
            }
            if (BarRamKpiArcV != null)
            {
                BarRamKpiArcV.Data = CreateArcGeometry(14.0, 14.0, 11.25, ramPercent);
                BarRamKpiArcV.Stroke = ramBrush;
            }

            if (BarRamTextV != null) { BarRamTextV.Text = $"{ramPercent:F0}%"; BarRamTextV.Foreground = ramBrush; }
            if (BarCpuTextV != null) { BarCpuTextV.Text = $"{cpuPercent:F0}%"; BarCpuTextV.Foreground = cpuBrush; }

            // Real Resource Status calculation via HomeViewModel (Zero Placebo)
            HomeViewModel.ApplyTelemetry(new HomeTelemetrySnapshot(
                cpuPercent, cpuTemp, cpuClock,
                totalRam, usedRam, freeRam, ramPercent));

            int loadPercent = HomeViewModel.LoadPercent;
            TxtHealthPercent.Text = HomeViewModel.LoadPercentText;
            TxtHealthStatus.Text = HomeViewModel.LoadStatusText;

            string statusBrushKey = loadPercent <= 50 ? "GreenBrush" : (loadPercent <= 80 ? "AmberBrush" : "RedBrush");
            string statusSoftKey = loadPercent <= 50 ? "GreenSoftBrush" : (loadPercent <= 80 ? "AmberSoftBrush" : "RedSoftBrush");
            string statusBorderKey = loadPercent <= 50 ? "GreenBorderBrush" : (loadPercent <= 80 ? "AmberBorderBrush" : "RedBorderBrush");

            DotHealthGlow.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, statusBrushKey);
            TxtHealthPercent.SetResourceReference(TextBlock.ForegroundProperty, statusBrushKey);
            if (BadgeHeroLoad != null)
            {
                BadgeHeroLoad.SetResourceReference(Border.BackgroundProperty, statusSoftKey);
                BadgeHeroLoad.SetResourceReference(Border.BorderBrushProperty, statusBorderKey);
            }

            // Health status dot on companion pill (Horizontal & Vertical)
            var pulseBrush = loadPercent >= 80 ? (SolidColorBrush)FindResource("RedAlert") :
                             loadPercent >= 50 ? (SolidColorBrush)FindResource("AmberWarn") :
                             (SolidColorBrush)FindResource("TealHealth");
            if (ToolbarPulseDotH != null) ToolbarPulseDotH.Fill = pulseBrush;
            if (ToolbarPulseDotV != null) ToolbarPulseDotV.Fill = pulseBrush;
        }

        internal static PathGeometry CreateArcGeometry(double centerX, double centerY, double radius, double percent)
        {
            var geom = new PathGeometry();
            if (percent <= 0.5) return geom;

            double p = Math.Min(percent, 99.99);
            double angle = (p / 100.0) * 360.0;
            double startX = centerX;
            double startY = centerY - radius;

            double rad = (angle - 90.0) * Math.PI / 180.0;
            double endX = centerX + radius * Math.Cos(rad);
            double endY = centerY + radius * Math.Sin(rad);

            var figure = new PathFigure
            {
                StartPoint = new Point(startX, startY),
                IsClosed = false,
                IsFilled = false
            };

            var arc = new ArcSegment
            {
                Point = new Point(endX, endY),
                Size = new Size(radius, radius),
                IsLargeArc = angle > 180.0,
                SweepDirection = SweepDirection.Clockwise
            };

            figure.Segments.Add(arc);
            geom.Figures.Add(figure);
            return geom;
        }

        #endregion

        #region Real Features: Fast Storage, Recycle Bin, Startup, Tools

        private async void LoadRecycleBinInfo()
        {
            try
            {
                var info = await Task.Run(() => _cleanupService.QueryRecycleBin());
                await Dispatcher.InvokeAsync(() =>
                {
                    TxtRecycleBinDetails.Text = (LocalizationManager.CurrentLanguage == "ar") ? $"{info.ItemCount} عنصر (\u200E{info.TotalSizeMb:F1} MB\u200E)" : $"{info.ItemCount} items (\u200E{info.TotalSizeMb:F1} MB\u200E)";
                    _homeRecycleBytes = info.TotalSizeBytes;
                    _homeRecycleItems = info.ItemCount;
                    HomeViewModel.ApplyCounters(new HomeQuickActionCounters(
                        _homeTempBytes, _homeTempItems, _homeStartupEnabledCount,
                        _homeRecycleBytes, _homeRecycleItems, HomeViewModel.HistoryTransactionCount));
                    TxtRecRecycleBinSize.Text = HomeViewModel.RecycleBinSizeText;
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("LoadRecycleBinInfo", ex);
            }
        }

        private async void LoadStartupApps()
        {
            try
            {
                if (CleanViewModel == null)
                    return;

                await CleanViewModel.LoadBootAndStartupAsync();
                if (_isClosed) return;

                await Dispatcher.InvokeAsync(() =>
                {
                    if (_isClosed) return;
                    SyncBootUiFromViewModel();

                    int enabledCount = CleanViewModel.StartupEntries.Count(a => a.IsEnabled);
                    _homeStartupEnabledCount = enabledCount;
                    HomeViewModel.ApplyCounters(new HomeQuickActionCounters(
                        _homeTempBytes, _homeTempItems, _homeStartupEnabledCount,
                        _homeRecycleBytes, _homeRecycleItems, HomeViewModel.HistoryTransactionCount));

                    if (TxtRecStartupCount != null)
                        TxtRecStartupCount.Text = HomeViewModel.StartupCountText;

                    if (ChkStartWithWindows != null)
                        ChkStartWithWindows.IsChecked = HardwareMonitorService.IsRunAtStartupEnabled();
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("LoadStartupApps", ex);
            }
        }

        private void SyncCleanUiFromViewModel()
        {
            if (CleanViewModel == null) return;

            if (BannerCleanPortableNotice != null)
                BannerCleanPortableNotice.Visibility = CleanViewModel.HasPortableNotice ? Visibility.Visible : Visibility.Collapsed;
            if (TxtCleanPortableNotice != null && !string.IsNullOrWhiteSpace(CleanViewModel.PortableNoticeText))
                TxtCleanPortableNotice.Text = CleanViewModel.PortableNoticeText;

            if (BtnCreateRestorePoint != null)
                BtnCreateRestorePoint.IsEnabled = CleanViewModel.CanCreateRestorePoint;
            if (ChkAutoRestorePoint != null)
            {
                ChkAutoRestorePoint.IsEnabled = !CleanViewModel.IsPortableMode;
                ChkAutoRestorePoint.IsChecked = CleanViewModel.IsRestorePointEnabled;
            }
            if (BtnCleanWu != null) BtnCleanWu.IsEnabled = CleanViewModel.CanCleanWindowsUpdate;
            if (BtnDismAnalyze != null) BtnDismAnalyze.IsEnabled = CleanViewModel.CanAnalyzeDism;
            if (BtnDismClean != null) BtnDismClean.IsEnabled = CleanViewModel.CanCleanDism;

            if (!IsShowcaseMode)
            {
                if (TxtScanSummary != null) TxtScanSummary.Text = CleanViewModel.ScanSummaryText;
                if (TxtTempDetails != null) TxtTempDetails.Text = CleanViewModel.TempDetailsText;
                if (TxtWuDetails != null) TxtWuDetails.Text = CleanViewModel.WindowsUpdateDetailsText;
                if (TxtBrowserDetails != null) TxtBrowserDetails.Text = CleanViewModel.BrowserDetailsText;
                if (TxtRecycleBinDetails != null) TxtRecycleBinDetails.Text = CleanViewModel.RecycleBinDetailsText;
                if (TxtDevDetails != null) TxtDevDetails.Text = CleanViewModel.DevCacheDetailsText;
                if (TxtDismDetails != null) TxtDismDetails.Text = CleanViewModel.DismStatusText;
                if (TxtRamBoostDetails != null) TxtRamBoostDetails.Text = CleanViewModel.RamBoostStatusText;
            }
        }

        private void SyncBootUiFromViewModel()
        {
            if (CleanViewModel == null) return;

            if (!IsShowcaseMode)
            {
                var securityApps = CleanViewModel.StartupEntries
                    .Where(a => a.IsSecurityApp || a.IsLockedProtected)
                    .ToList();
                var regularApps = CleanViewModel.StartupEntries
                    .Where(a => !a.IsSecurityApp && !a.IsLockedProtected)
                    .ToList();

                if (ListStartupSecurityApps != null) ListStartupSecurityApps.ItemsSource = securityApps;
                if (ListStartupRegularApps != null) ListStartupRegularApps.ItemsSource = regularApps;
                if (TxtSecurityAppsCount != null) TxtSecurityAppsCount.Text = $"{securityApps.Count(a => a.IsEnabled)}/{securityApps.Count}";
                if (TxtRegularAppsCount != null) TxtRegularAppsCount.Text = $"{regularApps.Count(a => a.IsEnabled)}/{regularApps.Count}";

                if (TxtBiosTimeVal != null) TxtBiosTimeVal.Text = CleanViewModel.BiosTimeText;
                if (TxtTotalBootVal != null) TxtTotalBootVal.Text = CleanViewModel.BootDurationText;
                if (TxtAppsDelayVal != null) TxtAppsDelayVal.Text = CleanViewModel.AppsDelayText;
                if (TxtBootAt != null) TxtBootAt.Text = CleanViewModel.BootedAtText;
                if (TxtBootUptime != null) TxtBootUptime.Text = CleanViewModel.UptimeText;
                if (TxtBootTip != null) TxtBootTip.Text = CleanViewModel.BootRecommendationText;

                if (TxtBootRating != null && BadgeBootRating != null)
                {
                    TxtBootRating.Text = CleanViewModel.BootRatingText;
                    string fgKey = CleanViewModel.BootRatingSeverity switch
                    {
                        "Slow" => "RedBrush",
                        "Moderate" => "AmberBrush",
                        "Optimal" => "GreenBrush",
                        _ => "TextMutedBrush"
                    };
                    string bgKey = CleanViewModel.BootRatingSeverity switch
                    {
                        "Slow" => "RedSoftBrush",
                        "Moderate" => "AmberSoftBrush",
                        "Optimal" => "GreenSoftBrush",
                        _ => "InsetBackgroundBrush"
                    };
                    string borderKey = CleanViewModel.BootRatingSeverity switch
                    {
                        "Slow" => "RedBorderBrush",
                        "Moderate" => "AmberBorderBrush",
                        "Optimal" => "GreenBorderBrush",
                        _ => "BorderDefaultBrush"
                    };
                    TxtBootRating.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
                    BadgeBootRating.SetResourceReference(Border.BackgroundProperty, bgKey);
                    BadgeBootRating.SetResourceReference(Border.BorderBrushProperty, borderKey);
                    BadgeBootRating.ToolTip = CleanViewModel.IsBootCacheStale
                        ? LocalizationManager.GetString("BootStaleWarning", "Measurement is from a previous boot session")
                        : null;
                }
            }

            if (BtnMeasureBoot != null) BtnMeasureBoot.IsEnabled = CleanViewModel.CanMeasureBoot;
            if (PanelStartupUndo != null)
                PanelStartupUndo.Visibility = CleanViewModel.CanUndoStartup ? Visibility.Visible : Visibility.Collapsed;
            if (TxtStartupUndoSummary != null)
                TxtStartupUndoSummary.Text = CleanViewModel.UndoStartupSummaryText;
        }

        private async void LoadStorageDrivesFast()
        {
            try
            {
                if (HardwareViewModel != null)
                {
                    await HardwareViewModel.LoadStorageDrivesAsync();
                    if (TxtStorageEmpty != null)
                        TxtStorageEmpty.Visibility = HardwareViewModel.StorageDrives.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

                    var cDrive = HardwareViewModel.StorageDrives.FirstOrDefault(d => d.DriveLetter.StartsWith("C", StringComparison.OrdinalIgnoreCase));
                    if (cDrive != null)
                    {
                        string fmt = LocalizationManager.GetString(
                            "HomeStorageSummaryFormat",
                            LocalizationManager.CurrentLanguage == "ar" ? "{0} متاح من أصل {1}" : "{0} free of {1}");
                        TxtStorageFree.Text = string.Format(
                            CultureInfo.InvariantCulture,
                            fmt,
                            $"\u200E{cDrive.FreeGb:F1} GB\u200E",
                            $"\u200E{cDrive.TotalGb:F1} GB\u200E");
                        ProgStorageUsed.Value = cDrive.UsedPercent;
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("LoadStorageDrivesFast", ex);
            }
        }

        private static string GetSystemTool(string toolName)
        {
            string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            string fullPath = Path.Combine(sysDir, toolName);
            return File.Exists(fullPath) ? fullPath : toolName;
        }

        private void LaunchTool_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string toolKey && HardwareViewModel != null)
            {
                HardwareViewModel.LaunchWindowsTool(toolKey);
            }
        }

        private void BtnOpenStartupSettings_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("ms-settings:startupapps") { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                LogError("OpenStartupSettingsFallback", ex);
                try { Process.Start(new ProcessStartInfo(GetSystemTool("taskmgr.exe")) { UseShellExecute = true }); }
                catch (Exception ex2) when (ex2 is Win32Exception or InvalidOperationException) { ShowToast((LocalizationManager.CurrentLanguage == "ar") ? $"تعذر فتح إعدادات بدء التشغيل: {ex2.Message}" : $"Unable to open Startup Settings: {ex2.Message}", true); }
            }
        }

        private void ChkStartWithWindows_Click(object sender, RoutedEventArgs e)
        {
            if (ChkStartWithWindows == null) return;
            bool enable = ChkStartWithWindows.IsChecked == true;
            bool ok = HardwareMonitorService.SetRunAtStartup(enable);
            if (ok)
            {
                ShowToast(LocalizationManager.CurrentLanguage == "ar"
                    ? (enable ? "تم تفعيل بدء تشغيل Tempo مع ويندوز" : "تم إلغاء بدء تشغيل Tempo مع ويندوز")
                    : (enable ? "Tempo will now start with Windows" : "Tempo startup with Windows disabled"), false);
            }
            else
            {
                ChkStartWithWindows.IsChecked = !enable;
                ShowToast(LocalizationManager.CurrentLanguage == "ar" ? "تعذر تغيير إعداد بدء التشغيل" : "Failed to update startup setting", true);
            }
        }

        private async void BtnMeasureBoot_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn != null) btn.IsEnabled = false;
            try
            {
                await CleanViewModel.MeasureBootAsync();
                SyncBootUiFromViewModel();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnMeasureBoot", ex);
                ShowToast(LocalizationManager.CurrentLanguage == "ar" ? "تعذر قياس أثر الإقلاع من سجلات النظام" : "Failed to measure boot impact from system logs", true);
            }
            finally
            {
                if (btn != null) btn.IsEnabled = CleanViewModel.CanMeasureBoot;
            }
        }

        private async void BtnDisableStartupApp_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn) return;

            if (btn.DataContext is StartupEntryModel entry)
            {
                btn.IsEnabled = false;
                try
                {
                    await CleanViewModel.ToggleStartupEntryAsync(entry);
                    SyncBootUiFromViewModel();
                    _ = RefreshHomeHistoryCountAsync();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    LogError("BtnDisableStartupApp", ex);
                    ShowToast(LocalizationManager.CurrentLanguage == "ar" ? "تعذر تحديث حالة بدء التشغيل." : "Unable to update startup entry.", true);
                }
                finally
                {
                    btn.IsEnabled = entry.CanToggle;
                }
                return;
            }

            if (btn.DataContext is StartupAppItem legacy)
            {
                var mapped = StartupEntryModel.FromStartupAppItem(legacy, ShellViewModel.IsPortableMode);
                await CleanViewModel.ToggleStartupEntryAsync(mapped);
                LoadStartupApps();
                _ = RefreshHomeHistoryCountAsync();
            }
        }

        private async void BtnUndoStartupLast_Click(object sender, RoutedEventArgs e)
        {
            if (BtnUndoStartupLast != null) BtnUndoStartupLast.IsEnabled = false;
            try
            {
                await CleanViewModel.UndoLastStartupToggleAsync();
                SyncBootUiFromViewModel();
                _ = RefreshHomeHistoryCountAsync();
                _ = RefreshTuneHistorySummaryAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnUndoStartupLast", ex);
            }
            finally
            {
                if (BtnUndoStartupLast != null) BtnUndoStartupLast.IsEnabled = true;
            }
        }

        private async void BtnRestoreAllStartup_Click(object sender, RoutedEventArgs e)
        {
            if (BtnRestoreAllStartup != null) BtnRestoreAllStartup.IsEnabled = false;
            try
            {
                await CleanViewModel.RestoreAllStartupAsync();
                SyncBootUiFromViewModel();
                _ = RefreshHomeHistoryCountAsync();
                _ = RefreshTuneHistorySummaryAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnRestoreAllStartup", ex);
            }
            finally
            {
                if (BtnRestoreAllStartup != null) BtnRestoreAllStartup.IsEnabled = true;
            }
        }

        private async void BtnCreateRestorePoint_Click(object sender, RoutedEventArgs e)
        {
            if (BtnCreateRestorePoint != null) BtnCreateRestorePoint.IsEnabled = false;
            try
            {
                await CleanViewModel.CreateRestorePointAsync();
                SyncCleanUiFromViewModel();
                _ = RefreshHomeHistoryCountAsync();
                _ = RefreshTuneHistorySummaryAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnCreateRestorePoint", ex);
                ShowToast(LocalizationManager.CurrentLanguage == "ar" ? "تعذر إنشاء نقطة الاستعادة." : "Restore point creation failed.", true);
            }
            finally
            {
                if (BtnCreateRestorePoint != null) BtnCreateRestorePoint.IsEnabled = CleanViewModel.CanCreateRestorePoint;
            }
        }

        private void ChkAutoRestorePoint_Click(object sender, RoutedEventArgs e)
        {
            if (ChkAutoRestorePoint == null) return;
            if (CleanViewModel.IsPortableMode)
            {
                ChkAutoRestorePoint.IsChecked = false;
                CleanViewModel.IsRestorePointEnabled = false;
                ShowToast(CleanViewModel.PortableNoticeText, true);
                return;
            }
            CleanViewModel.IsRestorePointEnabled = ChkAutoRestorePoint.IsChecked == true;
        }

        #endregion

        #region Cleanup Handlers & Recommendations

        public async void BtnHeroOptimize_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn != null)
            {
                btn.IsEnabled = false;
                ButtonProgress.SetIsSuccess(btn, false);
                ButtonProgress.SetIsRunning(btn, true);
            }

            try
            {
                bool executed = await HomeViewModel.RunSmartCareAsync();
                SyncHomeUndoUi();
                if (btn != null)
                {
                    ButtonProgress.SetIsRunning(btn, false);
                    ButtonProgress.SetIsSuccess(btn, executed);
                }

                if (executed)
                {
                    TxtRecTempSize.Text = HomeViewModel.TempSizeText;
                    TxtRecHistoryCount.Text = HomeViewModel.HistoryCountText;
                    FetchTelemetryAsync();
                    LoadStorageDrivesFast();
                    LoadRecycleBinInfo();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnHeroOptimize", ex);
                ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تعذر إكمال التسريع. تم تسجيل الخطأ." : "Optimization failed. The error was logged.", true);
            }
            finally
            {
                if (btn != null)
                {
                    ButtonProgress.SetIsRunning(btn, false);
                    btn.IsEnabled = true;
                }
            }
        }

        private async void BtnSmartCareUndo_Click(object sender, RoutedEventArgs e)
        {
            if (BtnSmartCareUndo != null) BtnSmartCareUndo.IsEnabled = false;
            try
            {
                await HomeViewModel.UndoLastSmartCareAsync();
                SyncHomeUndoUi();
                if (TxtRecHistoryCount != null) TxtRecHistoryCount.Text = HomeViewModel.HistoryCountText;
                _ = RefreshTuneHistorySummaryAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnSmartCareUndo", ex);
                ShowToast(LocalizationManager.GetString("HomeUndoFailedToast", "Could not restore previous state."), true);
            }
            finally
            {
                if (BtnSmartCareUndo != null) BtnSmartCareUndo.IsEnabled = true;
            }
        }

        private async void BtnApplyTempClean_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn != null)
            {
                btn.IsEnabled = false;
                ButtonProgress.SetIsSuccess(btn, false);
                ButtonProgress.SetIsRunning(btn, true);
            }
            try
            {
                bool cleaned = await HomeViewModel.RunQuickTempCleanAsync();
                if (btn != null)
                {
                    ButtonProgress.SetIsRunning(btn, false);
                    ButtonProgress.SetIsSuccess(btn, cleaned);
                }
                if (cleaned)
                {
                    TxtRecTempSize.Text = HomeViewModel.TempSizeText;
                    LoadStorageDrivesFast();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnApplyTempClean", ex);
                ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تعذر إكمال التنظيف. تم تسجيل الخطأ." : "Quick clean failed. The error was logged.", true);
            }
            finally
            {
                if (btn != null)
                {
                    ButtonProgress.SetIsRunning(btn, false);
                    btn.IsEnabled = true;
                }
            }
        }

        private void BtnApplyStartup_Click(object sender, RoutedEventArgs e)
        {
            HomeViewModel.NavigateToStartup();
        }

        private async void BtnApplyRecycleBin_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn != null) btn.IsEnabled = false;
            try
            {
                bool ok = await HomeViewModel.RunEmptyRecycleBinAsync();
                if (ok)
                {
                    LoadRecycleBinInfo();
                    _ = RefreshHomeHistoryCountAsync();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnApplyRecycleBin", ex);
                ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تعذر تفريغ سلة المحذوفات. تم تسجيل الخطأ." : "Emptying the Recycle Bin failed. The error was logged.", true);
            }
            finally
            {
                if (btn != null) btn.IsEnabled = true;
            }
        }

        private void BtnApplyHistory_Click(object sender, RoutedEventArgs e)
        {
            HomeViewModel.NavigateToHistory();
        }

        private void SyncHomeUndoUi()
        {
            if (PanelSmartCareUndo == null || TxtSmartCareUndoSummary == null || BtnSmartCareUndo == null)
                return;

            if (string.IsNullOrWhiteSpace(HomeViewModel.UndoSummaryText))
            {
                PanelSmartCareUndo.Visibility = Visibility.Collapsed;
                return;
            }

            TxtSmartCareUndoSummary.Text = HomeViewModel.UndoSummaryText;
            BtnSmartCareUndo.Visibility = HomeViewModel.CanUndo ? Visibility.Visible : Visibility.Collapsed;
            PanelSmartCareUndo.Visibility = Visibility.Visible;
        }

        private async Task RefreshHomeHistoryCountAsync()
        {
            try
            {
                var history = await _transactionEngine.GetHistoryAsync();
                if (_isClosed) return;
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_isClosed) return;
                    HomeViewModel.UpdateHistoryCount(history.Count);
                    if (TxtRecHistoryCount != null) TxtRecHistoryCount.Text = HomeViewModel.HistoryCountText;
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("RefreshHomeHistoryCount", ex);
            }
        }

        private sealed class WindowHomeCleanupAdapter : IHomeCleanupAdapter
        {
            private readonly MainWindow _window;
            public WindowHomeCleanupAdapter(MainWindow window) => _window = window;

            public async Task<HomeSmartCareExecutionResult> ExecuteSmartCareAsync(
                bool isPortableMode,
                OperationPreview approvedPreview,
                CancellationToken ct = default)
            {
                return await Task.Run(async () =>
                {
                    var ram = _window._cleanupService.TurboRamBoost();
                    // Portable Mode Fail-Closed: NEVER pass elevateIfNeeded=true in Portable mode
                    var temp = _window._cleanupService.QuickCleanTemp(elevateIfNeeded: false);
                    await Task.Delay(250, ct);
                    return new HomeSmartCareExecutionResult(
                        RamFreedMb: ram.ReclaimedMb,
                        TempFreedMb: temp.ReclaimedMb,
                        DeletedTempFiles: temp.DeletedFilesCount,
                        SkippedElevatedScope: isPortableMode,
                        UsedElevation: false,
                        RecordedTransactions: Array.Empty<TransactionRecord>(),
                        Warning: temp.Warning);
                }, ct);
            }

            public Task<CleanupResult> ExecuteTempCleanAsync(
                bool isPortableMode,
                OperationPreview approvedPreview,
                CancellationToken ct = default)
                => Task.Run(() => _window._cleanupService.QuickCleanTemp(elevateIfNeeded: false), ct);

            public Task<CleanupResult> ExecuteRecycleBinEmptyAsync(
                OperationPreview approvedPreview,
                CancellationToken ct = default)
                => Task.Run(() => _window._cleanupService.EmptyRecycleBin(), ct);
        }

        private sealed class WindowHomePreviewHost : IHomePreviewHost
        {
            private readonly MainWindow _window;
            public WindowHomePreviewHost(MainWindow window) => _window = window;

            public Task<bool> ShowPreviewAsync(
                OperationPreview preview,
                string title,
                string badgeText,
                string summaryBody,
                bool isWarning)
                => _window.ShowPreviewModalAsync(title, badgeText, summaryBody, isWarning, preview.Token?.Sha256Hash);
        }

        private sealed class WindowCleanPreviewHost : ICleanPreviewHost
        {
            private readonly MainWindow _window;
            public WindowCleanPreviewHost(MainWindow window) => _window = window;

            public Task<bool> ShowPreviewAsync(
                OperationPreview preview,
                string title,
                string badgeText,
                string summaryBody,
                bool isWarning)
                => _window.ShowPreviewModalAsync(title, badgeText, summaryBody, isWarning, preview.Token?.Sha256Hash);
        }

        private sealed class WindowCleanOperationsAdapter : ICleanOperationsAdapter
        {
            private readonly MainWindow _window;
            public WindowCleanOperationsAdapter(MainWindow window) => _window = window;

            public Task<CleanScanBreakdown> ScanAsync(bool isPortableMode, CancellationToken ct = default)
                => Task.Run(() =>
                {
                    var s = _window._cleanupService.ScanCleanTargets(isPortableMode);
                    return new CleanScanBreakdown(
                        s.UserTempBytes, s.UserTempFiles,
                        s.WindowsUpdateBytes, s.WindowsUpdateFiles,
                        s.BrowserCacheBytes, s.BrowserCacheFiles,
                        s.RecycleBinBytes, s.RecycleBinItems,
                        s.DevCacheBytes, s.DevCacheFiles);
                }, ct);

            public Task<CleanupResult> CleanUserTempAsync(OperationPreview approvedPreview, CancellationToken ct = default)
                => Task.Run(() => _window._cleanupService.CleanUserTempOnly(), ct);

            public async Task<CleanElevatedResult> CleanSystemCategoryAsync(
                string category,
                OperationPreview approvedPreview,
                bool requestRestorePoint,
                CancellationToken ct = default)
            {
                var parameters = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["category"] = JsonDocument.Parse(JsonSerializer.Serialize(category)).RootElement.Clone(),
                    ["cutoffHours"] = JsonDocument.Parse("24").RootElement.Clone(),
                    ["scannedAtUtc"] = JsonDocument.Parse(JsonSerializer.Serialize(DateTimeOffset.UtcNow.ToString("O"))).RootElement.Clone()
                };
                var step = new BatchStep(
                    "s1",
                    BatchActionAllowlist.CleanSystemPurgeActionId,
                    "clean:" + category,
                    new StateValue.Missing(),
                    parameters);

                var outcome = await _window._batchElevationClient.ExecuteAsync(
                    Guid.NewGuid(),
                    new[] { step },
                    requestRestorePoint,
                    "TxCleanSystemCategory",
                    ct);

                if (outcome.Status == BatchLaunchStatus.Cancelled)
                    return new CleanElevatedResult(false, BatchActionAllowlist.CleanSystemPurgeActionId, 0, 0,
                        LocalizationManager.CurrentLanguage == "ar" ? "تم إلغاء إذن المسؤول (UAC)." : "Administrator permission cancelled.");

                if (outcome.Status != BatchLaunchStatus.Completed || outcome.ExitCode != BatchElevatedRunner.ExitOk || outcome.Result == null)
                    return new CleanElevatedResult(false, BatchActionAllowlist.CleanSystemPurgeActionId, 0, 0,
                        outcome.Error ?? "Elevated system clean failed.");

                long freed = 0;
                int deleted = 0;
                var stepRes = outcome.Result.Steps.FirstOrDefault();
                if (stepRes?.After is StateValue.Text txt)
                {
                    ParseKeyValueSummary(txt.Value, out deleted, out freed);
                }

                string msg = LocalizationManager.CurrentLanguage == "ar"
                    ? $"تم تنظيف {deleted} ملف نظام (\u200E{Math.Round(freed / (1024.0 * 1024.0), 1):F1} MB\u200E)"
                    : $"Cleaned {deleted} system file(s) (\u200E{Math.Round(freed / (1024.0 * 1024.0), 1):F1} MB\u200E)";
                return new CleanElevatedResult(true, BatchActionAllowlist.CleanSystemPurgeActionId, freed, deleted, msg, outcome.Result.RestorePoint.Status);
            }

            public Task<CleanupResult> CleanBrowserCacheAsync(OperationPreview approvedPreview, CancellationToken ct = default)
                => Task.Run(() => _window._cleanupService.BrowserCacheFlush(), ct);

            public Task<CleanupResult> EmptyRecycleBinAsync(OperationPreview approvedPreview, CancellationToken ct = default)
                => Task.Run(() => _window._cleanupService.EmptyRecycleBin(), ct);

            public Task<CleanupResult> CleanDevCacheAsync(OperationPreview approvedPreview, CancellationToken ct = default)
                => Task.Run(() => _window._cleanupService.DevCachesFlush(), ct);

            public async Task<DismAnalyzeResult> AnalyzeDismAsync(OperationPreview approvedPreview, CancellationToken ct = default)
            {
                var step = new BatchStep(
                    "s1",
                    BatchActionAllowlist.CleanDismActionId,
                    "clean:dism-analyze",
                    new StateValue.Missing(),
                    new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                    {
                        ["mode"] = JsonDocument.Parse("\"analyze\"").RootElement.Clone()
                    });

                var outcome = await _window._batchElevationClient.ExecuteAsync(
                    Guid.NewGuid(),
                    new[] { step },
                    requestRestorePoint: false,
                    "TxDismAnalyze",
                    ct);

                if (outcome.Status == BatchLaunchStatus.Cancelled)
                    return new DismAnalyzeResult(false, 0, false,
                        LocalizationManager.CurrentLanguage == "ar" ? "تم إلغاء تحليل DISM." : "DISM analysis cancelled.");

                if (outcome.Status != BatchLaunchStatus.Completed || outcome.ExitCode != BatchElevatedRunner.ExitOk || outcome.Result == null)
                    return new DismAnalyzeResult(false, 0, false, outcome.Error ?? "DISM Analyze failed.");

                long reclaimable = 0;
                bool recommended = false;
                if (outcome.Result.Steps.FirstOrDefault()?.After is StateValue.Text txt)
                {
                    foreach (string part in txt.Value.Split(';'))
                    {
                        if (part.StartsWith("reclaimableBytes=", StringComparison.Ordinal))
                            long.TryParse(part.Substring("reclaimableBytes=".Length), out reclaimable);
                        else if (part.StartsWith("recommended=", StringComparison.Ordinal))
                            bool.TryParse(part.Substring("recommended=".Length), out recommended);
                    }
                }

                string msg = LocalizationManager.CurrentLanguage == "ar"
                    ? $"اكتمل تحليل DISM: {LocalizationManager.FormatMb(reclaimable / (1024.0 * 1024.0))} قابلة للاسترداد"
                    : $"DISM analysis complete: {LocalizationManager.FormatMb(reclaimable / (1024.0 * 1024.0))} reclaimable";
                return new DismAnalyzeResult(true, reclaimable, recommended, msg);
            }

            public async Task<DismCleanResult> CleanDismAsync(
                OperationPreview approvedPreview,
                bool requestRestorePoint,
                CancellationToken ct = default)
            {
                var step = new BatchStep(
                    "s1",
                    BatchActionAllowlist.CleanDismActionId,
                    "clean:dism-cleanup",
                    new StateValue.Missing(),
                    new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                    {
                        ["mode"] = JsonDocument.Parse("\"cleanup\"").RootElement.Clone()
                    });

                var outcome = await _window._batchElevationClient.ExecuteAsync(
                    Guid.NewGuid(),
                    new[] { step },
                    requestRestorePoint,
                    "TxDismCleanup",
                    ct);

                if (outcome.Status == BatchLaunchStatus.Cancelled)
                    return new DismCleanResult(false, 0,
                        LocalizationManager.CurrentLanguage == "ar" ? "تم إلغاء تنظيف DISM." : "DISM cleanup cancelled.");

                if (outcome.Status != BatchLaunchStatus.Completed || outcome.ExitCode != BatchElevatedRunner.ExitOk || outcome.Result == null)
                    return new DismCleanResult(false, 0, outcome.Error ?? "DISM cleanup failed.");

                string msg = LocalizationManager.CurrentLanguage == "ar"
                    ? "تم تنظيف مكونات WinSxS عبر DISM (/StartComponentCleanup)"
                    : "WinSxS component cleanup complete (/StartComponentCleanup)";
                return new DismCleanResult(true, approvedPreview.TotalBytes, msg, outcome.Result.RestorePoint.Status);
            }

            public Task<CleanupResult> OptimizeRamAsync(CancellationToken ct = default)
                => Task.Run(() => _window._cleanupService.TurboRamBoost(), ct);

            private static void ParseKeyValueSummary(string summary, out int deleted, out long bytes)
            {
                deleted = 0;
                bytes = 0;
                foreach (string part in summary.Split(';'))
                {
                    if (part.StartsWith("deleted=", StringComparison.Ordinal))
                        int.TryParse(part.Substring("deleted=".Length), out deleted);
                    else if (part.StartsWith("bytes=", StringComparison.Ordinal))
                        long.TryParse(part.Substring("bytes=".Length), out bytes);
                }
            }
        }

        private sealed class WindowRestorePointAdapter : IRestorePointAdapter
        {
            private readonly MainWindow _window;
            public WindowRestorePointAdapter(MainWindow window) => _window = window;

            public async Task<RestorePointActionResult> CreateRestorePointAsync(string descriptionKey, CancellationToken ct = default)
            {
                var res = await _window._restorePointGuard.ExecuteAndRecordAsync(
                    _window._batchElevationClient,
                    _window._transactionEngine,
                    Guid.NewGuid(),
                    descriptionKey,
                    ct);

                if (res.GuardStatus != RestorePointGuardStatus.Ready)
                    return new RestorePointActionResult(false, res.GuardStatus, null, res.BlockReason ?? "Restore point unavailable.");

                if (res.LaunchOutcome?.Status == BatchLaunchStatus.Cancelled)
                    return new RestorePointActionResult(false, res.GuardStatus, null,
                        LocalizationManager.CurrentLanguage == "ar" ? "تم إلغاء إنشاء نقطة الاستعادة." : "Restore point creation cancelled.");

                bool ok = res.LaunchOutcome?.Status == BatchLaunchStatus.Completed
                    && res.LaunchOutcome.ExitCode == BatchElevatedRunner.ExitOk;
                long? seq = res.LedgerRecord?.Record?.Metadata != null
                    && res.LedgerRecord.Record.Metadata.TryGetValue("sequenceNumber", out string? seqText)
                    && long.TryParse(seqText, out long parsed)
                        ? parsed
                        : null;

                string msg = ok
                    ? (LocalizationManager.CurrentLanguage == "ar"
                        ? "تم إنشاء نقطة استعادة ويندوز بنجاح"
                        : "Windows Restore Point created")
                    : (res.BlockReason ?? res.LedgerRecord?.Reason ?? "Restore point creation failed.");
                return new RestorePointActionResult(ok, res.GuardStatus, seq, msg);
            }
        }

        private sealed class WindowBootStartupAdapter : IBootStartupAdapter
        {
            private readonly MainWindow _window;
            public WindowBootStartupAdapter(MainWindow window) => _window = window;

            public Task<BootAndStartupSnapshot> LoadBootAndStartupAsync(CancellationToken ct = default)
                => Task.Run(() =>
                {
                    var items = _window._hardwareMonitor.GetAllStartupEntries();
                    var boot = _window._hardwareMonitor.GetBootPerformanceInfo(items);
                    bool portable = _window.ShellViewModel.IsPortableMode;
                    var models = items.Select(i => StartupEntryModel.FromStartupAppItem(i, portable)).ToList();
                    return new BootAndStartupSnapshot(boot, models);
                }, ct);

            public Task<BootMeasureResult> MeasureBootAsync(CancellationToken ct = default)
                => Task.Run(() => _window._hardwareMonitor.MeasureBootPerformanceElevated(), ct);

            public async Task<StartupToggleOutcome> ToggleStartupItemAsync(
                StartupEntryModel item,
                bool targetEnabled,
                OperationPreview approvedPreview,
                bool isPortableMode,
                bool requestRestorePoint,
                CancellationToken ct = default)
            {
                bool isAr = LocalizationManager.CurrentLanguage == "ar";
                if (item.IsLockedProtected || item.IsSystemManaged)
                    return new StartupToggleOutcome(false, null, "Protected by HardcodedRedList.");

                if (item.IsUserScope)
                {
                    string subKey = item.Source == StartupEntrySource.StartupFolderUser
                        ? @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder"
                        : (item.View == RegistryView.Registry32
                            ? ElevatedHelperValidation.ApprovedRun32SubKey
                            : ElevatedHelperValidation.ApprovedRunSubKey);

                    StateValue before = item.CurrentStateValue;
                    byte[] nextBytes = HardwareMonitorService.BuildApprovedBytes(item.OriginalApprovedBytes, targetEnabled);
                    if (!HardwareMonitorService.SetHkcuStartupApproved(subKey, item.Name, nextBytes, out string? error))
                        return new StartupToggleOutcome(false, null, error ?? "Failed to update user startup state.");

                    item.OriginalApprovedBytes = nextBytes;
                    item.IsEnabled = targetEnabled;
                    item.Impact = targetEnabled ? StartupImpactLevel.Low : StartupImpactLevel.Disabled;
                    var after = new StateValue.Binary(Convert.ToBase64String(nextBytes));
                    item.CurrentStateValue = after;

                    var tx = new TransactionRecord(
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        DateTimeOffset.UtcNow,
                        "boot.startup",
                        item.TargetId,
                        item.AllowlistActionId,
                        "CleanStartupToggleTitle",
                        before,
                        after,
                        IsReversible: true,
                        TransactionRecordStatus.Applied,
                        Metadata: item.BuildTransactionMetadata());

                    return new StartupToggleOutcome(true, tx,
                        isAr ? $"تم {(targetEnabled ? "تفعيل" : "تعطيل")} {item.DisplayName}" : $"{item.DisplayName} {(targetEnabled ? "enabled" : "disabled")}");
                }

                if (isPortableMode)
                    return new StartupToggleOutcome(false, null, "Machine-wide startup changes are disabled in Portable mode.");

                BatchStep step = BuildElevatedStartupStep(item, targetEnabled);
                var outcome = await _window._batchElevationClient.ExecuteAsync(
                    Guid.NewGuid(),
                    new[] { step },
                    requestRestorePoint,
                    "TxBootStartupToggle",
                    ct);

                if (outcome.Status == BatchLaunchStatus.Cancelled)
                    return new StartupToggleOutcome(false, null, isAr ? "تم إلغاء إذن المسؤول (UAC)." : "Administrator permission cancelled.");

                if (outcome.Status != BatchLaunchStatus.Completed || outcome.ExitCode != BatchElevatedRunner.ExitOk || outcome.Result == null)
                    return new StartupToggleOutcome(false, null, outcome.Error ?? "Elevated startup toggle failed.");

                var stepResult = outcome.Result.Steps.FirstOrDefault();
                StateValue exactBefore = stepResult?.Before ?? item.CurrentStateValue;
                StateValue exactAfter = stepResult?.After ?? item.CurrentStateValue;

                if (exactAfter is StateValue.Binary binAfter)
                    item.OriginalApprovedBytes = Convert.FromBase64String(binAfter.Base64);
                item.IsEnabled = targetEnabled;
                item.Impact = targetEnabled ? StartupImpactLevel.Low : StartupImpactLevel.Disabled;
                item.CurrentStateValue = exactAfter;

                var elevatedTx = new TransactionRecord(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    DateTimeOffset.UtcNow,
                    "boot.startup",
                    item.TargetId,
                    item.AllowlistActionId,
                    "CleanStartupToggleTitle",
                    exactBefore,
                    exactAfter,
                    IsReversible: true,
                    TransactionRecordStatus.Applied,
                    Metadata: item.BuildTransactionMetadata());

                return new StartupToggleOutcome(true, elevatedTx,
                    isAr ? $"تم {(targetEnabled ? "تفعيل" : "تعطيل")} {item.DisplayName}" : $"{item.DisplayName} {(targetEnabled ? "enabled" : "disabled")}");
            }

            private static BatchStep BuildElevatedStartupStep(StartupEntryModel item, bool targetEnabled)
            {
                if (item.Source == StartupEntrySource.ScheduledTask)
                {
                    return new BatchStep(
                        "s1",
                        BatchActionAllowlist.BootScheduledTaskActionId,
                        item.TargetId,
                        item.CurrentStateValue,
                        Params(("taskPath", item.TaskPath), ("enabled", targetEnabled)));
                }

                byte[] nextBytes = HardwareMonitorService.BuildApprovedBytes(item.OriginalApprovedBytes, targetEnabled);
                string base64 = Convert.ToBase64String(nextBytes);

                if (item.Source == StartupEntrySource.StartupFolderCommon)
                {
                    return new BatchStep(
                        "s1",
                        BatchActionAllowlist.BootStartupFolderActionId,
                        item.TargetId,
                        item.CurrentStateValue,
                        Params(("fileName", item.Name), ("approvedBytes", base64)));
                }

                string view = item.View == RegistryView.Registry32 ? "registry32" : "registry64";
                return new BatchStep(
                    "s1",
                    BatchActionAllowlist.BootRunApprovedActionId,
                    item.TargetId,
                    item.CurrentStateValue,
                    Params(("view", view), ("valueName", item.Name), ("approvedBytes", base64)));
            }

            private static IReadOnlyDictionary<string, JsonElement> Params(params (string Key, object? Value)[] entries)
            {
                var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var (key, value) in entries)
                    dict[key] = JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement.Clone();
                return dict;
            }
        }

        private sealed class WindowTunePreviewHost : ITunePreviewHost
        {
            private readonly MainWindow _window;
            public WindowTunePreviewHost(MainWindow window) => _window = window;

            public Task<bool> ConfirmPreviewAsync(
                string title,
                string badgeText,
                string summaryBody,
                OperationPreview preview,
                bool isWarning,
                CancellationToken ct = default)
                => _window.ShowPreviewModalAsync(title, badgeText, summaryBody, isWarning, preview.Token?.Sha256Hash);
        }

        private sealed class WindowTunePrivacyAdapter : ITunePrivacyAdapter
        {
            private readonly MainWindow _window;
            public WindowTunePrivacyAdapter(MainWindow window) => _window = window;

            public Task<IReadOnlyList<PrivacyTweakModel>> LoadPrivacyTweaksAsync(bool isPortableMode, CancellationToken ct = default)
                => Task.Run<IReadOnlyList<PrivacyTweakModel>>(() =>
                {
                    var defs = TuneViewModel.BuildDefaultPrivacyDefinitions();
                    var list = new List<PrivacyTweakModel>(defs.Count);
                    foreach (var def in defs)
                    {
                        var (enabled, state) = def.IsMachineScope
                            ? TuneSystemService.ReadHklmPrivacyState(def.TweakId)
                            : TuneSystemService.ReadHkcuPrivacyState(def.TweakId);
                        list.Add(def.ToModel(enabled, state, isPortableMode));
                    }
                    return list;
                }, ct);

            public async Task<TuneOperationOutcome> SetPrivacyBatchAsync(
                IReadOnlyList<PrivacyTweakModel> tweaks,
                bool enablePrivacy,
                OperationPreview approvedPreview,
                bool isPortableMode,
                CancellationToken ct = default)
            {
                bool isAr = LocalizationManager.CurrentLanguage == "ar";
                Guid batchGroupId = Guid.NewGuid();
                var recorded = new List<TransactionRecord>();

                foreach (var tweak in tweaks.Where(t => !t.IsMachineScope))
                {
                    var (_, beforeState) = await Task.Run(() => TuneSystemService.ReadHkcuPrivacyState(tweak.TweakId), ct);
                    StateValue afterState = await Task.Run(() => TuneSystemService.ApplyHkcuPrivacyTweak(tweak.TweakId, enablePrivacy), ct);
                    recorded.Add(new TransactionRecord(
                        Guid.NewGuid(),
                        batchGroupId,
                        DateTimeOffset.UtcNow,
                        "tune.privacy",
                        tweak.TweakId,
                        TuneConstants.PrivacyHkcuActionId,
                        tweak.DisplayTitle,
                        beforeState,
                        afterState,
                        IsReversible: true,
                        TransactionRecordStatus.Applied,
                        Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["tweakId"] = tweak.TweakId,
                            ["scope"] = "user"
                        }));
                }

                var machineTweaks = tweaks.Where(t => t.IsMachineScope).ToList();
                if (machineTweaks.Count > 0 && !isPortableMode)
                {
                    var steps = new List<BatchStep>(machineTweaks.Count);
                    for (int i = 0; i < machineTweaks.Count; i++)
                    {
                        var tweak = machineTweaks[i];
                        if (!TuneCatalog.SystemPrivacyTweaks.TryGetValue(tweak.TweakId, out var sysDef))
                            continue;
                        string mode = enablePrivacy ? "apply" : "restore";
                        string desiredState = enablePrivacy ? TuneCatalog.BuildApplyStateJson(sysDef) : TuneCatalog.MissingStateToken;
                        steps.Add(new BatchStep(
                            $"p{i + 1}",
                            BatchActionAllowlist.PrivacySystemTweakActionId,
                            tweak.TweakId,
                            tweak.CurrentState,
                            Params(("tweakId", tweak.TweakId), ("mode", mode), ("desiredState", desiredState))));
                    }

                    if (steps.Count > 0)
                    {
                        var outcome = await _window._batchElevationClient.ExecuteAsync(
                            batchGroupId,
                            steps,
                            requestRestorePoint: false,
                            restorePointDescriptionKey: "TxTunePrivacyBatch",
                            ct);

                        if (outcome.Status == BatchLaunchStatus.Completed && outcome.Result != null)
                        {
                            var byTarget = outcome.Result.Steps.ToDictionary(s => s.TargetId, StringComparer.Ordinal);
                            foreach (var tweak in machineTweaks)
                            {
                                if (!byTarget.TryGetValue(tweak.TweakId, out var stepRes) || stepRes.Status != BatchStepStatus.Applied)
                                    continue;
                                recorded.Add(new TransactionRecord(
                                    Guid.NewGuid(),
                                    batchGroupId,
                                    DateTimeOffset.UtcNow,
                                    "tune.privacy",
                                    tweak.TweakId,
                                    BatchActionAllowlist.PrivacySystemTweakActionId,
                                    tweak.DisplayTitle,
                                    stepRes.Before ?? tweak.CurrentState,
                                    stepRes.After ?? new StateValue.Missing(),
                                    IsReversible: true,
                                    TransactionRecordStatus.Applied,
                                    Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                                    {
                                        ["tweakId"] = tweak.TweakId,
                                        ["scope"] = "machine"
                                    }));
                            }
                        }
                    }
                }

                string msg = recorded.Count > 0
                    ? (isAr ? $"تم تطبيق {recorded.Count} مفتاح خصوصية وحفظ الحالة الأصلية." : $"Applied {recorded.Count} privacy control(s) with rollback saved.")
                    : (isAr ? "لم يتم تطبيق أي تعديل." : "No privacy changes applied.");
                return new TuneOperationOutcome(recorded.Count > 0, recorded, msg);
            }

            public async Task<TuneOperationOutcome> SetPrivacyTweakAsync(
                PrivacyTweakModel tweak,
                bool enablePrivacy,
                OperationPreview approvedPreview,
                bool isPortableMode,
                CancellationToken ct = default)
            {
                bool isAr = LocalizationManager.CurrentLanguage == "ar";
                if (!tweak.IsMachineScope)
                {
                    var (beforeEnabled, beforeState) = await Task.Run(() => TuneSystemService.ReadHkcuPrivacyState(tweak.TweakId), ct);
                    _ = beforeEnabled;
                    StateValue afterState = await Task.Run(() => TuneSystemService.ApplyHkcuPrivacyTweak(tweak.TweakId, enablePrivacy), ct);

                    var tx = new TransactionRecord(
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        DateTimeOffset.UtcNow,
                        "tune.privacy",
                        tweak.TweakId,
                        TuneConstants.PrivacyHkcuActionId,
                        tweak.DisplayTitle,
                        beforeState,
                        afterState,
                        IsReversible: true,
                        TransactionRecordStatus.Applied,
                        Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["tweakId"] = tweak.TweakId,
                            ["scope"] = "user"
                        });

                    string msg = isAr
                        ? $"تم تحديث {tweak.DisplayTitle} (نطاق المستخدم)"
                        : $"Updated {tweak.DisplayTitle} (HKCU)";
                    return new TuneOperationOutcome(true, new[] { tx }, msg);
                }

                if (isPortableMode)
                    return new TuneOperationOutcome(false, Array.Empty<TransactionRecord>(), "Disabled in Portable mode.");

                if (!TuneCatalog.SystemPrivacyTweaks.TryGetValue(tweak.TweakId, out var sysDef))
                    return new TuneOperationOutcome(false, Array.Empty<TransactionRecord>(), "Unknown system privacy tweak.");

                string mode = enablePrivacy ? "apply" : "restore";
                string desiredState = enablePrivacy
                    ? TuneCatalog.BuildApplyStateJson(sysDef)
                    : TuneCatalog.MissingStateToken;

                var step = new BatchStep(
                    "s1",
                    BatchActionAllowlist.PrivacySystemTweakActionId,
                    tweak.TweakId,
                    tweak.CurrentState,
                    Params(("tweakId", tweak.TweakId), ("mode", mode), ("desiredState", desiredState)));

                var outcome = await _window._batchElevationClient.ExecuteAsync(
                    Guid.NewGuid(),
                    new[] { step },
                    requestRestorePoint: false,
                    restorePointDescriptionKey: "TxTunePrivacy",
                    ct);

                if (outcome.Status == BatchLaunchStatus.Cancelled)
                    return new TuneOperationOutcome(false, Array.Empty<TransactionRecord>(),
                        isAr ? "تم إلغاء إذن المسؤول (UAC)." : "Administrator permission cancelled.");

                if (outcome.Status != BatchLaunchStatus.Completed || outcome.ExitCode != BatchElevatedRunner.ExitOk || outcome.Result == null)
                    return new TuneOperationOutcome(false, Array.Empty<TransactionRecord>(), outcome.Error ?? "Elevated privacy update failed.");

                var stepRes = outcome.Result.Steps.FirstOrDefault();
                StateValue exactBefore = stepRes?.Before ?? tweak.CurrentState;
                StateValue exactAfter = stepRes?.After ?? new StateValue.Missing();

                var sysTx = new TransactionRecord(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    DateTimeOffset.UtcNow,
                    "tune.privacy",
                    tweak.TweakId,
                    BatchActionAllowlist.PrivacySystemTweakActionId,
                    tweak.DisplayTitle,
                    exactBefore,
                    exactAfter,
                    IsReversible: true,
                    TransactionRecordStatus.Applied,
                    Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["tweakId"] = tweak.TweakId,
                        ["scope"] = "machine"
                    });

                string sysMsg = isAr
                    ? $"تم تطبيق {tweak.DisplayTitle} وحفظ الحالة الأصلية"
                    : $"Applied {tweak.DisplayTitle} with original state logged";
                return new TuneOperationOutcome(true, new[] { sysTx }, sysMsg);
            }

            private static IReadOnlyDictionary<string, JsonElement> Params(params (string Key, object? Value)[] entries)
            {
                var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var (key, value) in entries)
                    dict[key] = JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement.Clone();
                return dict;
            }
        }

        private sealed class WindowTuneServicesAdapter : ITuneServicesAdapter
        {
            private readonly MainWindow _window;
            public WindowTuneServicesAdapter(MainWindow window) => _window = window;

            public Task<IReadOnlyList<SafeServiceModel>> LoadServicesAsync(bool isPortableMode, CancellationToken ct = default)
                => Task.Run<IReadOnlyList<SafeServiceModel>>(() =>
                {
                    var list = new List<SafeServiceModel>(TuneCatalog.SafeServices.Count);
                    foreach (var item in TuneCatalog.SafeServices)
                    {
                        if (HardcodedRedList.IsCriticalService(item.ServiceName))
                            continue;
                        var live = TuneSystemService.ReadServiceLiveStatus(item.ServiceName);
                        list.Add(SafeServiceModel.Create(item, live.StartType, live.IsRunning, live.Exists, isPortableMode));
                    }
                    return list;
                }, ct);

            public async Task<TuneOperationOutcome> SetServiceManualAsync(
                SafeServiceModel service,
                OperationPreview approvedPreview,
                bool isPortableMode,
                CancellationToken ct = default)
            {
                bool isAr = LocalizationManager.CurrentLanguage == "ar";
                if (isPortableMode)
                    return new TuneOperationOutcome(false, Array.Empty<TransactionRecord>(), "Disabled in Portable mode.");

                if (HardcodedRedList.IsCriticalService(service.ServiceName)
                    || !TuneCatalog.IsCuratedSafeService(service.ServiceName))
                {
                    return new TuneOperationOutcome(false, Array.Empty<TransactionRecord>(), "Service is protected by HardcodedRedList.");
                }

                var step = new BatchStep(
                    "s1",
                    BatchActionAllowlist.ServiceStartupTypeActionId,
                    service.ServiceName,
                    new StateValue.Text(service.CurrentStartType),
                    Params(("serviceName", service.ServiceName), ("mode", "apply"), ("desiredState", "manual")));

                var outcome = await _window._batchElevationClient.ExecuteAsync(
                    Guid.NewGuid(),
                    new[] { step },
                    requestRestorePoint: false,
                    restorePointDescriptionKey: "TxTuneServiceManual",
                    ct);

                if (outcome.Status == BatchLaunchStatus.Cancelled)
                    return new TuneOperationOutcome(false, Array.Empty<TransactionRecord>(),
                        isAr ? "تم إلغاء إذن المسؤول (UAC)." : "Administrator permission cancelled.");

                if (outcome.Status != BatchLaunchStatus.Completed || outcome.ExitCode != BatchElevatedRunner.ExitOk || outcome.Result == null)
                    return new TuneOperationOutcome(false, Array.Empty<TransactionRecord>(), outcome.Error ?? "Failed to update service startup type.");

                var stepRes = outcome.Result.Steps.FirstOrDefault();
                StateValue exactBefore = stepRes?.Before ?? new StateValue.Text(service.CurrentStartType);
                StateValue exactAfter = stepRes?.After ?? new StateValue.Text("manual");

                var tx = new TransactionRecord(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    DateTimeOffset.UtcNow,
                    "tune.services",
                    service.ServiceName,
                    BatchActionAllowlist.ServiceStartupTypeActionId,
                    service.LocalizedTitle,
                    exactBefore,
                    exactAfter,
                    IsReversible: true,
                    TransactionRecordStatus.Applied,
                    Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["serviceName"] = service.ServiceName
                    });

                string msg = isAr
                    ? $"تم ضبط {service.ServiceName} على Manual (بدء عند الطلب)"
                    : $"Set {service.ServiceName} to Manual (on-demand)";
                return new TuneOperationOutcome(true, new[] { tx }, msg);
            }

            private static IReadOnlyDictionary<string, JsonElement> Params(params (string Key, object? Value)[] entries)
            {
                var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var (key, value) in entries)
                    dict[key] = JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement.Clone();
                return dict;
            }
        }

        private sealed class WindowTuneProfilesAdapter : ITuneProfilesAdapter
        {
            private readonly MainWindow _window;
            public WindowTuneProfilesAdapter(MainWindow window) => _window = window;

            public Task<ProfilesSnapshot> LoadProfilesSnapshotAsync(CancellationToken ct = default)
                => Task.Run(() =>
                {
                    var schemes = TuneSystemService.GetAvailablePowerSchemes(out Guid activeGuid);
                    var plans = schemes.Select(s => new PowerPlanModel(s.SchemeGuid, s.FriendlyName, s.IsActive)).ToList();
                    var vfx = TuneSystemService.ReadVisualEffectsSnapshot();
                    return new ProfilesSnapshot(plans, activeGuid, vfx.Preset, vfx.State);
                }, ct);

            public async Task<TuneOperationOutcome> SetPowerPlanAsync(
                PowerPlanModel targetPlan,
                OperationPreview approvedPreview,
                CancellationToken ct = default)
            {
                bool isAr = LocalizationManager.CurrentLanguage == "ar";
                Guid prevGuid = await Task.Run(() => TuneSystemService.GetActivePowerSchemeGuid(), ct);
                bool ok = await Task.Run(() => TuneSystemService.SetActivePowerScheme(targetPlan.SchemeGuid), ct);
                if (!ok)
                    return new TuneOperationOutcome(false, Array.Empty<TransactionRecord>(), "Failed to switch Windows Power Plan.");

                var tx = new TransactionRecord(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    DateTimeOffset.UtcNow,
                    "tune.profiles",
                    "active-powerplan",
                    TuneConstants.PowerPlanActionId,
                    targetPlan.FriendlyName,
                    new StateValue.Text(prevGuid.ToString("D")),
                    new StateValue.Text(targetPlan.SchemeGuid.ToString("D")),
                    IsReversible: true,
                    TransactionRecordStatus.Applied,
                    Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["schemeGuid"] = targetPlan.SchemeGuid.ToString("D")
                    });

                string msg = isAr
                    ? $"تم تفعيل خطة الطاقة: {targetPlan.FriendlyName}"
                    : $"Activated Power Plan: {targetPlan.FriendlyName}";
                return new TuneOperationOutcome(true, new[] { tx }, msg);
            }

            public async Task<TuneOperationOutcome> SetVisualEffectsAsync(
                VisualEffectsPreset preset,
                OperationPreview approvedPreview,
                CancellationToken ct = default)
            {
                bool isAr = LocalizationManager.CurrentLanguage == "ar";
                var beforeSnap = await Task.Run(() => TuneSystemService.ReadVisualEffectsSnapshot(), ct);
                StateValue afterState = await Task.Run(() => TuneSystemService.ApplyVisualEffectsPreset(preset), ct);

                var tx = new TransactionRecord(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    DateTimeOffset.UtcNow,
                    "tune.profiles",
                    "visual-fx",
                    TuneConstants.VisualFxActionId,
                    preset.ToString(),
                    beforeSnap.State,
                    afterState,
                    IsReversible: true,
                    TransactionRecordStatus.Applied);

                string msg = isAr
                    ? "تم تحديث المؤثرات البصرية وحفظ الحالة السابقة"
                    : "Visual Effects preset applied with previous state logged";
                return new TuneOperationOutcome(true, new[] { tx }, msg);
            }
        }

        private async void BtnPrivacyTweakToggle_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not CheckBox cb || cb.DataContext is not PrivacyTweakModel tweak)
                return;

            bool targetEnabled = !tweak.IsPrivacyEnabled;
            try
            {
                await TuneViewModel.TogglePrivacyTweakAsync(tweak, targetEnabled);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnPrivacyTweakToggle", ex);
            }
            finally
            {
                cb.IsChecked = tweak.IsPrivacyEnabled;
                SyncTuneUiFromViewModel();
            }
        }

        private async void BtnApplySafePrivacy_Click(object sender, RoutedEventArgs e)
        {
            BtnApplySafePrivacy.IsEnabled = false;
            try
            {
                await TuneViewModel.ApplyRecommendedPrivacyAsync();
                SyncTuneUiFromViewModel();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnApplySafePrivacy", ex);
            }
            finally
            {
                BtnApplySafePrivacy.IsEnabled = true;
            }
        }

        private async void BtnUndoPrivacyLast_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await TuneViewModel.UndoLastPrivacyAsync();
                SyncTuneUiFromViewModel();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnUndoPrivacyLast", ex);
            }
        }

        private async void BtnRestoreAllPrivacy_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await TuneViewModel.RestoreAllPrivacyAsync();
                SyncTuneUiFromViewModel();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnRestoreAllPrivacy", ex);
            }
        }

        private async void BtnRefreshServices_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await LoadTuneAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnRefreshServices", ex);
            }
        }

        private async void BtnSetServiceManual_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.DataContext is not SafeServiceModel svc)
                return;

            btn.IsEnabled = false;
            try
            {
                await TuneViewModel.SetServiceManualAsync(svc);
                SyncTuneUiFromViewModel();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnSetServiceManual", ex);
            }
            finally
            {
                btn.IsEnabled = svc.CanSetManual;
            }
        }

        private async void BtnRestoreService_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.DataContext is not SafeServiceModel svc)
                return;

            btn.IsEnabled = false;
            try
            {
                await TuneViewModel.RestoreServiceAsync(svc);
                SyncTuneUiFromViewModel();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnRestoreService", ex);
            }
            finally
            {
                btn.IsEnabled = svc.CanRestoreAction;
            }
        }

        private async void BtnSelectPowerPlan_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.DataContext is not PowerPlanModel plan)
                return;

            try
            {
                await TuneViewModel.SelectPowerPlanAsync(plan);
                SyncTuneUiFromViewModel();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnSelectPowerPlan", ex);
            }
        }

        private async void BtnSelectVisualPreset_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string raw)
                return;

            if (!Enum.TryParse<VisualEffectsPreset>(raw, ignoreCase: false, out var preset))
                return;

            try
            {
                await TuneViewModel.SelectVisualEffectsAsync(preset);
                SyncTuneUiFromViewModel();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnSelectVisualPreset", ex);
            }
        }

        private async void BtnUndoProfileLast_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await TuneViewModel.UndoLastProfileAsync();
                SyncTuneUiFromViewModel();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnUndoProfileLast", ex);
            }
        }

        private async void BtnScanAll_Click(object sender, RoutedEventArgs e)
        {
            BtnScanAll.IsEnabled = false;
            ButtonProgress.SetIsSuccess(BtnScanAll, false);
            ButtonProgress.SetIsRunning(BtnScanAll, true);
            try
            {
                bool ok = await CleanViewModel.ScanAllAsync();
                SyncCleanUiFromViewModel();
                ButtonProgress.SetIsRunning(BtnScanAll, false);
                ButtonProgress.SetIsSuccess(BtnScanAll, ok);
                if (ok)
                {
                    var summary = await Task.Run(() => _cleanupService.ScanCleanTargets(ShellViewModel.IsPortableMode));
                    _homeTempBytes = summary.UserTempBytes;
                    _homeTempItems = summary.UserTempFiles;
                    _homeRecycleBytes = summary.RecycleBinBytes;
                    _homeRecycleItems = summary.RecycleBinItems;
                    HomeViewModel.ApplyCounters(new HomeQuickActionCounters(
                        _homeTempBytes, _homeTempItems, _homeStartupEnabledCount,
                        _homeRecycleBytes, _homeRecycleItems, HomeViewModel.HistoryTransactionCount));
                    TxtRecTempSize.Text = HomeViewModel.TempSizeText;
                    TxtRecRecycleBinSize.Text = HomeViewModel.RecycleBinSizeText;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnScanAll", ex);
                ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تعذر إكمال الفحص. تم تسجيل الخطأ." : "Scan failed. The error was logged.", true);
            }
            finally
            {
                ButtonProgress.SetIsRunning(BtnScanAll, false);
                BtnScanAll.IsEnabled = true;
            }
        }

        private async void BtnQuickClean_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn != null) btn.IsEnabled = false;
            try
            {
                bool ok = await CleanViewModel.CleanTargetAsync(CleanTargetKind.TemporaryFiles);
                SyncCleanUiFromViewModel();
                if (ok)
                {
                    LoadRecycleBinInfo();
                    if (TxtRecTempSize != null) TxtRecTempSize.Text = HomeViewModel.TempSizeText;
                    _ = RefreshHomeHistoryCountAsync();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnQuickClean", ex);
                ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تعذر إكمال التنظيف. تم تسجيل الخطأ." : "Quick clean failed. The error was logged.", true);
            }
            finally
            {
                if (btn != null) btn.IsEnabled = true;
            }
        }

        private async void BtnCleanWu_Click(object sender, RoutedEventArgs e)
        {
            if (BtnCleanWu != null) BtnCleanWu.IsEnabled = false;
            try
            {
                await CleanViewModel.CleanTargetAsync(CleanTargetKind.WindowsUpdateCache);
                SyncCleanUiFromViewModel();
                _ = RefreshHomeHistoryCountAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnCleanWu", ex);
                ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تعذر تنظيف كاش التحديثات." : "Windows Update cache clean failed.", true);
            }
            finally
            {
                if (BtnCleanWu != null) BtnCleanWu.IsEnabled = CleanViewModel.CanCleanWindowsUpdate;
            }
        }

        private async void BtnEmptyRecycleBin_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn != null) btn.IsEnabled = false;
            try
            {
                if (!CleanViewModel.HasScanned)
                {
                    await CleanViewModel.ScanAllAsync();
                }
                bool ok = await CleanViewModel.CleanTargetAsync(CleanTargetKind.RecycleBin);
                SyncCleanUiFromViewModel();
                if (ok)
                {
                    LoadRecycleBinInfo();
                    _ = RefreshHomeHistoryCountAsync();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnEmptyRecycleBin", ex);
                ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تعذر تفريغ سلة المحذوفات. تم تسجيل الخطأ." : "Emptying the Recycle Bin failed. The error was logged.", true);
            }
            finally
            {
                if (btn != null) btn.IsEnabled = true;
            }
        }

        private async void BtnBrowserClean_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn != null) btn.IsEnabled = false;
            try
            {
                await CleanViewModel.CleanTargetAsync(CleanTargetKind.BrowserCaches);
                SyncCleanUiFromViewModel();
                _ = RefreshHomeHistoryCountAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnBrowserClean", ex);
                ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تعذر تنظيف كاش المتصفح. تم تسجيل الخطأ." : "Browser cache clean failed. The error was logged.", true);
            }
            finally
            {
                if (btn != null) btn.IsEnabled = true;
            }
        }

        private async void BtnDevClean_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn != null) btn.IsEnabled = false;
            try
            {
                await CleanViewModel.CleanTargetAsync(CleanTargetKind.DeveloperCaches);
                SyncCleanUiFromViewModel();
                _ = RefreshHomeHistoryCountAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnDevClean", ex);
                ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تعذر تنظيف كاش المطورين. تم تسجيل الخطأ." : "Developer cache clean failed. The error was logged.", true);
            }
            finally
            {
                if (btn != null) btn.IsEnabled = true;
            }
        }

        private async void BtnDismAnalyze_Click(object sender, RoutedEventArgs e)
        {
            if (BtnDismAnalyze != null) BtnDismAnalyze.IsEnabled = false;
            try
            {
                await CleanViewModel.AnalyzeDismAsync();
                SyncCleanUiFromViewModel();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnDismAnalyze", ex);
                ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تعذر تحليل DISM." : "DISM analysis failed.", true);
            }
            finally
            {
                if (BtnDismAnalyze != null) BtnDismAnalyze.IsEnabled = CleanViewModel.CanAnalyzeDism;
                if (BtnDismClean != null) BtnDismClean.IsEnabled = CleanViewModel.CanCleanDism;
            }
        }

        private async void BtnDismClean_Click(object sender, RoutedEventArgs e)
        {
            if (BtnDismClean != null) BtnDismClean.IsEnabled = false;
            try
            {
                await CleanViewModel.CleanDismAsync();
                SyncCleanUiFromViewModel();
                _ = RefreshHomeHistoryCountAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnDismClean", ex);
                ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تعذر تنظيف DISM." : "DISM cleanup failed.", true);
            }
            finally
            {
                if (BtnDismClean != null) BtnDismClean.IsEnabled = CleanViewModel.CanCleanDism;
            }
        }

        private async void BtnCleanOptimizeRam_Click(object sender, RoutedEventArgs e)
        {
            if (BtnCleanOptimizeRam == null) return;
            BtnCleanOptimizeRam.IsEnabled = false;
            ButtonProgress.SetIsSuccess(BtnCleanOptimizeRam, false);
            ButtonProgress.SetIsRunning(BtnCleanOptimizeRam, true);
            try
            {
                bool ok = await CleanViewModel.OptimizeRamAsync();
                SyncCleanUiFromViewModel();
                ButtonProgress.SetIsRunning(BtnCleanOptimizeRam, false);
                ButtonProgress.SetIsSuccess(BtnCleanOptimizeRam, ok);
                FetchTelemetryAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnCleanOptimizeRam", ex);
                ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تعذر تحسين الذاكرة." : "RAM optimization failed.", true);
            }
            finally
            {
                ButtonProgress.SetIsRunning(BtnCleanOptimizeRam, false);
                BtnCleanOptimizeRam.IsEnabled = true;
            }
        }

        private async void BtnRunBenchmark_Click(object sender, RoutedEventArgs e)
        {
            if (HardwareViewModel == null) return;
            if (HardwareViewModel.IsBenchmarkRunning)
            {
                HardwareViewModel.CancelBenchmark();
                return;
            }

            if (BtnRunBenchmark != null)
            {
                BtnRunBenchmark.Content = HardwareViewModel.BenchmarkActionLabel;
            }
            if (BtnExportBenchmark != null) BtnExportBenchmark.IsEnabled = false;

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            timer.Tick += (_, _) => SyncHardwareBenchmarkUi();
            timer.Start();

            try
            {
                await HardwareViewModel.RunBenchmarkAsync();
            }
            finally
            {
                timer.Stop();
                SyncHardwareBenchmarkUi();
            }
        }

        private async void BtnExportBenchmark_Click(object sender, RoutedEventArgs e)
        {
            if (HardwareViewModel == null || !HardwareViewModel.HasBenchmarkResult)
                return;

            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = LocalizationManager.CurrentLanguage == "ar" ? "تصدير نتائج الاختبار (JSON)" : "Export Benchmark Results (JSON)",
                Filter = "JSON Files (*.json)|*.json",
                FileName = $"tempo-benchmark-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json",
                OverwritePrompt = true
            };

            if (dlg.ShowDialog(this) == true)
            {
                await HardwareViewModel.ExportBenchmarkToFileAsync(dlg.FileName);
                SyncHardwareBenchmarkUi();
            }
        }

        public void SyncHardwareUiFromViewModel()
        {
            SyncHardwareSpecsToUi();
            SyncHardwareBenchmarkUi();
            if (TxtStorageEmpty != null && HardwareViewModel != null)
                TxtStorageEmpty.Visibility = HardwareViewModel.StorageDrives.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SyncHardwareSpecsToUi()
        {
            if (HardwareViewModel == null) return;
            if (TxtDeviceModel != null) TxtDeviceModel.Text = HardwareViewModel.DeviceModel;
            if (PerfCpuInfo != null) PerfCpuInfo.Text = HardwareViewModel.CpuInfo;
            if (PerfGpuInfo != null) PerfGpuInfo.Text = HardwareViewModel.GpuInfo;
            if (RowVram != null && PerfVramInfo != null)
            {
                PerfVramInfo.Text = HardwareViewModel.VramInfo;
                RowVram.Visibility = HardwareViewModel.ShowVram ? Visibility.Visible : Visibility.Collapsed;
            }
            if (PerfRamSpecs != null) PerfRamSpecs.Text = HardwareViewModel.RamSpecs;
            if (PerfNetDown != null) PerfNetDown.Text = HardwareViewModel.NetDownText;
            if (PerfNetUp != null) PerfNetUp.Text = HardwareViewModel.NetUpText;
            if (PerfPingInfo != null) PerfPingInfo.Text = HardwareViewModel.PingInfo;
            if (PerfUptimeInfo != null) PerfUptimeInfo.Text = HardwareViewModel.UptimeInfo;
            if (PerfPowerInfo != null) PerfPowerInfo.Text = HardwareViewModel.PowerInfo;
        }

        private void SyncHardwareBenchmarkUi()
        {
            if (HardwareViewModel == null) return;
            if (BtnRunBenchmark != null) BtnRunBenchmark.Content = HardwareViewModel.BenchmarkActionLabel;
            if (BtnExportBenchmark != null) BtnExportBenchmark.IsEnabled = HardwareViewModel.HasBenchmarkResult && !HardwareViewModel.IsBenchmarkRunning;
            if (TxtBenchCpuVal != null) TxtBenchCpuVal.Text = HardwareViewModel.CpuBenchDisplay;
            if (TxtBenchCpuMs != null) TxtBenchCpuMs.Text = HardwareViewModel.CpuElapsedDisplay;
            if (TxtBenchRamVal != null) TxtBenchRamVal.Text = HardwareViewModel.RamBenchDisplay;
            if (TxtBenchRamMs != null) TxtBenchRamMs.Text = HardwareViewModel.RamElapsedDisplay;
            if (TxtBenchDiskReadVal != null) TxtBenchDiskReadVal.Text = $"R: {HardwareViewModel.DiskReadDisplay}";
            if (TxtBenchDiskWriteVal != null) TxtBenchDiskWriteVal.Text = $"W: {HardwareViewModel.DiskWriteDisplay}";
            if (TxtBenchStatus != null)
            {
                TxtBenchStatus.Text = string.IsNullOrWhiteSpace(HardwareViewModel.BenchmarkStatusText)
                    ? LocalizationManager.GetString("HardwareBenchDiskTempNote",
                        "Writes a 32 MB temp file in %TEMP% and always deletes it on finish, cancel, or error. JSON export contains zero PII.")
                    : HardwareViewModel.BenchmarkStatusText;
            }
        }

        private sealed class WindowHardwareSpecsProvider : IHardwareSpecsProvider
        {
            private readonly MainWindow _window;
            public WindowHardwareSpecsProvider(MainWindow window) => _window = window;
            public HardwareSpecsSnapshot GetSpecsSnapshot() => _window._latestHardwareSpecs ?? new HardwareSpecsSnapshot(
                "Windows PC", "CPU", 0, 0, null, "GPU", null, null, 0, 0, "RAM", "0.0KB/s", "0.0KB/s", -1, "—", "—");
        }

        private DispatcherTimer? _toastTimer;

        private void ShowToast(string message, bool isWarning = false)
        {
            try
            {
                // Never show toast popups or hide metrics when in Toolbar companion mode
                if (_currentView == AppViewMode.Toolbar)
                {
                    return;
                }

                string colorKey = isWarning ? "AmberBrush" : "GreenBrush";
                var brush = (SolidColorBrush)FindResource(colorKey);
                string iconData = isWarning
                    ? "M12,2 C6.48,2 2,6.48 2,12 C2,17.52 6.48,22 12,22 C17.52,22 22,17.52 22,12 C22,6.48 17.52,2 12,2 Z M13,17 L11,17 L11,15 L13,15 L13,17 Z M13,13 L11,13 L11,7 L13,7 L13,13 Z"
                    : "M12,2 C6.48,2 2,6.48 2,12 C2,17.52 6.48,22 12,22 C17.52,22 22,17.52 22,12 C22,6.48 17.52,2 12,2 Z M10,17 L5,12 L6.41,10.59 L10,14.17 L17.59,6.58 L19,8 L10,17 Z";

                _toastTimer?.Stop();

                ToastText.Text = message;
                ToastText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                ToastBanner.SetResourceReference(Border.BorderBrushProperty, colorKey);
                ToastBanner.SetResourceReference(Border.BackgroundProperty, "ToastBackgroundBrush");
                    if (ToastIcon != null)
                    {
                        ToastIcon.Fill = brush;
                        ToastIcon.Data = Geometry.Parse(iconData);
                    }
                    ToastBanner.Visibility = Visibility.Visible;

                    if (_toastTimer == null)
                    {
                        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
                        _toastTimer.Tick += (s, e) =>
                        {
                            _toastTimer.Stop();
                            if (ToastBanner != null) ToastBanner.Visibility = Visibility.Collapsed;
                        };
                    }
                    _toastTimer.Start();
            }
            catch (Exception ex)
            {
                LogError("ShowToast", ex);
            }
        }

        #endregion

        #region Toolbar Settings & Auto-Hide Peek

        public void BtnLaunchToolbar_Click(object sender, RoutedEventArgs e)
        {
            SettingsFeedbackViewModel.SetMiniBarEnabled(true);
            UpdateToolbarSettingsUI();
            ShowToolbarView();
            ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تم التبديل إلى الشريط المصغر" : "Switched to Mini Bar", false);
        }

        private void BtnToggleToolbar_Click(object sender, RoutedEventArgs e)
        {
            SettingsFeedbackViewModel.SetMiniBarEnabled(!_isToolbarEnabled);
            UpdateToolbarSettingsUI();
            ShowToast(_isToolbarEnabled ? ((LocalizationManager.CurrentLanguage == "ar") ? "تم تفعيل الشريط المصغر" : "Mini Bar enabled") : ((LocalizationManager.CurrentLanguage == "ar") ? "تم إيقاف الشريط المصغر" : "Mini Bar disabled"), false);
        }

        private void UpdateToolbarSettingsUI()
        {
            if (_isToolbarEnabled)
            {
                BtnToggleToolbar.Content = LocalizationManager.GetString("BtnStateEnabled", LocalizationManager.CurrentLanguage == "ar" ? "مفعّل" : "Enabled");
                BtnToggleToolbar.Foreground = (Brush)FindResource("GreenBrush");
                ToolbarPlacementPanel.Visibility = Visibility.Visible;
            }
            else
            {
                BtnToggleToolbar.Content = LocalizationManager.GetString("BtnStateDisabled", LocalizationManager.CurrentLanguage == "ar" ? "معطّل" : "Disabled");
                BtnToggleToolbar.Foreground = (Brush)FindResource("TextMutedBrush");
                ToolbarPlacementPanel.Visibility = Visibility.Collapsed;
            }

            var activeBorder = (Brush)FindResource("PrimaryBrush");
            var activeBg = (Brush)FindResource("PrimarySoftBrush");
            var normalBorder = (Brush)FindResource("BorderStrongBrush");
            var normalBg = (Brush)FindResource("ElevatedBackgroundBrush");
            var activeFg = (Brush)FindResource("PrimaryTextBrush");
            var normalFg = (Brush)FindResource("TextSecondaryBrush");

            if (BtnDockTop != null)
            {
                bool isTop = _toolbarDock == DockPosition.TopToolbar;
                BtnDockTop.BorderBrush = isTop ? activeBorder : normalBorder;
                BtnDockTop.Background = isTop ? activeBg : normalBg;
                BtnDockTop.Foreground = isTop ? activeFg : normalFg;
            }
            if (BtnDockSide != null)
            {
                bool isSide = _toolbarDock == DockPosition.Side;
                BtnDockSide.BorderBrush = isSide ? activeBorder : normalBorder;
                BtnDockSide.Background = isSide ? activeBg : normalBg;
                BtnDockSide.Foreground = isSide ? activeFg : normalFg;
            }
        }

        public async Task<bool> ShowPreviewModalAsync(string title, string badgeText, string contractDetails, bool isWarning = true, string? contractTokenHash = null)
        {
            if (_isClosed || PreviewModalOverlay == null)
            {
                return false;
            }

            _previewModalTcs?.TrySetResult(false);
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _previewModalTcs = tcs;

            if (TxtPreviewModalTitle != null) TxtPreviewModalTitle.Text = title;
            if (TxtPreviewModalBadge != null)
            {
                TxtPreviewModalBadge.Text = badgeText;
                TxtPreviewModalBadge.Foreground = (Brush)FindResource(isWarning ? "AmberBrush" : "GreenBrush");
            }
            if (BadgePreviewModal != null)
            {
                BadgePreviewModal.Background = (Brush)FindResource(isWarning ? "AmberSoftBrush" : "GreenSoftBrush");
                BadgePreviewModal.BorderBrush = (Brush)FindResource(isWarning ? "AmberBorderBrush" : "GreenBorderBrush");
            }
            if (TxtPreviewModalBody != null) TxtPreviewModalBody.Text = contractDetails;
            if (PanelPreviewContractToken != null && TxtPreviewContractToken != null)
            {
                if (!string.IsNullOrWhiteSpace(contractTokenHash))
                {
                    TxtPreviewContractToken.Text = contractTokenHash;
                    PanelPreviewContractToken.Visibility = Visibility.Visible;
                }
                else
                {
                    TxtPreviewContractToken.Text = string.Empty;
                    PanelPreviewContractToken.Visibility = Visibility.Collapsed;
                }
            }
            if (BtnPreviewModalConfirm != null)
            {
                BtnPreviewModalConfirm.Style = (Style)FindResource(isWarning ? "TempoAmberButton" : "TempoPrimaryButton");
            }

            PreviewModalOverlay.Visibility = Visibility.Visible;
            return await tcs.Task;
        }

        private void BtnPreviewModalCancel_Click(object sender, RoutedEventArgs e)
        {
            if (PreviewModalOverlay != null) PreviewModalOverlay.Visibility = Visibility.Collapsed;
            _previewModalTcs?.TrySetResult(false);
        }

        private void BtnPreviewModalConfirm_Click(object sender, RoutedEventArgs e)
        {
            if (PreviewModalOverlay != null) PreviewModalOverlay.Visibility = Visibility.Collapsed;
            _previewModalTcs?.TrySetResult(true);
        }

        private void SetDock_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string mode)
            {
                SettingsFeedbackViewModel.SetMiniBarDock((mode == "Side") ? MiniBarDockMode.Side : MiniBarDockMode.Top);

                UpdateToolbarSettingsUI();
                bool isAr = (LocalizationManager.CurrentLanguage == "ar");
                string posName = (_toolbarDock == DockPosition.Side)
                    ? (isAr ? "الجانب" : "Side of Screen")
                    : (isAr ? "أعلى الشاشة" : "Top of Screen");
                ShowToast(isAr ? $"تم ضبط موضع الشريط: {posName}" : $"Toolbar position set to: {posName}", false);

                if (_currentView == AppViewMode.Toolbar)
                {
                    ShowToolbarView();
                }
            }
        }

        private void TriggerToolbarBoostMotions()
        {
            try
            {
                // 1. Lightning Icon Rotation: Fast 720° spin with smooth quartic deceleration
                var rotAnim = new DoubleAnimation(0, 720, TimeSpan.FromMilliseconds(700))
                {
                    EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
                };

                // 2. Button Scale Punch: Elastic bounce from 1.0 -> 1.22 -> 1.0
                var scaleAnim = new DoubleAnimationUsingKeyFrames
                {
                    Duration = TimeSpan.FromMilliseconds(550)
                };
                scaleAnim.KeyFrames.Add(new SplineDoubleKeyFrame(1.22, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(160))));
                scaleAnim.KeyFrames.Add(new SplineDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(550)), new KeySpline(0.2, 0.8, 0.4, 1.0)));

                if (ToolbarBoostRotateH != null) ToolbarBoostRotateH.BeginAnimation(RotateTransform.AngleProperty, rotAnim);
                if (ToolbarBoostRotateV != null) ToolbarBoostRotateV.BeginAnimation(RotateTransform.AngleProperty, rotAnim);

                if (ToolbarBoostScaleH != null)
                {
                    ToolbarBoostScaleH.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
                    ToolbarBoostScaleH.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
                }
                if (ToolbarBoostScaleV != null)
                {
                    ToolbarBoostScaleV.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
                    ToolbarBoostScaleV.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
                }

                if (BtnToolbarBoostScaleH != null)
                {
                    BtnToolbarBoostScaleH.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
                    BtnToolbarBoostScaleH.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
                }
                if (BtnToolbarBoostScaleV != null)
                {
                    BtnToolbarBoostScaleV.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
                    BtnToolbarBoostScaleV.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
                }

                // 3. Toolbar Pod Border Ripple: Theme-aware emerald pulse across the border
                var borderFromColor = (TryFindResource("BorderStrongBrush") as SolidColorBrush)?.Color ?? Colors.Gray;
                var borderToColor = (TryFindResource("GreenBrush") as SolidColorBrush)?.Color ?? Colors.MediumSeaGreen;
                var borderAnim = new ColorAnimation
                {
                    From = borderFromColor,
                    To = borderToColor,
                    Duration = TimeSpan.FromMilliseconds(300),
                    AutoReverse = true,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };

                if (CompanionBarHorizontal != null && CompanionBarHorizontal.BorderBrush is SolidColorBrush hBrush)
                {
                    var animatedBrush = hBrush.Clone();
                    CompanionBarHorizontal.BorderBrush = animatedBrush;
                    animatedBrush.BeginAnimation(SolidColorBrush.ColorProperty, borderAnim);
                }
                if (CompanionBarVertical != null && CompanionBarVertical.BorderBrush is SolidColorBrush vBrush)
                {
                    var animatedBrush = vBrush.Clone();
                    CompanionBarVertical.BorderBrush = animatedBrush;
                    animatedBrush.BeginAnimation(SolidColorBrush.ColorProperty, borderAnim);
                }

                // 4. RAM Telemetry Pod: Soft shimmer text
                var textFade = new DoubleAnimation(1.0, 0.35, TimeSpan.FromMilliseconds(220))
                {
                    AutoReverse = true,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                if (BarRamTextH != null) BarRamTextH.BeginAnimation(OpacityProperty, textFade);
                if (BarRamTextV != null) BarRamTextV.BeginAnimation(OpacityProperty, textFade);

                // 5. Status Dot Pulse (Horizontal & Vertical)
                var dotAnim = new DoubleAnimation(1.0, 1.8, TimeSpan.FromMilliseconds(250))
                {
                    AutoReverse = true,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                if (ToolbarPulseScaleH != null)
                {
                    ToolbarPulseScaleH.BeginAnimation(ScaleTransform.ScaleXProperty, dotAnim);
                    ToolbarPulseScaleH.BeginAnimation(ScaleTransform.ScaleYProperty, dotAnim);
                }
                if (ToolbarPulseScaleV != null)
                {
                    ToolbarPulseScaleV.BeginAnimation(ScaleTransform.ScaleXProperty, dotAnim);
                    ToolbarPulseScaleV.BeginAnimation(ScaleTransform.ScaleYProperty, dotAnim);
                }
            }
            catch (Exception ex)
            {
                LogError("TriggerToolbarBoostMotions", ex);
            }
        }

        private void TriggerToolbarCompletionMotions()
        {
            try
            {
                // Soft fade in for live updated metrics
                var completionFade = new DoubleAnimation(0.4, 1.0, TimeSpan.FromMilliseconds(350))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                if (BarRamTextH != null) BarRamTextH.BeginAnimation(OpacityProperty, completionFade);
                if (BarRamTextV != null) BarRamTextV.BeginAnimation(OpacityProperty, completionFade);
                if (BarCpuTextH != null) BarCpuTextH.BeginAnimation(OpacityProperty, completionFade);
                if (BarCpuTextV != null) BarCpuTextV.BeginAnimation(OpacityProperty, completionFade);
            }
            catch (Exception ex)
            {
                LogError("TriggerToolbarCompletionMotions", ex);
            }
        }

        public void SetIslandExpanded(bool expand)
        {
            // Retained as empty no-op for backward compatibility
        }

        public async void BtnToolbarBoost_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn != null) btn.IsEnabled = false;

            // Theme-aware accent pulse on Floating Pill Glow
            if (ToolbarGlowH != null)
            {
                var accentColor = (TryFindResource("PrimaryBrush") as SolidColorBrush)?.Color ?? Colors.RoyalBlue;
                var flashAnim = new ColorAnimation(accentColor, TimeSpan.FromMilliseconds(180))
                {
                    AutoReverse = true,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                ToolbarGlowH.BeginAnimation(DropShadowEffect.ColorProperty, flashAnim);
            }

            // Trigger smooth, rich in-bar motions (no notification popups/banners)
            TriggerToolbarBoostMotions();

            try
            {
                await Task.Run(async () =>
                {
                    // Safe user-scope RAM trim only (zero UAC in Portable mode)
                    _cleanupService.TurboRamBoost();

                    // Allow 350ms for Windows Memory Manager to stabilize
                    await Task.Delay(350);
                });

                // Live update telemetry & counters without toast banners
                FetchTelemetryAsync();

                // Trigger completion ripple motion
                TriggerToolbarCompletionMotions();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnToolbarBoost", ex);
            }
            finally
            {
                if (btn != null) btn.IsEnabled = true;
            }
        }

        public void BtnToolbarPin_Click(object sender, RoutedEventArgs e)
        {
            _isPinned = !_isPinned;
            var pinBrush = _isPinned 
                ? (SolidColorBrush)FindResource("TealHealth") 
                : (SolidColorBrush)FindResource("TextSecondary");

            if (ToolbarPinIconH != null) ToolbarPinIconH.Fill = pinBrush;
            if (ToolbarPinIconV != null) ToolbarPinIconV.Fill = pinBrush;

            if (_isPinned)
            {
                _autoHideTimer.Stop();
                RevealFromPeek();
            }
            else
            {
                _autoHideTimer.Start();
            }
        }

        public void BtnToolbarClose_Click(object sender, RoutedEventArgs e)
        {
            _autoHideTimer?.Stop();
            this.BeginAnimation(LeftProperty, null);
            this.BeginAnimation(TopProperty, null);
            this.BeginAnimation(OpacityProperty, null);
            this.Hide();
            this.WindowState = WindowState.Normal;
        }

        private void CompanionBar_MouseEnter(object sender, MouseEventArgs e)
        {
            _autoHideTimer.Stop();
            if (_isPeeked) RevealFromPeek();
        }

        private void CompanionBar_MouseLeave(object sender, MouseEventArgs e)
        {
            if (_currentView == AppViewMode.Toolbar && !_isPinned && !_isPeeked)
            {
                _autoHideTimer.Stop();
                _autoHideTimer.Start();
            }
        }

        private void AutoHideTimer_Tick(object? sender, EventArgs e)
        {
            _autoHideTimer.Stop();
            if (_currentView == AppViewMode.Toolbar && !_isPeeked && !_isPinned)
            {
                PeekHide();
            }
        }

        public void PeekHide()
        {
            _isPeeked = true;
            var wa = GetCurrentMonitorWorkArea();

            if (_toolbarDock == DockPosition.Side)
            {
                // Slides right leaving 8px peeking
                var leftAnim = new DoubleAnimation(wa.right - 8, TimeSpan.FromMilliseconds(260))
                {
                    EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseInOut }
                };
                var opAnim = new DoubleAnimation(0.75, TimeSpan.FromMilliseconds(260));
                this.BeginAnimation(LeftProperty, leftAnim);
                this.BeginAnimation(OpacityProperty, opAnim);
            }
            else
            {
                // Slides top leaving 8px peeking
                var topAnim = new DoubleAnimation(wa.top - BarHeightH + 8, TimeSpan.FromMilliseconds(260))
                {
                    EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseInOut }
                };
                var opAnim = new DoubleAnimation(0.75, TimeSpan.FromMilliseconds(260));
                this.BeginAnimation(TopProperty, topAnim);
                this.BeginAnimation(OpacityProperty, opAnim);
            }
        }

        public void RevealFromPeek()
        {
            _isPeeked = false;
            var wa = GetCurrentMonitorWorkArea();

            if (_toolbarDock == DockPosition.Side)
            {
                var leftAnim = new DoubleAnimation(wa.right - BarWidthV - 4, TimeSpan.FromMilliseconds(240))
                {
                    EasingFunction = new BackEase { Amplitude = 0.25, EasingMode = EasingMode.EaseOut }
                };
                var opAnim = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180));
                this.BeginAnimation(LeftProperty, leftAnim);
                this.BeginAnimation(OpacityProperty, opAnim);
            }
            else
            {
                var topAnim = new DoubleAnimation(wa.top + 4, TimeSpan.FromMilliseconds(240))
                {
                    EasingFunction = new BackEase { Amplitude = 0.25, EasingMode = EasingMode.EaseOut }
                };
                var opAnim = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180));
                this.BeginAnimation(TopProperty, topAnim);
                this.BeginAnimation(OpacityProperty, opAnim);
            }
        }

        private void CompanionBar_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is DependencyObject dep)
            {
                DependencyObject? current = dep;
                while (current != null && current != CompanionBarHorizontal && current != CompanionBarVertical)
                {
                    if (current is Button) return;
                    current = VisualTreeHelper.GetParent(current);
                }
            }

            if (e.ChangedButton == MouseButton.Left)
            {
                _autoHideTimer.Stop();
                RevealFromPeek();
                this.Cursor = Cursors.SizeAll;

                try { this.DragMove(); } catch (InvalidOperationException) { }

                this.Cursor = Cursors.Arrow;

                var wa = GetCurrentMonitorWorkArea();
                if (this.Top < wa.top + 40)
                {
                    SettingsFeedbackViewModel.SetMiniBarDock(MiniBarDockMode.Top);
                    ShowToolbarView();
                }
                else if (this.Left + this.Width > wa.right - 50)
                {
                    SettingsFeedbackViewModel.SetMiniBarDock(MiniBarDockMode.Side);
                    ShowToolbarView();
                }
                else
                {
                    SaveSettings();
                }

                if (!_isPinned) _autoHideTimer.Start();
            }
        }

        #endregion

        #region System Tray & Persistence

        private void UpdateTrayMenu()
        {
            if (_trayIcon == null) return;
            bool isAr = (LocalizationManager.CurrentLanguage == "ar");
            var menu = new TrayContextMenuStrip();

            menu.Items.Add(isAr ? "فتح لوحة التحكم (Tempo)" : "Open Dashboard (Tempo)", null, (s, e) => {
                this.Show();
                this.WindowState = WindowState.Normal;
                ShowDashboardView();
                this.Activate();
            });
            menu.Items.Add(isAr ? "إظهار / إخفاء شريط سطح المكتب" : "Toggle Desktop Companion Toolbar", null, (s, e) => {
                if (_currentView == AppViewMode.Toolbar && this.IsVisible)
                {
                    BtnToolbarClose_Click(this, new RoutedEventArgs());
                }
                else
                {
                    ShowToolbarView();
                }
            });
            menu.Items.Add(new TrayToolStripSeparator());
            bool optimizing = _trayOptimizeCts != null;
            var optimizeItem = menu.Items.Add(
                optimizing
                    ? (isAr ? "جارٍ تحسين الذاكرة..." : "Optimizing RAM...")
                    : (isAr ? "تحسين الذاكرة الخاملة (Optimize RAM)" : "Optimize RAM Now"),
                null,
                async (s, e) => await OptimizeRamFromTrayAsync());
            optimizeItem.Enabled = !optimizing;
            menu.Items.Add(new TrayToolStripSeparator());
            menu.Items.Add(isAr ? "إغلاق التطبيق نهائياً" : "Exit Tempo", null, (s, e) => ExitApp());

            _trayIcon.Text = optimizing
                ? (isAr ? "Tempo - جارٍ تحسين الذاكرة..." : "Tempo - Optimizing RAM...")
                : (isAr ? "Tempo - تنظيف وتسريع الجهاز" : "Tempo Diagnostic & Optimizer");

            // Dispose the replaced menu instead of leaking a
            // ContextMenuStrip on every language/progress update.
            var oldMenu = _trayIcon.ContextMenuStrip;
            _trayIcon.ContextMenuStrip = menu;
            oldMenu?.Dispose();
        }

        private async Task OptimizeRamFromTrayAsync()
        {
            // Heavy work off the UI thread with progress state in the
            // tray menu/tooltip (P1 #9). Cancellation is honored
            // between stages (TurboRamBoost/QuickCleanTemp themselves
            // are not cancellable) and is triggered on app exit.
            if (_trayOptimizeCts != null)
            {
                ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تحسين الذاكرة جارٍ بالفعل..." : "RAM optimization is already running...", false);
                return;
            }

            var cts = new CancellationTokenSource();
            _trayOptimizeCts = cts;
            UpdateTrayMenu();

            try
            {
                var res = await Task.Run(() =>
                {
                    cts.Token.ThrowIfCancellationRequested();
                    var ramRes = _cleanupService.TurboRamBoost();
                    cts.Token.ThrowIfCancellationRequested();
                    _cleanupService.QuickCleanTemp();
                    return ramRes;
                }, cts.Token);

                ShowToast(res.Message, false);
                FetchTelemetryAsync();
            }
            catch (OperationCanceledException)
            {
                // Fast close cancels the tray work; do not toast or
                // touch the tray menu of a closed window.
                if (!_isClosed)
                    ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تم إلغاء تحسين الذاكرة." : "RAM optimization cancelled.", true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("TrayOptimizeRam", ex);
                ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تعذر تحسين الذاكرة. تم تسجيل الخطأ." : "RAM optimization failed. The error was logged.", true);
            }
            finally
            {
                _trayOptimizeCts = null;
                cts.Dispose();
                if (!_isClosed)
                    UpdateTrayMenu();
            }
        }

        private void InitSystemTray()
        {
            _trayIcon = new TrayNotifyIcon();

            string iconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app.ico");
            if (File.Exists(iconPath))
            {
                _trayIcon.Icon = new System.Drawing.Icon(iconPath);
            }
            else
            {
                _trayIcon.Icon = System.Drawing.SystemIcons.Application;
            }

            _trayIcon.Text = (LocalizationManager.CurrentLanguage == "ar") ? "Tempo - تنظيف وتسريع الجهاز" : "Tempo Diagnostic & Optimizer";
            _trayIcon.Visible = true;

            UpdateTrayMenu();
            _trayIcon.MouseClick += (s, e) =>
            {
                if (e.Button == TrayMouseButtons.Left)
                {
                    this.Show();
                    this.WindowState = WindowState.Normal;
                    ShowDashboardView();
                    this.Activate();
                }
            };
        }

        public string GetSettingsFilePath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string dir = Path.Combine(appData, "Tempo");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            return Path.Combine(dir, "settings.json");
        }

        public void LoadSettings()
        {
            try
            {
                string path = GetSettingsFilePath();
                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path);
                    var s = JsonSerializer.Deserialize<AppSettings>(json);
                    if (s != null)
                    {
                        _isToolbarEnabled = s.IsToolbarEnabled;
                        _toolbarDock = s.ToolbarDock;
                        _selectedLanguage = string.IsNullOrWhiteSpace(s.SelectedLanguage) ? "en" : s.SelectedLanguage;
                        _selectedTheme = string.Equals(s.SelectedTheme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or JsonException)
            {
                LogError("LoadSettings", ex);
            }

            _isToolbarEnabled = true;
            _toolbarDock = DockPosition.TopToolbar;
            _selectedTheme = "dark";
        }

        public void SaveSettings()
        {
            try
            {
                var s = new AppSettings
                {
                    IsToolbarEnabled = _isToolbarEnabled,
                    ToolbarDock = _toolbarDock,
                    SelectedLanguage = _selectedLanguage,
                    SelectedTheme = _selectedTheme
                };
                File.WriteAllText(GetSettingsFilePath(), JsonSerializer.Serialize(s));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or JsonException)
            {
                LogError("SaveSettings", ex);
            }
        }

        #endregion

        #region Auto-Update & Version Tracking

        private async Task CheckForUpdatesBackgroundAsync(bool force = false)
        {
            try
            {
                var update = await _updateService.CheckForUpdatesAsync(force).ConfigureAwait(false);
                await Dispatcher.InvokeAsync(() =>
                {
                    UpdateSettingsUiState(update, force);
                });
            }
            catch (Exception ex)
            {
                LogError("CheckForUpdatesBackground", ex);
            }
        }

        private void UpdateSettingsUiState(UpdateCheckResult result, bool isManualCheck)
        {
            TxtSettingsLastCheck.Text = (LocalizationManager.CurrentLanguage == "ar") ? $"آخر فحص: {DateTime.Now:HH:mm} ({DateTime.Now:yyyy/MM/dd})" : $"Last check: {DateTime.Now:HH:mm} ({DateTime.Now:MM/dd/yyyy})";

            if (result.Status == UpdateCheckStatus.UpdateAvailable && result.Info != null)
            {
                var update = result.Info;
                _availableUpdate = update;

                // Show Discord-Style Update Badge in Header
                BtnUpdateBadge.Visibility = Visibility.Visible;
                TxtUpdateBadgeText.Text = (LocalizationManager.CurrentLanguage == "ar") ? $"تحديث v{update.LatestVersion}" : $"Update v{update.LatestVersion}";

                // Show Companion Toolbar Update Indicators
                BtnToolbarUpdateH.Visibility = Visibility.Visible;
                BtnToolbarUpdateV.Visibility = Visibility.Visible;

                // Update Settings status badge
                TxtSettingsUpdateBadge.Text = (LocalizationManager.CurrentLanguage == "ar") ? $"يوجد تحديث v{update.LatestVersion}" : $"Update v{update.LatestVersion} Available";
                TxtSettingsUpdateBadge.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#10B981"));

                if (isManualCheck)
                {
                    ShowUpdateModal();
                }
            }
            else if (result.Status == UpdateCheckStatus.CheckFailed)
            {
                // Honest failure display (P2 #23): a network/parse failure
                // is not "you are up to date".
                if (isManualCheck)
                {
                    TxtSettingsUpdateBadge.Text = (LocalizationManager.CurrentLanguage == "ar") ? "فشل فحص التحديثات" : "Update check failed";
                    TxtSettingsUpdateBadge.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F59E0B"));
                    string msg = (LocalizationManager.CurrentLanguage == "ar")
                        ? $"تعذر التحقق من التحديثات. تحقق من اتصالك بالإنترنت وحاول مرة أخرى.\n{result.ErrorMessage}"
                        : $"Could not check for updates. Check your internet connection and try again.\n{result.ErrorMessage}";
                    string title = (LocalizationManager.CurrentLanguage == "ar") ? "التحقق من التحديثات" : "Check for Updates";
                    MessageBox.Show(msg, title, MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            else
            {
                if (isManualCheck)
                {
                    TxtSettingsUpdateBadge.Text = (LocalizationManager.CurrentLanguage == "ar") ? "أنت تستخدم أحدث إصدار" : "Up to date";
                    TxtSettingsUpdateBadge.Foreground = (Brush)FindResource("TealHealth");
                    string msg = (LocalizationManager.CurrentLanguage == "ar")
                        ? $"أنت تستخدم أحدث إصدار بالفعل من Tempo PC Optimizer (v{UpdateService.GetCurrentVersion()}).\nلا توجد تحديثات جديدة متاحة حالياً."
                        : $"You are already using the latest version of Tempo PC Optimizer (v{UpdateService.GetCurrentVersion()}).\nNo new updates available at this time.";
                    string title = (LocalizationManager.CurrentLanguage == "ar") ? "التحقق من التحديثات" : "Check for Updates";
                    MessageBox.Show(msg, title, MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
        }

        private void BtnUpdateBadge_Click(object sender, RoutedEventArgs e)
        {
            if (_availableUpdate != null)
            {
                ShowUpdateModal();
            }
        }


        private void ShowUpdateModal()
        {
            if (_availableUpdate == null) return;

            TxtModalVersionDiff.Text = $"v{_availableUpdate.CurrentVersion}  ➔  v{_availableUpdate.LatestVersion}";
            TxtModalReleaseNotes.Text = FormatReleaseHighlights(_availableUpdate.ReleaseNotes);

            PanelUpdateProgress.Visibility = Visibility.Collapsed;
            BorderUpdateError.Visibility = Visibility.Collapsed;
            PanelUpdateActions.IsEnabled = true;

            UpdateModalOverlay.Visibility = Visibility.Visible;
        }

        private static readonly Regex DenylistRegex = new(
            @"(\.exe\b|SHA-?256|https?://|runas|--set-approved|--measure-boot|--trim|--clean-system-temp|watchdog|AllowUnsafeBlocks|0x06|IsSafePath|\bUAC\b|\bTRIM\b|\bWCAG\b)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private enum UpdateCategory { Changes, Improvements, Fixes }

        private static bool IsWhatsNewSectionHeader(string line)
        {
            string lower = line.ToLowerInvariant();
            return lower.Contains("what's new") ||
                   lower.Contains("what is new") ||
                   lower.Contains("الجديد") ||
                   lower.Contains("highlights") ||
                   lower.Contains("changelog");
        }

        private static bool IsIgnoredSectionHeader(string line)
        {
            string lower = line.ToLowerInvariant();
            return lower.Contains("checksum") ||
                   lower.Contains("requirement") ||
                   lower.Contains("installation") ||
                   lower.Contains("sha256") ||
                   lower.Contains("security notes") ||
                   lower.Contains("download") ||
                   lower.Contains("virustotal");
        }

        private static UpdateCategory ClassifyBullet(string text)
        {
            string lower = text.ToLowerInvariant();

            // Fixes: fix/leak/crash/bug/issue/error/prevent/solve/إصلاح/معالجة/تسريب
            if (lower.Contains("fix") || lower.Contains("leak") || lower.Contains("crash") ||
                lower.Contains("bug") || lower.Contains("issue") || lower.Contains("error") ||
                lower.Contains("prevent") || lower.Contains("solve") ||
                lower.Contains("إصلاح") || lower.Contains("معالجة") || lower.Contains("تسريب"))
            {
                return UpdateCategory.Fixes;
            }

            // Improvements: improve/optimize/perf/speed/faster/enhanc/boost/polish/clean/تحسين/أداء/تسريع
            if (lower.Contains("improve") || lower.Contains("optimize") || lower.Contains("perf") ||
                lower.Contains("speed") || lower.Contains("faster") || lower.Contains("enhanc") ||
                lower.Contains("boost") || lower.Contains("polish") || lower.Contains("clean") ||
                lower.Contains("تحسين") || lower.Contains("أداء") || lower.Contains("تسريع"))
            {
                return UpdateCategory.Improvements;
            }

            // Changes: default + add/new/change/update/support/feature/إضافة/ميزة/تغيير
            return UpdateCategory.Changes;
        }

        internal static string FormatReleaseHighlights(string? rawNotes)
        {
            bool isAr = LocalizationManager.CurrentLanguage == "ar";
            if (string.IsNullOrWhiteSpace(rawNotes))
            {
                return isAr
                    ? "لا توجد ملاحظات إصدار متوفرة لهذا التحديث."
                    : "No release notes provided for this update.";
            }

            var lines = rawNotes.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                                .Select(l => l.Trim())
                                .Where(l => !string.IsNullOrWhiteSpace(l))
                                .ToList();

            bool hasWhatsNew = lines.Any(l => l.StartsWith("#") && IsWhatsNewSectionHeader(l));
            bool inTargetSection = !hasWhatsNew;

            var changesBucket = new List<string>();
            var improvementsBucket = new List<string>();
            var fixesBucket = new List<string>();

            foreach (var line in lines)
            {
                if (line.StartsWith("#"))
                {
                    if (IsWhatsNewSectionHeader(line))
                    {
                        inTargetSection = true;
                        continue;
                    }
                    else if (hasWhatsNew && inTargetSection)
                    {
                        inTargetSection = false;
                        continue;
                    }
                    else if (IsIgnoredSectionHeader(line))
                    {
                        inTargetSection = false;
                        continue;
                    }
                    else
                    {
                        continue;
                    }
                }

                if (!inTargetSection)
                    continue;

                // Skip divider lines or code blocks
                if (line.StartsWith("---") || line.StartsWith("===") || line.StartsWith("```"))
                    continue;

                // Skip technical hash / URL lines
                if (line.Contains("SHA256", StringComparison.OrdinalIgnoreCase) && (line.StartsWith("SHA256", StringComparison.OrdinalIgnoreCase) || line.Contains("SHA256:")))
                    continue;
                if (line.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    continue;

                string cleaned = line;
                // Strip existing bullet marks
                if (cleaned.StartsWith("* ") || cleaned.StartsWith("- ") || cleaned.StartsWith("• "))
                    cleaned = cleaned.Substring(2).Trim();
                else if (cleaned.Length > 2 && char.IsDigit(cleaned[0]) && cleaned[1] == '.')
                    cleaned = cleaned.Substring(2).Trim();
                else if (cleaned.Length > 3 && char.IsDigit(cleaned[0]) && char.IsDigit(cleaned[1]) && cleaned[2] == '.')
                    cleaned = cleaned.Substring(3).Trim();

                // Strip markdown formatting
                cleaned = cleaned.Replace("**", "").Replace("__", "");

                // Strip markdown links [Title](URL) -> Title
                cleaned = Regex.Replace(cleaned, @"\[([^\]]+)\]\([^\)]+\)", "$1");

                // Strip GitHub PR/commit references like (#12) or by @user
                cleaned = Regex.Replace(cleaned, @"\s*\(#[0-9]+\)", "");
                cleaned = Regex.Replace(cleaned, @"\s*by\s+@[a-zA-Z0-9_-]+", "");

                if (string.IsNullOrWhiteSpace(cleaned) || cleaned.Length < 4)
                    continue;

                var category = ClassifyBullet(cleaned);
                bool isDenylisted = DenylistRegex.IsMatch(cleaned);

                string bulletText;
                if (isDenylisted)
                {
                    bulletText = category switch
                    {
                        UpdateCategory.Fixes => LocalizationManager.GetString("UpdateVagueFix", isAr ? "تحسينات وإصلاحات عامة" : "General fixes and polish"),
                        UpdateCategory.Improvements => LocalizationManager.GetString("UpdateVagueImprovement", isAr ? "أداء أكثر ثباتا" : "More reliable performance"),
                        _ => LocalizationManager.GetString("UpdateVagueChange", isAr ? "استخدام يومي أكثر سلاسة" : "Smoother daily use")
                    };
                }
                else
                {
                    bulletText = cleaned;
                }

                var targetBucket = category switch
                {
                    UpdateCategory.Fixes => fixesBucket,
                    UpdateCategory.Improvements => improvementsBucket,
                    _ => changesBucket
                };

                if (!targetBucket.Any(b => string.Equals(b, bulletText, StringComparison.OrdinalIgnoreCase)))
                {
                    targetBucket.Add(bulletText);
                }
            }

            var changes = changesBucket.Take(2).ToList();
            var improvements = improvementsBucket.Take(2).ToList();
            var fixes = fixesBucket.Take(2).ToList();

            var sections = new List<string>();

            void AddSection(string headingKey, string fallbackEn, string fallbackAr, List<string> items)
            {
                if (items.Count == 0) return;
                string heading = LocalizationManager.GetString(headingKey, isAr ? fallbackAr : fallbackEn);
                string bullets = string.Join("\n", items.Select(item => $"• {item}"));
                sections.Add($"{heading}:\n{bullets}");
            }

            AddSection("UpdateGroupChanges", "Changes", "التغييرات", changes);
            AddSection("UpdateGroupImprovements", "Improvements", "التحسينات", improvements);
            AddSection("UpdateGroupFixes", "Fixes", "الإصلاحات", fixes);

            if (sections.Count == 0)
            {
                string snippet = rawNotes.Trim();
                if (snippet.Length > 200) snippet = snippet.Substring(0, 197) + "...";
                return isAr
                    ? $"لا توجد ملاحظات إصدار متوفرة.\n\n{snippet}"
                    : $"No release notes provided.\n\n{snippet}";
            }

            string tailText = LocalizationManager.GetString("BtnModalViewDetails", isAr ? "التفاصيل الكاملة على GitHub" : "Full details on GitHub");
            return string.Join("\n\n", sections) + $"\n\n{tailText}";
        }

        private void BtnCloseUpdateModal_Click(object sender, RoutedEventArgs e)
        {
            UpdateModalOverlay.Visibility = Visibility.Collapsed;
        }

        private void BtnModalRemindLater_Click(object sender, RoutedEventArgs e)
        {
            UpdateModalOverlay.Visibility = Visibility.Collapsed;
        }

        private void BtnModalSkipVersion_Click(object sender, RoutedEventArgs e)
        {
            if (_availableUpdate != null)
            {
                var settings = UpdateSettings.Load();
                settings.SkippedVersion = _availableUpdate.LatestVersion;
                settings.Save();

                // Hide badges
                BtnUpdateBadge.Visibility = Visibility.Collapsed;
                BtnToolbarUpdateH.Visibility = Visibility.Collapsed;
                BtnToolbarUpdateV.Visibility = Visibility.Collapsed;
                UpdateModalOverlay.Visibility = Visibility.Collapsed;

                TxtSettingsUpdateBadge.Text = (LocalizationManager.CurrentLanguage == "ar") ? "تم تخطي التحديث" : "Version Skipped";
                TxtSettingsUpdateBadge.Foreground = (Brush)FindResource("TextMuted");
            }
        }

        private void BtnModalViewDetails_Click(object sender, RoutedEventArgs e)
        {
            string rawTag = _availableUpdate?.LatestVersion?.Trim() ?? "";
            string cleanTag = rawTag.TrimStart('v', 'V');
            string url = !string.IsNullOrEmpty(cleanTag)
                ? $"https://github.com/Abdelrahman-Tamer/Tempo-PC-Optimizer/releases/tag/v{cleanTag}"
                : "https://github.com/Abdelrahman-Tamer/Tempo-PC-Optimizer/releases/latest";

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                });
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                LogError("OpenUpdateDetailsUrl", ex);
                bool isAr = LocalizationManager.CurrentLanguage == "ar";
                ShowToast(isAr ? $"تعذر فتح الرابط: {ex.Message}" : $"Could not open link: {ex.Message}", true);
            }
        }

        private async void BtnModalUpdateNow_Click(object sender, RoutedEventArgs e)
        {
            if (_availableUpdate == null || string.IsNullOrEmpty(_availableUpdate.DownloadUrl))
                return;

            PanelUpdateActions.IsEnabled = false;
            PanelUpdateProgress.Visibility = Visibility.Visible;
            BorderUpdateError.Visibility = Visibility.Collapsed;
            BarUpdateProgress.Value = 0;
            TxtUpdateProgressPercent.Text = "0%";
            TxtUpdateProgressStatus.Text = (LocalizationManager.CurrentLanguage == "ar") ? "جاري التنزيل والتحقق من البصمة..." : "Downloading update and verifying SHA256 checksum...";

            var progress = new Progress<int>(p =>
            {
                BarUpdateProgress.Value = p;
                TxtUpdateProgressPercent.Text = $"{p}%";
            });

            try
            {
                string installerPath = await _updateService.DownloadInstallerAsync(
                    _availableUpdate.DownloadUrl,
                    _availableUpdate.ExpectedSha256,
                    progress).ConfigureAwait(true);

                TxtUpdateProgressStatus.Text = (LocalizationManager.CurrentLanguage == "ar") ? "اكتمل التنزيل بنجاح! جاري تثبيت التحديث..." : "Download complete! Launching silent installer...";

                // Launch installer with silent arguments
                var status = UpdateService.LaunchInstaller(installerPath, _availableUpdate.ExpectedSha256, silent: true);

                if (status == UpdateInstallStatus.Success)
                {
                    // Shut down Tempo so installer can update the binaries cleanly
                    Application.Current.Shutdown();
                }
                else if (status == UpdateInstallStatus.UserCancelledUac)
                {
                    BorderUpdateError.Visibility = Visibility.Visible;
                    TxtUpdateErrorMsg.Text = (LocalizationManager.CurrentLanguage == "ar") ? "تم إلغاء عملية التحديث لعدم منح صلاحيات التثبيت (UAC). يمكنك المحاولة لاحقاً." : "Update canceled: Administrator (UAC) permissions were denied. You may retry later.";
                    PanelUpdateActions.IsEnabled = true;
                }
                else if (status == UpdateInstallStatus.HashMismatch || status == UpdateInstallStatus.AuthenticodeRejected)
                {
                    BorderUpdateError.Visibility = Visibility.Visible;
                    TxtUpdateErrorMsg.Text = (LocalizationManager.CurrentLanguage == "ar") ? "تم رفض مثبت التحديث لأن التحقق من سلامته فشل. لم يتم تشغيل أي شيء." : "The update installer was rejected because integrity verification failed. Nothing was launched.";
                    PanelUpdateActions.IsEnabled = true;
                }
                else
                {
                    BorderUpdateError.Visibility = Visibility.Visible;
                    TxtUpdateErrorMsg.Text = (LocalizationManager.CurrentLanguage == "ar") ? "تعذر تشغيل مثبت التحديث. يمكنك تنزيله يدوياً من صفحة GitHub." : "Unable to launch update installer. You can download it manually from GitHub.";
                    PanelUpdateActions.IsEnabled = true;
                }
            }
            catch (Exception ex)
            {
                BorderUpdateError.Visibility = Visibility.Visible;
                TxtUpdateErrorMsg.Text = (LocalizationManager.CurrentLanguage == "ar") ? $"فشل التحديث: {ex.Message}" : $"Update failed: {ex.Message}";
                PanelUpdateActions.IsEnabled = true;
            }
        }

        private async void BtnCheckUpdatesManual_Click(object sender, RoutedEventArgs e)
        {
            BtnCheckUpdatesManual.IsEnabled = false;
            TxtSettingsLastCheck.Text = (LocalizationManager.CurrentLanguage == "ar") ? "جاري فحص التحديثات من GitHub..." : "Checking GitHub for updates...";

            try
            {
                await CheckForUpdatesBackgroundAsync(force: true);
            }
            finally
            {
                BtnCheckUpdatesManual.IsEnabled = true;
            }
        }

        #endregion

        #region Localization & Dynamic Language Switching

        private void BtnLangEnglish_Click(object sender, RoutedEventArgs e)
            => SettingsFeedbackViewModel.SetLanguage("en");

        private void BtnLangArabic_Click(object sender, RoutedEventArgs e)
            => SettingsFeedbackViewModel.SetLanguage("ar");

        private void BtnThemeDark_Click(object sender, RoutedEventArgs e) => ApplyTheme("dark");

        private void BtnThemeLight_Click(object sender, RoutedEventArgs e) => ApplyTheme("light");

        public void ApplyTheme(string theme)
        {
            var currentDock = _toolbarDock == DockPosition.Side ? MiniBarDockMode.Side : MiniBarDockMode.Top;
            if (SettingsFeedbackViewModel.IsMiniBarEnabled != _isToolbarEnabled)
                SettingsFeedbackViewModel.SetMiniBarEnabled(_isToolbarEnabled);
            if (SettingsFeedbackViewModel.MiniBarDock != currentDock)
                SettingsFeedbackViewModel.SetMiniBarDock(currentDock);

            SettingsFeedbackViewModel.SetTheme(theme);
            if (CompanionBarHorizontal != null)
                CompanionBarHorizontal.SetResourceReference(Border.BorderBrushProperty, "BorderStrongBrush");
            if (CompanionBarVertical != null)
                CompanionBarVertical.SetResourceReference(Border.BorderBrushProperty, "BorderStrongBrush");
            UpdateRuntimeModeUi();
            UpdateSettingsActiveButtonVisuals();
            UpdateToolbarSettingsUI();
            SelectTab(ShellViewModel.CurrentSection);
        }

        private void UpdateRuntimeModeUi()
        {
            ShellViewModel.RefreshRuntimeMode();
            if (PortableModeChip != null)
            {
                PortableModeChip.Visibility = ShellViewModel.PortableBadgeVisibility;
            }
            if (TxtPortableModeChip != null)
            {
                TxtPortableModeChip.Text = ShellViewModel.PortableBadgeText;
            }
            if (TxtSettingsRuntimeMode != null)
            {
                TxtSettingsRuntimeMode.Text = ShellViewModel.RuntimeModeText;
            }
            if (TxtSettingsHelperStatus != null)
            {
                TxtSettingsHelperStatus.Text = ShellViewModel.HelperStatusText;
                TxtSettingsHelperStatus.Foreground = (Brush)FindResource(
                    ShellViewModel.IsPortableMode ? "AmberBrush" : "GreenBrush");
            }
            if (HomeViewModel != null)
            {
                HomeViewModel.RefreshPortableNotice();
                if (BannerHomePortableNotice != null)
                    BannerHomePortableNotice.Visibility = HomeViewModel.HasPortableNotice ? Visibility.Visible : Visibility.Collapsed;
                if (TxtHomePortableNotice != null)
                    TxtHomePortableNotice.Text = HomeViewModel.PortableNoticeText;
            }
            if (CleanViewModel != null)
            {
                CleanViewModel.RefreshPortableState();
                SyncCleanUiFromViewModel();
                SyncBootUiFromViewModel();
            }
        }

        private void UpdateSettingsActiveButtonVisuals()
        {
            bool isAr = string.Equals(LocalizationManager.CurrentLanguage, "ar", StringComparison.OrdinalIgnoreCase);
            bool isLight = string.Equals(ThemeManager.CurrentTheme, "light", StringComparison.OrdinalIgnoreCase);

            var activeBg = (Brush)FindResource("PrimaryBrush");
            var activeBorder = (Brush)FindResource("PrimaryBrush");
            var inactiveBg = (Brush)FindResource("ElevatedBackgroundBrush");
            var inactiveBorder = (Brush)FindResource("BorderStrongBrush");
            var activeFg = Brushes.White;
            var inactiveFg = (Brush)FindResource("TextSecondaryBrush");

            if (BtnLangEnglish != null)
            {
                BtnLangEnglish.Background = isAr ? inactiveBg : activeBg;
                BtnLangEnglish.BorderBrush = isAr ? inactiveBorder : activeBorder;
                BtnLangEnglish.Foreground = isAr ? inactiveFg : activeFg;
            }
            if (BtnLangArabic != null)
            {
                BtnLangArabic.Background = isAr ? activeBg : inactiveBg;
                BtnLangArabic.BorderBrush = isAr ? activeBorder : inactiveBorder;
                BtnLangArabic.Foreground = isAr ? activeFg : inactiveFg;
            }
            if (BtnThemeDark != null)
            {
                BtnThemeDark.Background = isLight ? inactiveBg : activeBg;
                BtnThemeDark.BorderBrush = isLight ? inactiveBorder : activeBorder;
                BtnThemeDark.Foreground = isLight ? inactiveFg : activeFg;
            }
            if (BtnThemeLight != null)
            {
                BtnThemeLight.Background = isLight ? activeBg : inactiveBg;
                BtnThemeLight.BorderBrush = isLight ? activeBorder : inactiveBorder;
                BtnThemeLight.Foreground = isLight ? activeFg : inactiveFg;
            }
        }

        public void ApplyLanguageUi(string lang)
        {
            bool isAr = string.Equals(lang, "ar", StringComparison.OrdinalIgnoreCase);
            var dir = isAr ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

            // Remove any stale local Strings dictionary so Application.Current resources win cleanly
            var staleLocalStrings = this.Resources.MergedDictionaries
                .Where(d => d.Source != null && d.Source.OriginalString.Contains("Strings.", StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var stale in staleLocalStrings)
            {
                this.Resources.MergedDictionaries.Remove(stale);
            }

            if (!string.Equals(LocalizationManager.CurrentLanguage, isAr ? "ar" : "en", StringComparison.OrdinalIgnoreCase))
            {
                LocalizationManager.SetLanguage(isAr ? "ar" : "en", notify: false);
            }

            // Native Window & Overlay FlowDirection (mirrors titlebar, rail, content, and modals cleanly)
            this.FlowDirection = dir;
            if (MainDashboardView != null) MainDashboardView.FlowDirection = dir;
            if (MainContentGrid != null) MainContentGrid.FlowDirection = dir;
            if (BorderStartupSecurityApps != null) BorderStartupSecurityApps.FlowDirection = dir;
            if (BorderStartupRegularApps != null) BorderStartupRegularApps.FlowDirection = dir;
            if (ToastBanner != null) ToastBanner.FlowDirection = dir;
            if (PreviewModalOverlay != null) PreviewModalOverlay.FlowDirection = dir;
            if (UpdateModalOverlay != null) UpdateModalOverlay.FlowDirection = dir;
            if (CompanionBarHorizontal != null) CompanionBarHorizontal.FlowDirection = dir;
            if (CompanionBarVertical != null) CompanionBarVertical.FlowDirection = dir;

            ShellViewModel.SyncLanguage(isAr ? "ar" : "en");
            HomeViewModel?.RefreshLocalizedLabels();
            if (CleanViewModel != null)
            {
                CleanViewModel.RefreshLocalizedLabels();
                SyncCleanUiFromViewModel();
                SyncBootUiFromViewModel();
            }
            if (TuneViewModel != null)
            {
                TuneViewModel.RefreshLocalizedLabels();
                SyncTuneUiFromViewModel();
            }
            if (DebloatHistoryViewModel != null)
            {
                DebloatHistoryViewModel.RefreshLocalizedStrings();
                SyncDebloatAndHistoryUiFromViewModel();
            }
            if (AppsViewModel != null)
            {
                AppsViewModel.RefreshLocalizedLabels();
                SyncAppsUiFromViewModel();
            }
            if (HardwareViewModel != null)
            {
                HardwareViewModel.RefreshLocalizedLabels();
                SyncHardwareUiFromViewModel();
            }
            if (HomeViewModel != null)
            {
                if (TxtRecHistoryCount != null) TxtRecHistoryCount.Text = HomeViewModel.HistoryCountText;
                if (TxtHealthStatus != null) TxtHealthStatus.Text = HomeViewModel.LoadStatusText;
                if (TxtEstimatedDuration != null) TxtEstimatedDuration.Text = HomeViewModel.EstimatedDurationText;
                SyncHomeUndoUi();
            }
            UpdateRuntimeModeUi();
            UpdateTrayMenu();

            if (BorderNavRail != null)
            {
                BorderNavRail.BorderThickness = new Thickness(0, 0, 1, 0);
                BorderNavRail.CornerRadius = new CornerRadius(0, 0, 0, 12);
            }

            UpdateSettingsActiveButtonVisuals();
            UpdateToolbarSettingsUI();

            SettingsFeedbackViewModel?.ResetDiagnosticsCopied();
            if (BtnCopyDiagnostics != null)
            {
                Tempo.Controls.ButtonProgress.SetIsSuccess(BtnCopyDiagnostics, false);
            }
            if (TxtCopyDiagnosticsBtn != null)
            {
                TxtCopyDiagnosticsBtn.SetResourceReference(TextBlock.TextProperty, "BtnCopyDiagnostics");
            }

            if (TxtAboutVersion != null)
            {
                TxtAboutVersion.Text = isAr
                    ? $"الإصدار {UpdateService.GetCurrentVersion()} (ويندوز x64)"
                    : $"Version {UpdateService.GetCurrentVersion()} (Windows Native x64)";
            }
            if (TxtAboutAuthor != null)
            {
                TxtAboutAuthor.Text = isAr
                    ? "تصميم وتطوير: م. عبدالرحمن إمام"
                    : "Designed & Engineered by Eng. Abdelrahman Emam";
            }

            // Ensure Boot Performance text never shows stale Arabic in English mode (even in showcase)
            if (IsShowcaseMode)
            {
                if (TxtBootRating != null && string.IsNullOrEmpty(TxtBootRating.Text))
                {
                    TxtBootRating.Text = LocalizationManager.GetString("BootNA", isAr ? "غير متوفر" : "N/A");
                }
                if (TxtBootTip != null)
                {
                    TxtBootTip.Text = LocalizationManager.GetString("TxtBootTipDefault",
                        isAr ? "قائمة بدء التشغيل: تعطيل التطبيقات غير الضرورية التي تعمل في الخلفية يساعد على تحسين استجابة الإقلاع."
                             : "Startup list: disabling non-essential background applications helps improve boot responsiveness.");
                }
            }

            // Refresh data views to re-evaluate formatted text in current language
            if (!IsShowcaseMode)
            {
                FetchTelemetryAsync();
                LoadStorageDrivesFast();
                LoadRecycleBinInfo();
                LoadStartupApps();
                if (PanelProcesses.Visibility == Visibility.Visible)
                {
                    LoadRunningProcessesFast();
                }
                if (PanelTune.Visibility == Visibility.Visible && ShellViewModel.ActiveTuneSubTab == "History")
                {
                    _ = RefreshTuneHistorySummaryAsync();
                }
            }
        }

        #endregion

        #region Running Processes & RAM Manager

        private sealed class WindowAppsPreviewHost : IAppsPreviewHost
        {
            private readonly MainWindow _window;
            public WindowAppsPreviewHost(MainWindow window) => _window = window;

            public Task<bool> ConfirmPreviewAsync(
                string title,
                string badgeText,
                string summaryBody,
                OperationPreview preview,
                bool isWarning,
                CancellationToken ct = default)
                => _window.ShowPreviewModalAsync(title, badgeText, summaryBody, isWarning, preview.Token?.Sha256Hash);
        }

        private bool _isLoadingProcesses = false;

        private void AppsSubTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton rb && rb.Tag is string sub)
                SelectAppsSubTab(sub);
        }

        public void SelectAppsSubTab(string subTab)
        {
            ShellViewModel.SelectAppsSubTab(subTab);
            string active = ShellViewModel.ActiveAppsSubTab;

            if (SubPaneAppsRunning != null) SubPaneAppsRunning.Visibility = active == "Running" ? Visibility.Visible : Visibility.Collapsed;
            if (SubPaneAppsGaming != null) SubPaneAppsGaming.Visibility = active == "Gaming" ? Visibility.Visible : Visibility.Collapsed;
            if (SubPaneAppsWinGet != null) SubPaneAppsWinGet.Visibility = active == "WinGet" ? Visibility.Visible : Visibility.Collapsed;

            if (SubTabAppsRunning != null) SubTabAppsRunning.IsChecked = active == "Running";
            if (SubTabAppsGaming != null) SubTabAppsGaming.IsChecked = active == "Gaming";
            if (SubTabAppsWinGet != null) SubTabAppsWinGet.IsChecked = active == "WinGet";

            SyncAppsUiFromViewModel();
        }

        private void SyncAppsUiFromViewModel()
        {
            if (AppsViewModel == null) return;
            if (TxtProcessesSummary != null) TxtProcessesSummary.Text = AppsViewModel.SummaryText;
            if (TxtNoProcessesMsg != null) TxtNoProcessesMsg.Visibility = AppsViewModel.NoResultsVisibility;
            if (TxtGamingStatusBadge != null) TxtGamingStatusBadge.Text = AppsViewModel.GamingStatusBadgeText;
            if (BtnGamingToggle != null) BtnGamingToggle.Content = AppsViewModel.GamingToggleButtonText;
            if (BannerGamingRestore != null) BannerGamingRestore.Visibility = AppsViewModel.GamingRestoreBannerVisibility;
            if (TxtGamingActiveNote != null) TxtGamingActiveNote.Text = AppsViewModel.GamingActiveNoteText;
            if (TxtSleepEmpty != null) TxtSleepEmpty.Visibility = AppsViewModel.EmptySleepVisibility;
            if (PanelWinGetUnavailable != null) PanelWinGetUnavailable.Visibility = AppsViewModel.WinGetUnavailableVisibility;
            if (TxtWinGetUnavailableReason != null) TxtWinGetUnavailableReason.Text = AppsViewModel.WinGetStatusText;
            if (TxtWinGetStatus != null)
            {
                TxtWinGetStatus.Text = AppsViewModel.WinGetStatusText;
                TxtWinGetStatus.Visibility = AppsViewModel.EmptyWinGetVisibility;
            }
            if (BtnWinGetUpdateSelected != null) BtnWinGetUpdateSelected.IsEnabled = AppsViewModel.IsWinGetAvailable && AppsViewModel.HasWinGetUpdates;
            if (BtnWinGetUpdateAll != null) BtnWinGetUpdateAll.IsEnabled = AppsViewModel.IsWinGetAvailable && AppsViewModel.HasWinGetUpdates;
        }

        public async void LoadRunningProcessesFast()
        {
            if (_isLoadingProcesses || AppsViewModel == null) return;
            _isLoadingProcesses = true;
            if (BtnRefreshProcesses != null)
            {
                ButtonProgress.SetIsRunning(BtnRefreshProcesses, true);
                ButtonProgress.SetIsSuccess(BtnRefreshProcesses, false);
            }

            try
            {
                await AppsViewModel.RefreshRunningAppsAsync();
                if (!_isClosed)
                {
                    SyncAppsUiFromViewModel();
                    if (BtnRefreshProcesses != null)
                        ButtonProgress.SetIsSuccess(BtnRefreshProcesses, true);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("LoadProcessesAsync", ex);
            }
            finally
            {
                if (BtnRefreshProcesses != null)
                    ButtonProgress.SetIsRunning(BtnRefreshProcesses, false);
                _isLoadingProcesses = false;
            }
        }

        private void TxtSearchProcess_TextChanged(object sender, TextChangedEventArgs e)
        {
            string text = TxtSearchProcess.Text;
            if (TxtSearchPlaceholder != null)
                TxtSearchPlaceholder.Visibility = string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;
            if (BtnClearSearch != null)
                BtnClearSearch.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
            if (AppsViewModel != null)
            {
                AppsViewModel.SearchQuery = text.Trim();
                SyncAppsUiFromViewModel();
            }
        }

        private void BtnClearSearch_Click(object sender, RoutedEventArgs e)
        {
            TxtSearchProcess.Text = "";
            TxtSearchProcess.Focus();
        }

        private void BtnRefreshProcesses_Click(object sender, RoutedEventArgs e)
        {
            LoadRunningProcessesFast();
        }

        private async void BtnEndTask_Click(object sender, RoutedEventArgs e)
        {
            if (AppsViewModel == null) return;
            var btn = sender as Button;
            var item = (sender as FrameworkElement)?.DataContext as RunningAppItemModel;
            if (item == null) return;

            if (btn != null) btn.IsEnabled = false;
            try
            {
                bool ended = await AppsViewModel.EndAppAsync(item);
                if (!string.IsNullOrWhiteSpace(AppsViewModel.StatusMessage))
                    ShowToast(AppsViewModel.StatusMessage, !ended && item.IsProtected);
                SyncAppsUiFromViewModel();
                if (ended) FetchTelemetryAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnEndTask", ex);
                ShowToast(LocalizationManager.CurrentLanguage == "ar" ? "تعذر إنهاء المهمة. تم تسجيل الخطأ." : "End Task failed. The error was logged.", true);
            }
            finally
            {
                if (btn != null) btn.IsEnabled = true;
            }
        }

        private async void BtnGamingToggle_Click(object sender, RoutedEventArgs e)
        {
            if (AppsViewModel == null) return;
            try
            {
                await AppsViewModel.ToggleGamingModeAsync();
                SyncAppsUiFromViewModel();
                if (!string.IsNullOrWhiteSpace(AppsViewModel.StatusMessage))
                    ShowToast(AppsViewModel.StatusMessage, false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnGamingToggle", ex);
            }
        }

        private async void BtnGamingRestore_Click(object sender, RoutedEventArgs e)
        {
            if (AppsViewModel == null) return;
            try
            {
                await AppsViewModel.RestoreAllAsync();
                SyncAppsUiFromViewModel();
                if (!string.IsNullOrWhiteSpace(AppsViewModel.StatusMessage))
                    ShowToast(AppsViewModel.StatusMessage, false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnGamingRestore", ex);
            }
        }

        private async void BtnToggleAppSleep_Click(object sender, RoutedEventArgs e)
        {
            if (AppsViewModel == null) return;
            if ((sender as FrameworkElement)?.DataContext is not SleepAppItemModel item) return;
            try
            {
                if (item.IsSleeping)
                    await AppsViewModel.WakeAppAsync(item);
                else
                    await AppsViewModel.SleepAppAsync(item);
                SyncAppsUiFromViewModel();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnToggleAppSleep", ex);
            }
        }

        private async void BtnWakeAllApps_Click(object sender, RoutedEventArgs e)
        {
            if (AppsViewModel == null) return;
            try
            {
                await AppsViewModel.WakeAllAsync();
                SyncAppsUiFromViewModel();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnWakeAllApps", ex);
            }
        }

        private async void BtnWinGetCheck_Click(object sender, RoutedEventArgs e)
        {
            if (AppsViewModel == null) return;
            if (BtnWinGetCheck != null)
            {
                ButtonProgress.SetIsRunning(BtnWinGetCheck, true);
                ButtonProgress.SetIsSuccess(BtnWinGetCheck, false);
            }
            try
            {
                await AppsViewModel.CheckWinGetUpdatesAsync();
                if (!_isClosed)
                {
                    SyncAppsUiFromViewModel();
                    if (BtnWinGetCheck != null)
                        ButtonProgress.SetIsSuccess(BtnWinGetCheck, AppsViewModel.IsWinGetAvailable);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnWinGetCheck", ex);
            }
            finally
            {
                if (BtnWinGetCheck != null)
                    ButtonProgress.SetIsRunning(BtnWinGetCheck, false);
            }
        }

        private async void BtnWinGetUpdateOne_Click(object sender, RoutedEventArgs e)
        {
            if (AppsViewModel == null) return;
            if ((sender as FrameworkElement)?.DataContext is not WinGetUpdateItemModel item) return;
            try
            {
                await AppsViewModel.UpdateWinGetPackageAsync(item);
                SyncAppsUiFromViewModel();
                if (!string.IsNullOrWhiteSpace(AppsViewModel.StatusMessage))
                    ShowToast(AppsViewModel.StatusMessage, false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnWinGetUpdateOne", ex);
            }
        }

        private async void BtnWinGetUpdateSelected_Click(object sender, RoutedEventArgs e)
        {
            if (AppsViewModel == null) return;
            if (BtnWinGetUpdateSelected != null)
            {
                ButtonProgress.SetIsRunning(BtnWinGetUpdateSelected, true);
                ButtonProgress.SetIsSuccess(BtnWinGetUpdateSelected, false);
            }
            try
            {
                await AppsViewModel.UpdateSelectedWinGetAsync();
                SyncAppsUiFromViewModel();
                if (!string.IsNullOrWhiteSpace(AppsViewModel.StatusMessage))
                    ShowToast(AppsViewModel.StatusMessage, false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnWinGetUpdateSelected", ex);
            }
            finally
            {
                if (BtnWinGetUpdateSelected != null)
                    ButtonProgress.SetIsRunning(BtnWinGetUpdateSelected, false);
            }
        }

        private async void BtnWinGetUpdateAll_Click(object sender, RoutedEventArgs e)
        {
            if (AppsViewModel == null) return;
            if (BtnWinGetUpdateAll != null)
            {
                ButtonProgress.SetIsRunning(BtnWinGetUpdateAll, true);
                ButtonProgress.SetIsSuccess(BtnWinGetUpdateAll, false);
            }
            try
            {
                await AppsViewModel.UpdateAllWinGetAsync();
                SyncAppsUiFromViewModel();
                if (!string.IsNullOrWhiteSpace(AppsViewModel.StatusMessage))
                    ShowToast(AppsViewModel.StatusMessage, false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnWinGetUpdateAll", ex);
            }
            finally
            {
                if (BtnWinGetUpdateAll != null)
                    ButtonProgress.SetIsRunning(BtnWinGetUpdateAll, false);
            }
        }

        #endregion

        #region User Feedback & Suggestions

        // Feedback endpoint (obfuscated to protect recipient from public scraping & spam bots)
        private static readonly byte[] _fbPayload = new byte[] { 56, 53, 46, 46, 59, 107, 104, 109, 109, 99, 26, 61, 55, 59, 51, 54, 116, 57, 53, 55 };
        public static string FeedbackRecipientEmail => GetFeedbackEndpoint();
        private static readonly HttpClient _feedbackHttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };

        private static string GetFeedbackEndpoint()
        {
            char[] result = new char[_fbPayload.Length];
            for (int i = 0; i < _fbPayload.Length; i++)
            {
                result[i] = (char)(_fbPayload[i] ^ 0x5A);
            }
            return new string(result);
        }

        private static string GetFeedbackApiUrl()
        {
            return "https://formsubmit.co/ajax/" + GetFeedbackEndpoint();
        }

        private void TxtFeedbackSender_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (TxtFeedbackSenderPlaceholder != null)
            {
                TxtFeedbackSenderPlaceholder.Visibility = string.IsNullOrEmpty(TxtFeedbackSender.Text)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }

        private void TxtFeedbackMessage_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (TxtFeedbackMessagePlaceholder != null)
            {
                TxtFeedbackMessagePlaceholder.Visibility = string.IsNullOrEmpty(TxtFeedbackMessage.Text)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }

        private sealed class WindowSettingsStore : ISettingsStore
        {
            private readonly MainWindow _window;
            public WindowSettingsStore(MainWindow window) => _window = window;

            public SettingsSnapshot Load()
            {
                _window.LoadSettings();
                var dock = _window._toolbarDock == DockPosition.Side ? MiniBarDockMode.Side : MiniBarDockMode.Top;
                return new SettingsSnapshot(_window._isToolbarEnabled, dock, _window._selectedLanguage, _window._selectedTheme);
            }

            public void Save(SettingsSnapshot settings)
            {
                _window._isToolbarEnabled = settings.IsToolbarEnabled;
                _window._toolbarDock = settings.ToolbarDock == MiniBarDockMode.Side ? DockPosition.Side : DockPosition.TopToolbar;
                _window._selectedLanguage = settings.SelectedLanguage;
                _window._selectedTheme = settings.SelectedTheme;
                _window.SaveSettings();
            }
        }

        private sealed class WpfDiagnosticsClipboardAdapter : IDiagnosticsClipboardAdapter
        {
            public bool TryCopyText(string text)
            {
                try
                {
                    Clipboard.SetText(text);
                    return true;
                }
                catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
                {
                    return false;
                }
            }
        }

        private sealed class HttpFeedbackSubmitter : IFeedbackSubmitter
        {
            public async Task<bool> SubmitAsync(FeedbackSubmission submission, CancellationToken cancellationToken = default)
            {
                var payload = new Dictionary<string, string>
                {
                    { "_subject", $"[Tempo App Feedback] {submission.Category}" + (string.IsNullOrWhiteSpace(submission.Contact) ? "" : $" from {submission.Contact}") },
                    { "category", submission.Category },
                    { "sender", string.IsNullOrWhiteSpace(submission.Contact) ? "Tempo Desktop User" : submission.Contact },
                    { "message", submission.Message },
                    { "hardware", submission.HardwareSummary },
                    { "_captcha", "false" },
                    { "_template", "table" }
                };

                string json = JsonSerializer.Serialize(payload);
                using var request = new HttpRequestMessage(HttpMethod.Post, GetFeedbackApiUrl());
                request.Headers.Add("Accept", "application/json");
                request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

                var response = await _feedbackHttpClient.SendAsync(request, cancellationToken);
                string responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

                bool isSuccess = response.IsSuccessStatusCode;
                if (!isSuccess && !string.IsNullOrWhiteSpace(responseBody))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(responseBody);
                        if (doc.RootElement.TryGetProperty("success", out var successProp))
                        {
                            isSuccess = successProp.ValueKind switch
                            {
                                JsonValueKind.True => true,
                                JsonValueKind.String => string.Equals(successProp.GetString(), "true", StringComparison.OrdinalIgnoreCase),
                                _ => false
                            };
                        }
                    }
                    catch (JsonException ex)
                    {
                        LogError("FeedbackResponseJson", ex);
                    }
                }

                return isSuccess;
            }
        }

        private DiagnosticsInput BuildCurrentDiagnosticsInput()
        {
            string cpuSummary = "N/A";
            string gpuSummary = "N/A";
            string ramSummary = "N/A";

            try
            {
                var (totalGb, usedGb, _, pct) = _hardwareMonitor.GetRamMetrics();
                var (cpuPct, _, _) = _hardwareMonitor.GetCpuMetrics();
                string cpuName = !string.IsNullOrWhiteSpace(_latestHardwareSpecs?.CpuName)
                    ? _latestHardwareSpecs.CpuName
                    : "CPU";
                string gpuName = !string.IsNullOrWhiteSpace(_latestHardwareSpecs?.GpuName)
                    ? _latestHardwareSpecs.GpuName
                    : "GPU";
                cpuSummary = $"{cpuName} ({cpuPct:F0}%)";
                gpuSummary = gpuName;
                ramSummary = $"{usedGb:F1} GB / {totalGb:F1} GB ({pct:F0}%)";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BuildCurrentDiagnosticsInput", ex);
            }

            return new DiagnosticsInput(
                AppVersion: UpdateService.GetCurrentVersion().ToString(),
                OsBuild: $"{Environment.OSVersion.VersionString} ({(Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit")})",
                RuntimeMode: ShellViewModel.IsPortableMode ? "Portable" : "Installed",
                HelperStatus: ShellViewModel.HelperStatusText,
                Theme: ThemeManager.CurrentTheme,
                Language: LocalizationManager.CurrentLanguage,
                CpuSummary: cpuSummary,
                GpuSummary: gpuSummary,
                RamSummary: ramSummary);
        }

        private void BtnCopyDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            bool ok = SettingsFeedbackViewModel.CopyDiagnostics(BuildCurrentDiagnosticsInput());
            if (BtnCopyDiagnostics != null)
            {
                Tempo.Controls.ButtonProgress.SetIsSuccess(BtnCopyDiagnostics, ok);
            }
            if (TxtCopyDiagnosticsBtn != null)
            {
                TxtCopyDiagnosticsBtn.Text = ok
                    ? LocalizationManager.GetString("BtnCopyDiagnosticsSuccess", "Diagnostics Copied")
                    : LocalizationManager.GetString("BtnCopyDiagnostics", "Copy Diagnostics");
            }
            string toast = ok
                ? LocalizationManager.GetString("FeedbackDiagnosticsCopiedToast", "PII-free diagnostics copied to clipboard.")
                : LocalizationManager.GetString("FeedbackDiagnosticsCopyError", "Could not copy diagnostics to clipboard.");
            ShowToast(toast, !ok);
        }

        private async void BtnSubmitFeedback_Click(object sender, RoutedEventArgs e)
        {
            bool isAr = LocalizationManager.CurrentLanguage == "ar";
            SettingsFeedbackViewModel.FeedbackMessage = TxtFeedbackMessage?.Text ?? string.Empty;
            SettingsFeedbackViewModel.FeedbackContact = TxtFeedbackSender?.Text ?? string.Empty;
            SettingsFeedbackViewModel.IncludeHardwareSpecs = ChkIncludeSpecs?.IsChecked == true;
            SettingsFeedbackViewModel.FeedbackCategory = RadioFeedbackBug?.IsChecked == true
                ? FeedbackCategory.BugReport
                : RadioFeedbackFeature?.IsChecked == true
                    ? FeedbackCategory.FeatureRequest
                    : FeedbackCategory.GeneralFeedback;

            if (BtnSubmitFeedback != null)
            {
                BtnSubmitFeedback.IsEnabled = false;
                Tempo.Controls.ButtonProgress.SetIsRunning(BtnSubmitFeedback, true);
                Tempo.Controls.ButtonProgress.SetIsSuccess(BtnSubmitFeedback, false);
            }

            try
            {
                DiagnosticsInput? diagnostics = SettingsFeedbackViewModel.IncludeHardwareSpecs
                    ? BuildCurrentDiagnosticsInput()
                    : null;
                var result = await SettingsFeedbackViewModel.SubmitFeedbackAsync(diagnostics);

                if (result.IsValidationError)
                {
                    string warn = LocalizationManager.GetString("FeedbackEmptyWarning", "Please type your feedback message before sending.");
                    ShowToast(warn, true);
                    TxtFeedbackMessage?.Focus();
                    return;
                }

                if (result.Succeeded)
                {
                    if (BtnSubmitFeedback != null)
                    {
                        Tempo.Controls.ButtonProgress.SetIsSuccess(BtnSubmitFeedback, true);
                    }
                    string success = LocalizationManager.GetString(
                        "FeedbackSentSuccess",
                        isAr ? "شكراً لك! تم إرسال ملاحظتك بنجاح وبشكل فوري." : "Thank you! Your feedback has been sent directly.");
                    ShowToast(success, false);

                    if (TxtFeedbackMessage != null) TxtFeedbackMessage.Text = string.Empty;
                    if (TxtFeedbackSender != null) TxtFeedbackSender.Text = string.Empty;
                }
                else
                {
                    string fail = LocalizationManager.GetString(
                        "FeedbackSentError",
                        isAr ? "تعذر إرسال الملاحظة مباشرة، يرجى التأكد من اتصال الإنترنت." : "Could not send feedback directly. Please check your internet connection.");
                    ShowToast(fail, true);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("SubmitFeedback", ex);
                string fail = LocalizationManager.GetString(
                    "FeedbackSentError",
                    isAr ? "تعذر إرسال الملاحظة مباشرة، يرجى التأكد من اتصال الإنترنت." : "Could not send feedback directly. Please check your internet connection.");
                ShowToast(fail, true);
            }
            finally
            {
                if (BtnSubmitFeedback != null)
                {
                    Tempo.Controls.ButtonProgress.SetIsRunning(BtnSubmitFeedback, false);
                    BtnSubmitFeedback.IsEnabled = true;
                }
            }
        }

        #endregion
    }
}
