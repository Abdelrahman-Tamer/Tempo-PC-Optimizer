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
using Tempo.Services;
using Tempo.Models;
using Tempo.Views;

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
        public string SpaceSummary => LocalizationManager.FormatStorageSummary(FreeGb, TotalGb, UsedPercent);

        public Brush BadgeBg => MediaType switch
        {
            "SSD" => new SolidColorBrush(Color.FromArgb(40, 0, 102, 255)),
            "HDD" => new SolidColorBrush(Color.FromArgb(40, 68, 221, 193)),
            _ => new SolidColorBrush(Color.FromArgb(40, 140, 150, 165))
        };
        public Brush BadgeBorder => MediaType switch
        {
            "SSD" => new SolidColorBrush(Color.FromArgb(80, 0, 102, 255)),
            "HDD" => new SolidColorBrush(Color.FromArgb(80, 68, 221, 193)),
            _ => new SolidColorBrush(Color.FromArgb(80, 140, 150, 165))
        };
        public Brush BadgeFg => MediaType switch
        {
            "SSD" => new SolidColorBrush(Color.FromArgb(255, 179, 197, 255)),
            "HDD" => new SolidColorBrush(Color.FromArgb(255, 68, 221, 193)),
            _ => new SolidColorBrush(Color.FromArgb(255, 160, 170, 185))
        };

        public Brush ProgressBrush => UsedPercent switch
        {
            > 85 => new SolidColorBrush(Color.FromArgb(255, 255, 85, 85)),
            > 70 => new SolidColorBrush(Color.FromArgb(255, 255, 183, 125)),
            _ => new SolidColorBrush(Color.FromArgb(255, 68, 221, 193))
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
        // Set on Closed: in-flight telemetry/tray work must no-op
        // instead of touching a closed window (PR #4 follow-up).
        private volatile bool _isClosed;
        private bool _isPinned = false;
        private int _telemetryTickCount = 0;

        private const double DashboardWidth = 480.0;
        private const double DashboardHeight = 720.0;
        private double _dashboardWidth = DashboardWidth;
        private double _dashboardHeight = DashboardHeight;
        // Floating Companion Bar Dimensions (Clean Minimalist Pill with KPI Gauges)
        private const double BarWidthH = 375.0;
        private const double BarHeightH = 38.0;
        private const double BarWidthV = 38.0;
        private const double BarHeightV = 295.0;

        public MainWindow()
        {
            InitializeComponent();
            SizeChanged += (_, _) => ApplyShellResponsiveLayout();
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape && _currentView == AppViewMode.Dashboard &&
                    Keyboard.FocusedElement is not TextBox &&
                    Keyboard.FocusedElement is not PasswordBox)
                {
                    // PR-D1: Escape navigates back, never minimizes.
                    if (NavigateBack()) e.Handled = true;
                }
            };

            LoadAppIconAndLogos();

            _hardwareMonitor = new HardwareMonitorService();
            _cleanupService = new CleanupService();

            this.Closed += Window_Closed;

            LoadSettings();
            ApplyTheme(_selectedTheme);
            LocalizationManager.Initialize(_selectedLanguage);
            LocalizationManager.LanguageChanged += OnLanguageChanged;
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
                    string.IsNullOrWhiteSpace(_processSearchFilter) &&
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
                    PauseBackgroundTimers();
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
                    WindowState = WindowState == WindowState.Maximized
                        ? WindowState.Normal : WindowState.Maximized;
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
                        double clampedX = Math.Max(wa.left, Math.Min(x, wa.right - _dashboardWidth));
                        double clampedY = Math.Max(wa.top, Math.Min(y, wa.bottom - _dashboardHeight));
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

            this.Left = wa.right - this.Width - margin;
            this.Top = wa.bottom - this.Height - margin;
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

        internal void PauseBackgroundTimers()
        {
            _telemetryTimer?.Stop();
            _processesRefreshTimer?.Stop();
            _hardwareMonitor.PauseSensors();
        }

        internal void ResumeBackgroundTimers()
        {
            if (_isClosed) return;
            _telemetryTimer?.Start();
            FetchTelemetryAsync();
        }

        private void Window_Closed(object? sender, EventArgs e)
        {
            _isClosed = true;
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

            try { _hardwareMonitor?.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { LogError("DisposeHardwareMonitor", ex); }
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
            ResumeBackgroundTimers();

            this.BeginAnimation(LeftProperty, null);
            this.BeginAnimation(TopProperty, null);
            this.BeginAnimation(OpacityProperty, null);

            CompanionBarHorizontal.Visibility = Visibility.Collapsed;
            CompanionBarVertical.Visibility = Visibility.Collapsed;
            MainDashboardView.Visibility = Visibility.Visible;
            this.ShowInTaskbar = true;
            this.Topmost = false;
            this.Opacity = 1.0;
            MinWidth = 460;
            MinHeight = 620;
            MaxWidth = 560;
            ResizeMode = ResizeMode.CanResizeWithGrip;
            this.Width = Math.Clamp(_dashboardWidth, 460, 560);
            this.Height = Math.Max(620, _dashboardHeight);

            RestoreSavedDashboardPosition();
            ApplyShellResponsiveLayout();
            SelectTab("Overview");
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
            PauseBackgroundTimers();
            MainDashboardView.Visibility = Visibility.Collapsed;
            this.ShowInTaskbar = false;
            this.Topmost = true;
            this.Opacity = 1.0;
            MinWidth = 0;
            MinHeight = 0;
            MaxWidth = double.PositiveInfinity;
            ResizeMode = ResizeMode.NoResize;

            var wa = GetCurrentMonitorWorkArea();

            if (_toolbarDock == DockPosition.Side)
            {
                CompanionBarHorizontal.Visibility = Visibility.Collapsed;
                CompanionBarVertical.Visibility = Visibility.Visible;
                this.Width = BarWidthV;
                this.Height = BarHeightV;
                this.Left = wa.right - BarWidthV - 4;
                this.Top = wa.top + (wa.height - BarHeightV) / 2;
            }
            else
            {
                CompanionBarVertical.Visibility = Visibility.Collapsed;
                CompanionBarHorizontal.Visibility = Visibility.Visible;

                this.Width = BarWidthH;
                this.Height = BarHeightH;
                this.Left = wa.left + (wa.width - BarWidthH) / 2;
                this.Top = wa.top + 8;
            }

            RevealFromPeek();
            if (!_isPinned) _autoHideTimer.Start();
        }

        private void BtnOpenDashboard_Click(object sender, RoutedEventArgs e)
        {
            ShowDashboardView();
        }

        // Dedicated Tab Button Handlers
        public void TabNavOverview_Click(object sender, RoutedEventArgs e) => SelectTab("Overview");
        public void TabNavOptimize_Click(object sender, RoutedEventArgs e) => SelectTab("Optimize");
        public void TabNavDiagnostic_Click(object sender, RoutedEventArgs e) => SelectTab("Diagnostic");
        public void TabNavProcesses_Click(object sender, RoutedEventArgs e) => SelectTab("Processes");
        public void BtnGoToProcesses_Click(object sender, RoutedEventArgs e) => SelectTab("Processes");
        public void TabNavSettings_Click(object sender, RoutedEventArgs e) => SelectTab("Settings");
        public void TabNavFeedback_Click(object sender, RoutedEventArgs e) => SelectTab("Feedback");


        // Slice 11 hub: views are created on first navigation only.
        private string _hubSection = "SmartCare";
        private static void EnsureSlot(ContentControl slot, Func<UserControl> factory)
        {
            if (slot.Content == null) slot.Content = factory();
        }
        private void HubSection_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string section)
                SelectHubSection(section);
        }
        internal void SelectHubSection(string section)
        {
            _hubSection = section;
            var slots = new[] { SlotSmartCare, SlotSmartCleaner, SlotPrivacy,
                SlotServices, SlotGaming, SlotWinGet, SlotBenchmarks };
            foreach (var slot in slots) slot.Visibility = Visibility.Collapsed;
            switch (section)
            {
                case "CleanBoot":
                    EnsureSlot(SlotSmartCleaner, () => new SmartCleanerView());
                    SlotSmartCleaner.Visibility = Visibility.Visible;
                    break;
                case "PrivacyServices":
                    EnsureSlot(SlotPrivacy, () => new PrivacyTweaksView());
                    EnsureSlot(SlotServices, () => new ServicesProfilesView());
                    SlotPrivacy.Visibility = Visibility.Visible;
                    SlotServices.Visibility = Visibility.Visible;
                    break;
                case "GamingSleep":
                    EnsureSlot(SlotGaming, () => new GamingView());
                    SlotGaming.Visibility = Visibility.Visible;
                    break;
                case "Apps":
                    EnsureSlot(SlotWinGet, () => new WinGetHubView());
                    SlotWinGet.Visibility = Visibility.Visible;
                    break;
                case "Advanced":
                    EnsureSlot(SlotPrivacy, () => new PrivacyTweaksView());
                    EnsureSlot(SlotServices, () => new ServicesProfilesView());
                    EnsureSlot(SlotBenchmarks, () => new BenchmarksView());
                    SlotPrivacy.Visibility = Visibility.Visible;
                    SlotServices.Visibility = Visibility.Visible;
                    SlotBenchmarks.Visibility = Visibility.Visible;
                    break;
                case "BenchmarksHistory":
                    EnsureSlot(SlotBenchmarks, () => new BenchmarksView());
                    SlotBenchmarks.Visibility = Visibility.Visible;
                    break;
                case "SystemSettings":
                    SelectTab("Settings");
                    break;
                default:
                    EnsureSlot(SlotSmartCare, () => new SmartCareView());
                    SlotSmartCare.Visibility = Visibility.Visible;
                    break;
            }
        }

        private string _shellSection = "Home";
        private string _shellSubSection = "Overview";

        private Button[] ShellButtons() => new[]
        {
            BtnShellHome, BtnShellPrivacy, BtnShellCleanup,
            BtnShellApps, BtnShellGaming, BtnShellSettings, BtnShellFeedback,
        };

        private System.Windows.Shapes.Rectangle[] ShellIndicators() => new[]
        {
            IndShellHome, IndShellPrivacy, IndShellCleanup,
            IndShellApps, IndShellGaming, IndShellSettings, IndShellFeedback,
        };

        private void ShellSection_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string section)
                SelectShellSection(section);
        }

        private void ProtectionHub_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string sub)
                SelectShellSection("Protection", sub);
        }

        private void AppsHub_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string sub)
                SelectShellSection("Apps", sub);
        }

        private void ToolboxHub_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string sub)
                SelectShellSection("Toolbox", sub);
        }

        private void ShellSubSection_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string sub)
                SelectShellSection(_shellSection, sub);
        }

        internal void SelectShellSection(string section,
            string? subSection = null)
        {
            _shellSection = section;
            _shellSubSection = subSection ?? section switch
            {
                "Home" => "Overview",
                "Protection" => "ProtectionHub",
                "Storage" => "Cleanup",
                "Toolbox" => "ToolboxHub",
                "Apps" => "AppsHub",
                _ => section,
            };

            PanelOverview.Visibility = Visibility.Collapsed;
            PanelProtection.Visibility = Visibility.Collapsed;
            PanelApps.Visibility = Visibility.Collapsed;
            PanelToolbox.Visibility = Visibility.Collapsed;
            PanelOptimize.Visibility = Visibility.Collapsed;
            PanelDiagnostic.Visibility = Visibility.Collapsed;
            PanelProcesses.Visibility = Visibility.Collapsed;
            PanelSettings.Visibility = Visibility.Collapsed;
            PanelFeedback.Visibility = Visibility.Collapsed;
            _processesRefreshTimer?.Stop();

            switch (_shellSubSection)
            {
                case "Overview":
                    PanelOverview.Visibility = Visibility.Visible;
                    break;
                case "SmartCare":
                    PanelOptimize.Visibility = Visibility.Visible;
                    SelectHubSection("SmartCare");
                    break;
                case "Cleanup":
                    PanelOptimize.Visibility = Visibility.Visible;
                    SelectHubSection("CleanBoot");
                    if (!IsShowcaseMode) LoadRecycleBinInfo();
                    break;
                case "Startup":
                case "Restore":
                case "Settings":
                    PanelSettings.Visibility = Visibility.Visible;
                    BorderBootPerformance.Visibility = _shellSubSection == "Settings" ? Visibility.Collapsed : Visibility.Visible;
                    EnsureSlot(SlotRestoreHistory,
                        () => new RestoreHistoryView());
                    EnsureSlot(SlotBootInspector,
                        () => new BootInspectorView());
                    if (!IsShowcaseMode) LoadStartupApps();
                    if (_shellSubSection == "Restore")
                        MainContentScrollViewer.ScrollToTop();
                    break;
                case "Benchmarks":
                    PanelOptimize.Visibility = Visibility.Visible;
                    SelectHubSection("BenchmarksHistory");
                    break;
                case "Hardware":
                    PanelDiagnostic.Visibility = Visibility.Visible;
                    if (!IsShowcaseMode) LoadStorageDrivesFast();
                    break;
                case "ProtectionHub":
                case "Privacy":
                case "Services":
                case "RestoreHistory":
                    PanelProtection.Visibility = Visibility.Visible;
                    ProtectionHub.Visibility =
                        _shellSubSection == "ProtectionHub"
                            ? Visibility.Visible : Visibility.Collapsed;
                    SlotPrivacy.Visibility =
                        _shellSubSection == "Privacy"
                            ? Visibility.Visible : Visibility.Collapsed;
                    SlotServices.Visibility =
                        _shellSubSection == "Services"
                            ? Visibility.Visible : Visibility.Collapsed;
                    SlotProtectionRestore.Visibility =
                        _shellSubSection == "RestoreHistory"
                            ? Visibility.Visible : Visibility.Collapsed;
                    if (_shellSubSection == "Privacy")
                        EnsureSlot(SlotPrivacy,
                            () => new PrivacyTweaksView());
                    if (_shellSubSection == "Services")
                        EnsureSlot(SlotServices,
                            () => new ServicesProfilesView());
                    if (_shellSubSection == "RestoreHistory")
                        EnsureSlot(SlotProtectionRestore,
                            () => new RestoreHistoryView());
                    break;
                case "ToolboxHub":
                    PanelToolbox.Visibility = Visibility.Visible;
                    break;
                case "Boot":
                    PanelSettings.Visibility = Visibility.Visible;
                    BorderBootPerformance.Visibility = Visibility.Visible;
                    EnsureSlot(SlotBootInspector,
                        () => new BootInspectorView());
                    break;
                case "Gaming":
                    PanelOptimize.Visibility = Visibility.Visible;
                    SelectHubSection("GamingSleep");
                    break;
                case "AppsHub":
                    PanelApps.Visibility = Visibility.Visible;
                    break;
                case "WinGet":
                    PanelOptimize.Visibility = Visibility.Visible;
                    SelectHubSection("Apps");
                    break;
                case "Processes":
                    PanelProcesses.Visibility = Visibility.Visible;
                    if (!IsShowcaseMode)
                    {
                        LoadRunningProcessesFast();
                        _processesRefreshTimer?.Start();
                    }
                    break;
                case "Feedback":
                    PanelFeedback.Visibility = Visibility.Visible;
                    break;
            }

            UpdateShellSelection();
        }


        internal void ApplyTheme(string theme)
        {
            _selectedTheme = string.Equals(theme, "light",
                StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
            try
            {
                var app = System.Windows.Application.Current;
                if (app == null) return;
                string uri = "pack://application:,,,/Tempo;component/Resources/Theme."
                    + (_selectedTheme == "light" ? "Light" : "Dark") + ".xaml";
                var dict = new ResourceDictionary
                { Source = new Uri(uri, UriKind.RelativeOrAbsolute) };
                var merged = app.Resources.MergedDictionaries;
                int idx = -1;
                for (int i = 0; i < merged.Count; i++)
                {
                    string src = merged[i].Source?.OriginalString ?? "";
                    if (src.Contains("Theme.Light") || src.Contains("Theme.Dark"))
                    { idx = i; break; }
                }
                if (idx >= 0) merged[idx] = dict; else merged.Insert(0, dict);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { LogError("ApplyTheme", ex); }
        }

        public void BtnThemeToggle_Click(object sender, RoutedEventArgs e)
        {
            ApplyTheme(_selectedTheme == "light" ? "dark" : "light");
            SaveSettings();
            UpdateShellSelection();
        }

        public void BtnShellBack_Click(object sender, RoutedEventArgs e)
            => NavigateBack();

        internal bool NavigateBack()
        {
            string homeSub = _shellSection switch
            {
                "Home" => "Overview",
                "Protection" => "ProtectionHub",
                "Storage" => "Cleanup",
                "Toolbox" => "ToolboxHub",
                "Apps" => "AppsHub",
                "Settings" => "Settings",
                _ => "Overview",
            };
            if (_shellSubSection != homeSub)
            { SelectShellSection(_shellSection, homeSub); return true; }
            if (_shellSection != "Home")
            { SelectShellSection("Home", "Overview"); return true; }
            return false;
        }

        private void UpdateSubPageTitle()
        {
            if (TxtSubPageTitle == null) return;
            string key = _shellSubSection switch
            {
                "Overview" => "ShellHome",
                "SmartCare" => "ShellSmartCare",
                "ProtectionHub" => "ShellProtection",
                "Privacy" => "PrivacyTitle",
                "Services" => "ServicesTitle",
                "RestoreHistory" => "RestoreHistoryTitle",
                "Cleanup" => "ShellStorage",
                "ToolboxHub" => "ShellToolbox",
                "Boot" => "BootInspectorTitle",
                "Gaming" => "ShellGaming",
                "Startup" => "ShellStartupPerformance",
                "Benchmarks" => "ShellBenchmarks",
                "Hardware" => "ShellHardware",
                "AppsHub" => "ShellApps",
                "WinGet" => "ShellWinGetApps",
                "Processes" => "ShellRunningApps",
                "Restore" => "ShellRestore",
                "Feedback" => "ShellFeedback",
                _ => "ShellSettings",
            };
            TxtSubPageTitle.Text = LocalizationManager.GetString(key, key);
            if (BtnShellBack != null)
            {
                // PR-U2: back arrow only on drill-down subpages,
                // never on a main rail page.
                bool isMainPage = _shellSubSection is "Overview"
                    or "ProtectionHub" or "Cleanup" or "ToolboxHub" or "AppsHub"
                    or "Settings" or "Feedback";
                BtnShellBack.Visibility = isMainPage
                    ? Visibility.Collapsed : Visibility.Visible;
                BtnShellBack.Content =
                    LocalizationManager.CurrentLanguage == "ar" ? "\u2192" : "\u2190";
            }
        }

        private void UpdateShellSelection()
        {
            UpdateSubPageTitle();
            var muted = (SolidColorBrush)FindResource("TextSecondary");
            var accent = (SolidColorBrush)FindResource("PrimaryAccent");
            // PR-U1: PC Manager active state = icon+label color only,
            // full-height flush indicator, no filled pill/background.
            foreach (var button in ShellButtons())
            {
                bool selected = (button.Tag as string) == _shellSection;
                button.Background = Brushes.Transparent;
                if (button.Content is Grid grid)
                {
                    foreach (var child in grid.Children)
                    {
                        if (child is System.Windows.Shapes.Path icon)
                            icon.Fill = selected ? accent : muted;
                        else if (child is TextBlock label)
                            label.Foreground = selected ? accent : muted;
                        else if (child is System.Windows.Shapes.Rectangle ind)
                            ind.Visibility = selected
                                ? Visibility.Visible : Visibility.Collapsed;
                    }
                }
            }

            var subButtons = new[]
            {
                BtnSubOverview, BtnSubSmartCare, BtnSubStartup,
                BtnSubBenchmarks, BtnSubHardware, BtnSubWinGet,
                BtnSubProcesses, BtnSubGaming, BtnSubRestore,
                BtnSubSettings, BtnSubFeedback,
            };
            foreach (var button in subButtons)
            {
                string tag = button.Tag as string ?? "";
                bool relevant = _shellSection switch
                {
                    "Home" => tag is "Overview" or "SmartCare",
                    "Toolbox" => false,
                    "Apps" => false,
                    "Settings" => tag is "Settings" or "Restore"
                        or "Feedback",
                    _ => false,
                };
                button.Visibility = relevant
                    ? Visibility.Visible : Visibility.Collapsed;
                bool selected = tag == _shellSubSection;
                button.Background = selected
                    ? (SolidColorBrush)FindResource("PrimaryCobalt")
                    : (SolidColorBrush)FindResource("SurfaceContainer");
                button.Foreground = selected
                    ? Brushes.White : muted;
            }
            ShellSubNav.Visibility = subButtons.Any(
                b => b.Visibility == Visibility.Visible)
                ? Visibility.Visible : Visibility.Collapsed;
        }

        internal void ApplyShellResponsiveLayout()
        {
            if (SidebarColumn == null || ContentHost == null) return;
            if (_currentView == AppViewMode.Dashboard &&
                WindowState == WindowState.Normal &&
                ActualWidth >= 460 && ActualHeight >= 620)
            {
                _dashboardWidth = Math.Clamp(ActualWidth, 460, 560);
                _dashboardHeight = ActualHeight;
            }
            // PR-U1: fixed 72px icon rail at every width.
            SidebarColumn.Width = new GridLength(72);
            double available = Math.Max(320, ActualWidth - 72 - 28);
            ContentHost.Width = available;
        }

        public void SelectTab(string tabName)
        {
            switch (tabName)
            {
                case "Overview":
                case "Home":
                    SelectShellSection("Home", "Overview");
                    break;
                case "Optimize":
                case "Cleanup":
                    SelectShellSection("Storage");
                    break;
                case "Diagnostic":
                case "Performance":
                    SelectShellSection("Toolbox", "Hardware");
                    break;
                case "Processes":
                    SelectShellSection("Apps", "Processes");
                    break;
                case "Apps":
                    SelectShellSection("Apps", "AppsHub");
                    break;
                case "Settings":
                    SelectShellSection("Settings");
                    break;
                case "Feedback":
                    SelectShellSection("Feedback");
                    break;
                default:
                    SelectShellSection("Home", "Overview");
                    break;
            }
        }

        #endregion

        #region Background Telemetry

        private async void FetchTelemetryAsync()
        {
            if (_isClosed)
                return;
            _hardwareMonitor.EnsureSensorsOpen();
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

            // Overview Tab: CPU with Threshold Warnings (>85% Alert, 65-85% Warning)
            if (TxtCpuPercent != null)
            {
                TxtCpuPercent.Text = LocalizationManager.FormatPercent(cpuPercent);
                TxtCpuPercent.Foreground = cpuBrush;
            }
            if (CardCpuBorder != null)
            {
                if (cpuPercent >= 85)
                {
                    CardCpuBorder.BorderBrush = (Brush)FindResource("RedAlert");
                    CardCpuBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#291517"));
                }
                else if (cpuPercent >= 65)
                {
                    CardCpuBorder.BorderBrush = (Brush)FindResource("AmberWarn");
                    CardCpuBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#261D15"));
                }
                else
                {
                    CardCpuBorder.BorderBrush = (Brush)FindResource("BorderMuted");
                    CardCpuBorder.Background = (Brush)FindResource("SurfaceContainer");
                }
            }
            if (ProgCpuPercent != null)
            {
                ProgCpuPercent.Value = cpuPercent;
                ProgCpuPercent.Foreground = cpuBrush;
            }
            if (TxtCpuClockTemp != null)
            {
                string clockStr = cpuClock > 0.05f ? $"{cpuClock:F2} GHz" : "--";
                TxtCpuClockTemp.Text = cpuTemp.HasValue ? $"{cpuTemp.Value:F0}°C | {clockStr}" : clockStr;
            }

            // Overview Tab: RAM with Threshold Warnings (>85% Alert, 65-85% Warning)
            if (TxtRamPercentValue != null)
            {
                TxtRamPercentValue.Text = LocalizationManager.FormatPercent(ramPercent);
                TxtRamPercentValue.Foreground = ramBrush;
            }
            if (CardRamBorder != null)
            {
                if (ramPercent >= 85)
                {
                    CardRamBorder.BorderBrush = (Brush)FindResource("RedAlert");
                    CardRamBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#291517"));
                }
                else if (ramPercent >= 65)
                {
                    CardRamBorder.BorderBrush = (Brush)FindResource("AmberWarn");
                    CardRamBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#261D15"));
                }
                else
                {
                    CardRamBorder.BorderBrush = (Brush)FindResource("BorderMuted");
                    CardRamBorder.Background = (Brush)FindResource("SurfaceContainer");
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
            if (TxtDeviceModel != null && (string.IsNullOrEmpty(TxtDeviceModel.Text) || TxtDeviceModel.Text == "Windows PC"))
            {
                TxtDeviceModel.Text = deviceModel;
            }

            if (PerfCpuInfo != null)
            {
                string cpuTempStr = cpuTemp.HasValue ? $"{cpuTemp.Value:F0}°C • " : "";
                PerfCpuInfo.Text = $"{cpuName} ({cpuTempStr}{cpuClock:F2} GHz • {cpuPercent:F0}%)";
            }

            if (PerfGpuInfo != null)
            {
                string gpuLoadStr = (gpuLoad.HasValue && gpuLoad.Value >= 0) ? $" • {gpuLoad.Value:F0}% Load" : "";
                string gpuTempStr = gpuTemp.HasValue ? $" ({gpuTemp.Value:F0}°C{gpuLoadStr})" : (gpuLoadStr.Length > 0 ? $" ({gpuLoadStr.TrimStart(' ', '•')})" : "");
                PerfGpuInfo.Text = $"{gpuName}{gpuTempStr}";
            }

            if (RowVram != null && PerfVramInfo != null)
            {
                if (vramTotal > 0)
                {
                    double usedGb = vramUsed / 1024.0;
                    double totalGb = vramTotal / 1024.0;
                    double pct = totalGb > 0 ? (usedGb / totalGb) * 100.0 : 0;
                    PerfVramInfo.Text = $"{usedGb:F1} GB / {totalGb:F1} GB ({pct:F0}%)";
                    RowVram.Visibility = Visibility.Visible;
                }
                else
                {
                    RowVram.Visibility = Visibility.Collapsed;
                }
            }

            if (PerfRamSpecs != null && (string.IsNullOrEmpty(PerfRamSpecs.Text) || PerfRamSpecs.Text == "RAM"))
            {
                PerfRamSpecs.Text = ramSpecs;
            }

            if (PerfNetDown != null) PerfNetDown.Text = $"↓ {downStr.Replace(" ", "")}";
            if (PerfNetUp != null) PerfNetUp.Text = $"↑ {upStr.Replace(" ", "")}";

            if (PerfPingInfo != null)
            {
                PerfPingInfo.Text = pingMs >= 0 ? $"• {pingMs} ms" : "";
            }

            if (PerfUptimeInfo != null)
            {
                PerfUptimeInfo.Text = uptime;
            }

            if (PerfPowerInfo != null && RowPowerBattery != null)
            {
                PerfPowerInfo.Text = powerStr;
            }

            if (topProcs.Length > 0 && ListTopProcesses != null)
            {
                ListTopProcesses.ItemsSource = topProcs.Select(p =>
                {
                    var (icon, friendlyName) = HardwareMonitorService.GetCachedProcessMetadata(p.processName, null);
                    string disp = !string.IsNullOrWhiteSpace(friendlyName) && !friendlyName.Equals(p.processName, StringComparison.OrdinalIgnoreCase)
                        ? friendlyName
                        : p.processName;
                    return new ProcessViewModel
                    {
                        ProcessName = p.processName,
                        DisplayName = disp,
                        RamMb = p.ramMb,
                        IconSource = icon
                    };
                }).ToList();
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

            // Real Resource Status calculation
            int loadPercent = (int)(ramPercent * 0.5 + cpuPercent * 0.5);
            if (loadPercent < 0) loadPercent = 0;
            if (loadPercent > 100) loadPercent = 100;

            TxtHealthPercent.Text = $"{loadPercent}%";
            UpdateTempoGauge(100 - loadPercent);

            if (loadPercent <= 50)
            {
                TxtHealthStatus.Text = (LocalizationManager.CurrentLanguage == "ar")
                    ? "استهلاك الموارد: منخفض ومستقر"
                    : "Resource Usage: Low & Optimal";
                DotHealthGlow.Fill = (SolidColorBrush)FindResource("TealHealth");
            }
            else if (loadPercent <= 80)
            {
                TxtHealthStatus.Text = (LocalizationManager.CurrentLanguage == "ar")
                    ? "استهلاك الموارد: متوسط"
                    : "Resource Usage: Moderate";
                DotHealthGlow.Fill = (SolidColorBrush)FindResource("AmberWarn");
            }
            else
            {
                TxtHealthStatus.Text = (LocalizationManager.CurrentLanguage == "ar")
                    ? "استهلاك الموارد: مرتفع"
                    : "Resource Usage: High Load";
                DotHealthGlow.Fill = (SolidColorBrush)FindResource("RedAlert");
            }

            // Health status dot on companion pill (Horizontal & Vertical)
            var pulseBrush = loadPercent >= 80 ? (SolidColorBrush)FindResource("RedAlert") :
                             loadPercent >= 50 ? (SolidColorBrush)FindResource("AmberWarn") :
                             (SolidColorBrush)FindResource("TealHealth");
            if (ToolbarPulseDotH != null) ToolbarPulseDotH.Fill = pulseBrush;
            if (ToolbarPulseDotV != null) ToolbarPulseDotV.Fill = pulseBrush;
        }


        // PR-U1: real 220-degree speedometer (prototype v16 geometry:
        // center 140,122 radius 96, needle -110 + value*2.2 degrees).
        // Score is honestly derived: 100 - measured CPU/RAM load.
        internal void UpdateTempoGauge(int score)
        {
            if (GaugeValue == null || GaugeNeedle == null) return;
            int v = Math.Clamp(score, 0, 100);
            if (TxtTempoScore != null) TxtTempoScore.Text = v.ToString();
            const double cx = 140, cy = 122, r = 96;
            double startRad = (-110 - 90) * Math.PI / 180.0;
            double endRad = (-110 + v * 2.2 - 90) * Math.PI / 180.0;
            var start = new System.Windows.Point(cx + r * Math.Cos(startRad), cy + r * Math.Sin(startRad));
            var end = new System.Windows.Point(cx + r * Math.Cos(endRad), cy + r * Math.Sin(endRad));
            var fig = new PathFigure { StartPoint = start, IsClosed = false };
            if (v > 0)
                fig.Segments.Add(new ArcSegment(end, new System.Windows.Size(r, r), 0,
                    v * 2.2 > 180, SweepDirection.Clockwise, true));
            GaugeValue.Data = new PathGeometry(new[] { fig });
            double needleRad = endRad;
            var tip = new System.Windows.Point(cx + 72 * Math.Cos(needleRad), cy + 72 * Math.Sin(needleRad));
            var tail = new System.Windows.Point(cx - 14 * Math.Cos(needleRad), cy - 14 * Math.Sin(needleRad));
            var nfig = new PathFigure { StartPoint = tail, IsClosed = false };
            nfig.Segments.Add(new LineSegment(tip, true));
            GaugeNeedle.Data = new PathGeometry(new[] { nfig });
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
                    TxtRecRecycleBinSize.Text = $"{info.TotalSizeMb:F1} MB";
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
                var (apps, boot) = await Task.Run(() =>
                {
                    var startupApps = _hardwareMonitor.GetStartupApps();
                    return (startupApps, _hardwareMonitor.GetBootPerformanceInfo(startupApps));
                });

                await Dispatcher.InvokeAsync(() =>
                {


                        int enabledCount = apps.Count(a => a.IsEnabled);
                        string countFormat = LocalizationManager.GetString(
                            "StartupActiveCountFormat",
                            LocalizationManager.CurrentLanguage == "ar" ? "{0} مفعّل" : "{0} Active");
                        try
                        {
                            TxtRecStartupCount.Text = System.Text.RegularExpressions.Regex.IsMatch(countFormat, @"\{\s*1[\s,:]")
                                ? string.Format(countFormat, enabledCount, boot.ActiveAppsDelaySeconds ?? 0)
                                : string.Format(countFormat, enabledCount);
                        }
                        catch (FormatException)
                        {
                            TxtRecStartupCount.Text = string.Format(LocalizationManager.CurrentLanguage == "ar" ? "{0} مفعّل" : "{0} Active", enabledCount);
                        }


                        // Populate Boot Diagnostics Pod
                        if (TxtBiosTimeVal != null) TxtBiosTimeVal.Text = boot.BiosTimeSeconds.HasValue ? $"{boot.BiosTimeSeconds.Value.ToString("F1", CultureInfo.InvariantCulture)}s" : "--";
                        if (TxtTotalBootVal != null) TxtTotalBootVal.Text = boot.MainPathBootSeconds.HasValue ? $"{boot.MainPathBootSeconds.Value.ToString("F1", CultureInfo.InvariantCulture)}s" : "--";
                        if (TxtAppsDelayVal != null) TxtAppsDelayVal.Text = (boot.IsMeasured && boot.ActiveAppsDelaySeconds.HasValue) ? $"+{boot.ActiveAppsDelaySeconds.Value.ToString("F1", CultureInfo.InvariantCulture)}s" : "--";
                        if (TxtBootAt != null) TxtBootAt.Text = boot.LastBootUpTime.HasValue ? string.Format(LocalizationManager.GetString("BootAtFormat", LocalizationManager.CurrentLanguage == "ar" ? "تم الإقلاع في {0}" : "Booted at {0}"), boot.LastBootUpTime.Value.ToString("g")) : "--";
                        if (TxtBootUptime != null) TxtBootUptime.Text = boot.Uptime.HasValue ? string.Format(LocalizationManager.GetString("BootUptimeFormat", LocalizationManager.CurrentLanguage == "ar" ? "وقت التشغيل: {0}" : "Uptime: {0}"), $"{(int)boot.Uptime.Value.TotalHours}h {boot.Uptime.Value.Minutes}m") : "--";

                        if (boot.IsMeasured && !string.IsNullOrWhiteSpace(boot.RatingText))
                        {
                            if (boot.IsCacheStale)
                            {
                                if (TxtBootRating != null)
                                {
                                    TxtBootRating.Text = $"{boot.RatingText}*";
                                    TxtBootRating.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)); // AmberWarn
                                }
                                if (BadgeBootRating != null)
                                {
                                    BadgeBootRating.Background = new SolidColorBrush(Color.FromArgb(0x20, 0xF5, 0x9E, 0x0B));
                                    BadgeBootRating.BorderBrush = new SolidColorBrush(Color.FromArgb(0x50, 0xF5, 0x9E, 0x0B));
                                    BadgeBootRating.ToolTip = LocalizationManager.GetString("BootStaleWarning", LocalizationManager.CurrentLanguage == "ar" ? "القياس من جلسة إقلاع سابقة" : "Measurement is from a previous boot session");
                                }
                            }
                            else
                            {
                                if (TxtBootRating != null)
                                {
                                    TxtBootRating.Text = boot.RatingText;
                                    TxtBootRating.Foreground = (boot.Rating == "Slow")
                                        ? new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)) // RedError
                                        : (boot.Rating == "Moderate")
                                            ? new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)) // AmberWarn
                                            : new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81)); // TealHealth
                                }
                                if (BadgeBootRating != null)
                                {
                                    Color ratingColor = (boot.Rating == "Slow")
                                        ? Color.FromRgb(0xEF, 0x44, 0x44)
                                        : (boot.Rating == "Moderate")
                                            ? Color.FromRgb(0xF5, 0x9E, 0x0B)
                                            : Color.FromRgb(0x10, 0xB9, 0x81);
                                    BadgeBootRating.Background = new SolidColorBrush(Color.FromArgb(0x20, ratingColor.R, ratingColor.G, ratingColor.B));
                                    BadgeBootRating.BorderBrush = new SolidColorBrush(Color.FromArgb(0x50, ratingColor.R, ratingColor.G, ratingColor.B));
                                    BadgeBootRating.ToolTip = LocalizationManager.GetString("BootMeasured", LocalizationManager.CurrentLanguage == "ar" ? "مقاس فعلياً" : "Measured");
                                }
                            }
                        }
                        else
                        {
                            if (TxtBootRating != null)
                            {
                                TxtBootRating.Text = LocalizationManager.GetString("BootNA", LocalizationManager.CurrentLanguage == "ar" ? "غير متوفر" : "N/A");
                                TxtBootRating.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8)); // TextMuted
                            }
                            if (BadgeBootRating != null)
                            {
                                BadgeBootRating.Background = new SolidColorBrush(Color.FromArgb(0x20, 0x64, 0x74, 0x8B));
                                BadgeBootRating.BorderBrush = new SolidColorBrush(Color.FromArgb(0x50, 0x64, 0x74, 0x8B));
                                BadgeBootRating.ToolTip = null;
                            }
                        }

                        if (TxtBootTip != null) TxtBootTip.Text = boot.Recommendation;

                        // Initialize Start With Windows checkbox
                        if (ChkStartWithWindows != null)
                        {
                            ChkStartWithWindows.IsChecked = HardwareMonitorService.IsRunAtStartupEnabled();
                        }
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("LoadStartupApps", ex);
            }
        }

        private async void LoadStorageDrivesFast()
        {
            try
            {
                var drives = await Task.Run(() => _hardwareMonitor.GetStorageMetricsWithDriveType());
                await Dispatcher.InvokeAsync(() =>
                {
                    ListStorageDrives.ItemsSource = drives.Select(d => new StorageDriveViewModel
                    {
                        DriveLetter = d.DriveLetter,
                        VolumeLabel = d.VolumeLabel,
                        TotalGb = d.TotalGb,
                        FreeGb = d.FreeGb,
                        UsedPercent = d.UsedPercent,
                        MediaType = d.MediaType
                    }).ToList();

                    var cDrive = drives.FirstOrDefault(d => d.DriveLetter.StartsWith("C", StringComparison.OrdinalIgnoreCase));
                    if (cDrive != null)
                    {
                        TxtStorageFree.Text = (LocalizationManager.CurrentLanguage == "ar")
                            ? $"\u200E{cDrive.FreeGb:F1} GB\u200E متاح"
                            : $"\u200E{cDrive.FreeGb:F1} GB\u200E Free";
                        ProgStorageUsed.Value = cDrive.UsedPercent;
                    }
                });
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
            if (sender is Button btn && btn.Tag is string toolKey)
            {
                string toolFileName = toolKey switch
                {
                    "taskmgr" => "taskmgr.exe",
                    "diskmgmt" => "diskmgmt.msc",
                    "resmon" => "resmon.exe",
                    "services" => "services.msc",
                    "devmgmt" => "devmgmt.msc",
                    "ncpa" => "ncpa.cpl",
                    _ => ""
                };
                string cmd = !string.IsNullOrEmpty(toolFileName) ? GetSystemTool(toolFileName) : "";

                bool isAr = (LocalizationManager.CurrentLanguage == "ar");
                string toolName = toolKey switch
                {
                    "taskmgr" => isAr ? "مدير المهام" : "Task Manager",
                    "diskmgmt" => isAr ? "إدارة الأقراص" : "Disk Management",
                    "resmon" => isAr ? "مراقب الموارد" : "Resource Monitor",
                    "services" => isAr ? "خدمات ويندوز" : "Services",
                    "devmgmt" => isAr ? "إدارة الأجهزة" : "Device Manager",
                    "ncpa" => isAr ? "محولات الشبكة" : "Network Connections",
                    _ => isAr ? "الأداة" : "Tool"
                };

                if (!string.IsNullOrEmpty(cmd))
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo { FileName = cmd, UseShellExecute = true });
                        ShowToast(isAr ? $"تم فتح {toolName}" : $"{toolName} opened", false);
                    }
                    catch (Exception ex)
                    {
                        ShowToast(isAr ? $"تعذر الفتح: {ex.Message}" : $"Could not open: {ex.Message}", true);
                    }
                }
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



        private async void BtnDisableStartupApp_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.DataContext is StartupAppItem app)
            {
                bool isAr = (LocalizationManager.CurrentLanguage == "ar");

                if (app.IsSystemManaged)
                {
                    ShowToast(isAr
                        ? "خدمة أمان محمية: يديرها نظام ويندوز مباشرة ولا يمكن إيقافها."
                        : "Protected system service: Managed directly by Windows OS and cannot be stopped.", false);
                    return;
                }

                // If currently disabled, re-enable it directly
                if (!app.IsEnabled)
                {
                    btn.IsEnabled = false;
                    bool okEnable;
                    try
                    {
                        okEnable = await Task.Run(() => _hardwareMonitor.ToggleStartupApp(app));
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        LogError("BtnDisableStartupApp.Enable", ex);
                        okEnable = false;
                    }
                    finally
                    {
                        btn.IsEnabled = true;
                    }

                    if (okEnable)
                    {
                        ShowToast(isAr ? $"تم تفعيل {app.DisplayName}" : $"{app.DisplayName} enabled", false);
                        LoadStartupApps();
                    }
                    else
                    {
                        ShowToast(isAr ? $"تعذر تفعيل {app.DisplayName}. قد يتطلب صلاحيات مسؤول." : $"Unable to enable {app.DisplayName}. Administrator privileges may be required.", true);
                    }
                    return;
                }

                // Check for Security / System sensitive applications
                bool isSecurityApp = app.IsSecurityApp;

                string securityNotice = isSecurityApp
                    ? (isAr ? "\n\n⚠️ تحذير أمني شديد: هذا البرنامج يبدو مرتبطاً بالحماية أو مكافحة الفيروسات! تعطيله قد يؤثر على أمان النظام."
                            : "\n\n⚠️ High Security Warning: This application appears to be security/antivirus related! Disabling it may compromise system safety.")
                    : "";

                string title = isAr ? "إيقاف برنامج بدء التشغيل" : "Disable Startup App";
                string msg = isAr
                    ? $"هل تريد إيقاف تشغيل {app.DisplayName} تلقائياً عند فتح الجهاز؟" + securityNotice
                    : $"Stop {app.DisplayName} from starting automatically with Windows?" + securityNotice;

                var confirm = MessageBox.Show(
                    msg,
                    title,
                    MessageBoxButton.YesNo,
                    isSecurityApp ? MessageBoxImage.Warning : MessageBoxImage.Question,
                    MessageBoxResult.No);

                if (confirm != MessageBoxResult.Yes) return;

                btn.IsEnabled = false;
                bool ok;
                try
                {
                    ok = await Task.Run(() => _hardwareMonitor.ToggleStartupApp(app));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    LogError("BtnDisableStartupApp.Disable", ex);
                    ok = false;
                }
                finally
                {
                    btn.IsEnabled = true;
                }

                if (ok)
                {
                    ShowToast(isAr ? $"تم تعطيل {app.DisplayName}" : $"{app.DisplayName} disabled", false);
                    LoadStartupApps();
                }
                else
                {
                    ShowToast(isAr ? $"تعذر تغيير حالة {app.DisplayName}. قد يتطلب صلاحيات مسؤول." : $"Unable to update {app.DisplayName}. Administrator privileges may be required.", true);
                }
            }
        }

        #endregion

        #region Cleanup Handlers & Recommendations

        public async void BtnHeroOptimize_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn != null) btn.IsEnabled = false;
            // PR-U1: inline state in the button itself (PC Manager
            // pattern), no floating toast for Boost.
            if (TxtHeroOptimize != null)
                TxtHeroOptimize.Text = LocalizationManager.GetString(
                    "OverviewBoosting", "Working\u2026");

            try
            {
                var ramRes = await Task.Run(async () =>
                {
                    var ram = _cleanupService.TurboRamBoost();
                    await Task.Delay(350);
                    return ram;
                });

                if (TxtHeroOptimize != null)
                    TxtHeroOptimize.Text = "\u2713 " + LocalizationManager.GetString(
                        "OverviewBoosted", "Performance boosted");
                if (TxtOverviewHeroSub != null)
                    TxtOverviewHeroSub.Text = (LocalizationManager.CurrentLanguage == "ar")
                        ? $"تم تحرير \u200E{ramRes.ReclaimedMb:F1} MB\u200E من الرام"
                        : $"\u200E{ramRes.ReclaimedMb:F1} MB\u200E of RAM was released";

                FetchTelemetryAsync();
                LoadStorageDrivesFast();
                LoadRecycleBinInfo();
                TxtRecTempSize.Text = (LocalizationManager.CurrentLanguage == "ar") ? "تم التنظيف" : "Cleaned";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnHeroOptimize", ex);
                ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تعذر إكمال التسريع. تم تسجيل الخطأ." : "Optimization failed. The error was logged.", true);
            }
            finally
            {
                if (btn != null) btn.IsEnabled = true;
                _ = Task.Delay(4200).ContinueWith(_ =>
                    Dispatcher.InvokeAsync(() =>
                    {
                        if (TxtHeroOptimize != null)
                            TxtHeroOptimize.Text = LocalizationManager.GetString(
                                "BtnBoostNow", "Boost & clean");
                        if (TxtOverviewHeroSub != null)
                            TxtOverviewHeroSub.Text = LocalizationManager.GetString(
                                "OverviewHeroSub", "");
                    }));
            }
        }

        private void BtnApplyTempClean_Click(object sender, RoutedEventArgs e)
        {
            BtnQuickClean_Click(sender, e);
        }

        private void BtnApplyStartup_Click(object sender, RoutedEventArgs e)
        {
            SelectTab("Settings");
        }

        private void BtnApplyRecycleBin_Click(object sender, RoutedEventArgs e)
        {
            BtnEmptyRecycleBin_Click(sender, e);
        }

        private async void BtnScanAll_Click(object sender, RoutedEventArgs e)
        {
            BtnScanAll.IsEnabled = false;
            TxtScanSummary.Text = (LocalizationManager.CurrentLanguage == "ar") ? "جاري فحص الجهاز..." : "Scanning PC...";

            try
            {
                var summary = await Task.Run(() => _cleanupService.ScanAllCaches());
                await Dispatcher.InvokeAsync(() =>
                {
                    TxtDevDetails.Text = (LocalizationManager.CurrentLanguage == "ar") ? $"npm, NuGet, pip ({summary.DevCacheFiles} ملف، \u200E{summary.DevCacheMb:F1} MB\u200E)" : $"npm, NuGet, pip ({summary.DevCacheFiles} files, \u200E{summary.DevCacheMb:F1} MB\u200E)";
                    TxtScanSummary.Text = (LocalizationManager.CurrentLanguage == "ar") ? $"المخلفات: \u200E{summary.TotalMb:F1} MB\u200E ({summary.TotalItems} ملف)" : $"Found: \u200E{summary.TotalMb:F1} MB\u200E ({summary.TotalItems} files)";
                    TxtTargetFilesSize.Text = $"{summary.TotalMb:F1} MB";
                    TxtRecTempSize.Text = $"{summary.TempMb:F1} MB";
                    TxtRecRecycleBinSize.Text = $"{summary.RecycleBinMb:F1} MB";
                    ShowToast((LocalizationManager.CurrentLanguage == "ar") ? $"اكتمل الفحص: \u200E{summary.TotalMb:F1} MB\u200E جاهزة للتنظيف" : $"Scan complete: \u200E{summary.TotalMb:F1} MB\u200E to clean", false);
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnScanAll", ex);
                TxtScanSummary.Text = (LocalizationManager.CurrentLanguage == "ar") ? "تعذر إكمال الفحص" : "Scan failed";
                ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تعذر إكمال الفحص. تم تسجيل الخطأ." : "Scan failed. The error was logged.", true);
            }
            finally
            {
                BtnScanAll.IsEnabled = true;
            }
        }

        private void BtnQuickClean_Click(object sender,
            RoutedEventArgs e)
        {
            // Slice 7: silent QuickClean is gone. Cleaning requires
            // the Smart Care scan + exact preview + confirmation.
            SelectTab("Optimize");
            ShowToast(LocalizationManager.GetString(
                "SmartCareUsePreview",
                "Use Smart Care: scan, preview the exact diff, "
                + "then apply. Nothing deletes silently."),
                false);
        }

        private async void BtnEmptyRecycleBin_Click(object sender, RoutedEventArgs e)
        {
            RecycleBinInfo before;
            try
            {
                before = await Task.Run(() => _cleanupService.QueryRecycleBin());
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnEmptyRecycleBin.Query", ex);
                ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تعذر قراءة سلة المحذوفات. تم تسجيل الخطأ." : "Reading the Recycle Bin failed. The error was logged.", true);
                return;
            }
            if (before.ItemCount == 0)
            {
                ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "سلة المحذوفات فارغة بالفعل (0 عنصر)." : "Recycle Bin is already empty (0 items).", false);
                return;
            }

            string title = (LocalizationManager.CurrentLanguage == "ar") ? "تفريغ سلة المحذوفات" : "Empty Recycle Bin";
            string msg = (LocalizationManager.CurrentLanguage == "ar")
                ? $"هل تريد تفريغ سلة المحذوفات نهائياً؟\n({before.ItemCount:N0} عنصر — {LocalizationManager.FormatMb(before.TotalSizeMb)})"
                : $"Permanently empty the Recycle Bin?\n({before.ItemCount:N0} items — {LocalizationManager.FormatMb(before.TotalSizeMb)})";

            var confirm = MessageBox.Show(
                msg,
                title,
                MessageBoxButton.OKCancel,
                MessageBoxImage.Warning,
                MessageBoxResult.Cancel);

            if (confirm != MessageBoxResult.OK) return;

            var btn = sender as Button;
            if (btn != null) btn.IsEnabled = false;
            try
            {
                var res = await Task.Run(() => _cleanupService.EmptyRecycleBin());
                ShowToast(res.Message, !res.Success);
                LoadRecycleBinInfo();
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

        private void BtnBrowserClean_Click(object sender, RoutedEventArgs e)
        {
            SelectTab("Optimize");
            ShowToast(LocalizationManager.GetString(
                "SmartCareUsePreview",
                "Use Smart Care: scan, preview the exact diff, "
                + "then apply. Nothing deletes silently."),
                false);
        }

        private void BtnDevClean_Click(object sender, RoutedEventArgs e)
        {
            SelectTab("Optimize");
            ShowToast(LocalizationManager.GetString(
                "SmartCareUsePreview",
                "Use Smart Care: scan, preview the exact diff, "
                + "then apply. Nothing deletes silently."),
                false);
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

                var brush = (SolidColorBrush)FindResource(isWarning ? "AmberWarn" : "TealHealth");
                string iconData = isWarning
                    ? "M12,2 C6.48,2 2,6.48 2,12 C2,17.52 6.48,22 12,22 C17.52,22 22,17.52 22,12 C22,6.48 17.52,2 12,2 Z M13,17 L11,17 L11,15 L13,15 L13,17 Z M13,13 L11,13 L11,7 L13,7 L13,13 Z"
                    : "M12,2 C6.48,2 2,6.48 2,12 C2,17.52 6.48,22 12,22 C17.52,22 22,17.52 22,12 C22,6.48 17.52,2 12,2 Z M10,17 L5,12 L6.41,10.59 L10,14.17 L17.59,6.58 L19,8 L10,17 Z";

                _toastTimer?.Stop();

                    ToastText.Text = message;
                    ToastText.Foreground = brush;
                    ToastBanner.BorderBrush = brush;
                    ToastBanner.Background = new SolidColorBrush(Color.FromArgb(248, 20, 24, 32));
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
            _isToolbarEnabled = true;
            UpdateToolbarSettingsUI();
            SaveSettings();
            ShowToolbarView();
            ShowToast((LocalizationManager.CurrentLanguage == "ar") ? "تم التبديل إلى الشريط المصغر" : "Switched to Mini Bar", false);
        }

        private void BtnToggleToolbar_Click(object sender, RoutedEventArgs e)
        {
            _isToolbarEnabled = !_isToolbarEnabled;
            UpdateToolbarSettingsUI();
            SaveSettings();
            ShowToast(_isToolbarEnabled ? ((LocalizationManager.CurrentLanguage == "ar") ? "تم تفعيل الشريط المصغر" : "Mini Bar enabled") : ((LocalizationManager.CurrentLanguage == "ar") ? "تم إيقاف الشريط المصغر" : "Mini Bar disabled"), false);
        }

        private void UpdateToolbarSettingsUI()
        {
            if (_isToolbarEnabled)
            {
                BtnToggleToolbar.Content = (LocalizationManager.CurrentLanguage == "ar") ? "مفعّل" : "Enabled";
                BtnToggleToolbar.Foreground = (SolidColorBrush)FindResource("TealHealth");
                ToolbarPlacementPanel.Visibility = Visibility.Visible;
            }
            else
            {
                BtnToggleToolbar.Content = (LocalizationManager.CurrentLanguage == "ar") ? "معطّل" : "Disabled";
                BtnToggleToolbar.Foreground = (SolidColorBrush)FindResource("TextMuted");
                ToolbarPlacementPanel.Visibility = Visibility.Collapsed;
            }

            // Update Active highlights for the 2 dock placement buttons
            var activeBorder = (SolidColorBrush)FindResource("PrimaryCobalt");
            var activeBg = new SolidColorBrush(Color.FromArgb(255, 34, 38, 49));
            var normalBorder = (SolidColorBrush)FindResource("BorderMuted");
            var normalBg = new SolidColorBrush(Color.FromArgb(255, 22, 25, 34));

            if (BtnDockTop != null)
            {
                bool isTop = _toolbarDock == DockPosition.TopToolbar;
                BtnDockTop.BorderBrush = isTop ? activeBorder : normalBorder;
                BtnDockTop.Background = isTop ? activeBg : normalBg;
                BtnDockTop.Foreground = isTop ? (SolidColorBrush)FindResource("PrimaryAccent") : (SolidColorBrush)FindResource("TextSecondary");
            }
            if (BtnDockSide != null)
            {
                bool isSide = _toolbarDock == DockPosition.Side;
                BtnDockSide.BorderBrush = isSide ? activeBorder : normalBorder;
                BtnDockSide.Background = isSide ? activeBg : normalBg;
                BtnDockSide.Foreground = isSide ? (SolidColorBrush)FindResource("PrimaryAccent") : (SolidColorBrush)FindResource("TextSecondary");
            }
        }

        private void SetDock_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string mode)
            {
                _toolbarDock = (mode == "Side") ? DockPosition.Side : DockPosition.TopToolbar;

                UpdateToolbarSettingsUI();
                SaveSettings();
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

                // 3. Toolbar Pod Border Ripple: Subtle emerald glow ripple across the border
                var borderAnim = new ColorAnimation
                {
                    From = Color.FromRgb(0x2E, 0x3A, 0x52),
                    To = Color.FromRgb(0x10, 0xB9, 0x81),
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

            // Flash Electric Blue on Floating Pill Glow
            if (ToolbarGlowH != null)
            {
                var flashAnim = new ColorAnimation(Color.FromRgb(0x00, 0xE5, 0xFF), TimeSpan.FromMilliseconds(180))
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
                    _cleanupService.TurboRamBoost();

                    // Allow 350ms for Windows Memory Manager and filesystem to stabilize
                    await Task.Delay(350);
                });

                // Live update telemetry & counters without toast banners
                FetchTelemetryAsync();
                LoadStorageDrivesFast();
                LoadRecycleBinInfo();
                TxtRecTempSize.Text = (LocalizationManager.CurrentLanguage == "ar") ? "تم التنظيف" : "Cleaned";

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
                    _toolbarDock = DockPosition.TopToolbar;
                    ShowToolbarView();
                }
                else if (this.Left + this.Width > wa.right - 50)
                {
                    _toolbarDock = DockPosition.Side;
                    ShowToolbarView();
                }

                SaveSettings();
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
            menu.Items.Add(isAr ? "Smart Care (فحص ومعاينة)" : "Smart Care (scan & preview)", null, (s, e) => {
                this.Show();
                this.WindowState = WindowState.Normal;
                ShowDashboardView();
                SelectTab("Optimize");
                this.Activate();
            });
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
                        _selectedTheme = string.IsNullOrWhiteSpace(s.SelectedTheme) ? "dark" : s.SelectedTheme;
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
        {
            _selectedLanguage = "en";
            LocalizationManager.SetLanguage("en");
            SaveSettings();
            ApplyLanguageUi("en");
        }

        private void BtnLangArabic_Click(object sender, RoutedEventArgs e)
        {
            _selectedLanguage = "ar";
            LocalizationManager.SetLanguage("ar");
            SaveSettings();
            ApplyLanguageUi("ar");
        }

        public void ApplyLanguageUi(string lang)
        {
            bool isAr = string.Equals(lang, "ar", StringComparison.OrdinalIgnoreCase);
            var dir = isAr ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

            try
            {
                string dictUri = isAr
                    ? "pack://application:,,,/Tempo;component/Resources/Strings.ar.xaml"
                    : "pack://application:,,,/Tempo;component/Resources/Strings.en.xaml";
                var newDict = new ResourceDictionary { Source = new Uri(dictUri, UriKind.RelativeOrAbsolute) };
                var existing = this.Resources.MergedDictionaries
                    .FirstOrDefault(d => d.Source != null && d.Source.OriginalString.Contains("Strings."));
                if (existing != null)
                {
                    int idx = this.Resources.MergedDictionaries.IndexOf(existing);
                    this.Resources.MergedDictionaries[idx] = newDict;
                }
                else
                {
                    this.Resources.MergedDictionaries.Add(newDict);
                }
            }
            catch { }

            // Keep Window Chrome Header stable (Window controls stay anchored on the right)
            if (DashboardHeader != null) DashboardHeader.FlowDirection = FlowDirection.LeftToRight;

            // Content Area flows naturally in the selected language (LTR for English, RTL for Arabic)
            if (MainContentGrid != null) MainContentGrid.FlowDirection = dir;
            if (ToastBanner != null) ToastBanner.FlowDirection = dir;
            if (CompanionBarHorizontal != null) CompanionBarHorizontal.FlowDirection = dir;
            if (CompanionBarVertical != null) CompanionBarVertical.FlowDirection = dir;
            if (UpdateModalOverlay != null) UpdateModalOverlay.FlowDirection = dir;

            // Update System Tray menu texts
            UpdateTrayMenu();

            if (ProgCpuPercent != null) ProgCpuPercent.FlowDirection = dir;
            if (ProgRamPercent != null) ProgRamPercent.FlowDirection = dir;
            if (ProgStorageUsed != null) ProgStorageUsed.FlowDirection = dir;

            if (BorderNavRail != null)
            {
                BorderNavRail.BorderThickness = isAr ? new Thickness(1, 0, 0, 0) : new Thickness(0, 0, 1, 0);
                BorderNavRail.CornerRadius = isAr ? new CornerRadius(0, 0, 10, 0) : new CornerRadius(0, 0, 0, 10);
            }

            var indAlign = isAr ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            foreach (var ind in ShellIndicators())
                ind.HorizontalAlignment = indAlign;

            // Highlight active language button in Settings
            var activeBg = (Brush)FindResource("PrimaryCobalt");
            var inactiveBg = (Brush)FindResource("SurfaceContainer");
            var activeFg = Brushes.White;
            var inactiveFg = (Brush)FindResource("TextSecondary");

            if (BtnLangEnglish != null)
            {
                BtnLangEnglish.Background = isAr ? inactiveBg : activeBg;
                BtnLangEnglish.Foreground = isAr ? inactiveFg : activeFg;
            }
            if (BtnLangArabic != null)
            {
                BtnLangArabic.Background = isAr ? activeBg : inactiveBg;
                BtnLangArabic.Foreground = isAr ? activeFg : inactiveFg;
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
            }
        }

        #endregion

        #region Running Processes & RAM Manager

        private List<RunningProcessItem> _allProcesses = new();
        private string _processSearchFilter = "";
        private bool _isLoadingProcesses = false;

        public async void LoadRunningProcessesFast()
        {
            if (_isLoadingProcesses) return;
            _isLoadingProcesses = true;

            try
            {
                var procs = await Task.Run(() => _hardwareMonitor.GetAllRunningProcesses());
                await Dispatcher.InvokeAsync(() =>
                {
                            _allProcesses = procs;
                            bool isAr = LocalizationManager.CurrentLanguage == "ar";
                            double totalRamConsumed = procs.Sum(p => p.RamMb);
                            string ramSummary = totalRamConsumed >= 1024.0
                                ? $"{(totalRamConsumed / 1024.0):F2} GB"
                                : $"{totalRamConsumed:F1} MB";

                            TxtProcessesSummary.Text = isAr
                                ? $"البرامج والتطبيقات الشغالة: {procs.Count} برنامج • إجمالي الاستهلاك: {ramSummary}"
                                : $"Running Applications: {procs.Count} apps • Total RAM: {ramSummary}";

                            ApplyProcessFilter();
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("LoadProcessesAsync", ex);
            }
            finally
            {
                _isLoadingProcesses = false;
            }
        }

        private void ApplyProcessFilter()
        {
            var filtered = string.IsNullOrWhiteSpace(_processSearchFilter)
                ? _allProcesses
                : _allProcesses.Where(p =>
                    p.DisplayName.Contains(_processSearchFilter, StringComparison.OrdinalIgnoreCase) ||
                    p.MainProcessName.Contains(_processSearchFilter, StringComparison.OrdinalIgnoreCase) ||
                    p.AssociatedProcesses.Any(ap => ap.Contains(_processSearchFilter, StringComparison.OrdinalIgnoreCase))).ToList();

            ListAllProcesses.ItemsSource = filtered;
            TxtNoProcessesMsg.Visibility = (filtered.Count == 0 && _allProcesses.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
        }

        private void TxtSearchProcess_TextChanged(object sender, TextChangedEventArgs e)
        {
            _processSearchFilter = TxtSearchProcess.Text.Trim();
            TxtSearchPlaceholder.Visibility = string.IsNullOrEmpty(TxtSearchProcess.Text) ? Visibility.Visible : Visibility.Collapsed;
            BtnClearSearch.Visibility = string.IsNullOrEmpty(TxtSearchProcess.Text) ? Visibility.Collapsed : Visibility.Visible;
            ApplyProcessFilter();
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
            var btn = sender as Button;

            var appItem = (sender as FrameworkElement)?.DataContext as RunningProcessItem;
            if (appItem == null)
            {
                string? procNames = (sender as FrameworkElement)?.Tag?.ToString();
                appItem = _allProcesses.FirstOrDefault(p =>
                    p.ProcessNamesTag.Equals(procNames, StringComparison.OrdinalIgnoreCase) ||
                    p.MainProcessName.Equals(procNames, StringComparison.OrdinalIgnoreCase));
            }

            bool isAr = LocalizationManager.CurrentLanguage == "ar";
            if (appItem == null || appItem.Instances.Count == 0)
            {
                ShowToast(isAr ? "العملية لم تعد تعمل." : "Process is no longer running.", true);
                LoadRunningProcessesFast();
                return;
            }

            string appDisplay = appItem.DisplayName;
            int instanceCount = appItem.Instances.Count;

            string title = LocalizationManager.GetString("EndTaskConfirmTitle", isAr ? "إنهاء المهمة" : "End Task");
            string bodyFormat = LocalizationManager.GetString("EndTaskConfirmBody",
                isAr
                    ? "سيتم إغلاق {0} ({1} نسخة معروضة بالضبط). أي عمل غير محفوظ سيضيع. هل تريد المتابعة؟"
                    : "This will close {0} (exactly {1} displayed instance(s)). Unsaved work will be lost. Continue?");
            var confirm = MessageBox.Show(
                string.Format(bodyFormat, appDisplay, instanceCount),
                title,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;

            if (btn != null) btn.IsEnabled = false;
            var captured = appItem.Instances.ToList();
            try
            {
                var (success, freedMb, message) = await Task.Run(() => _hardwareMonitor.TerminateProcesses(captured));
                if (success)
                {
                    string toast = isAr
                        ? $"تم إغلاق {appDisplay} • تم توفير {freedMb:F1} ميجابايت"
                        : $"Closed {appDisplay} • Freed {freedMb:F1} MB";
                    ShowToast(toast, false);
                    LoadRunningProcessesFast();
                    FetchTelemetryAsync();
                }
                else
                {
                    ShowToast(message, true);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("BtnEndTask", ex);
                ShowToast(isAr ? "تعذر إنهاء المهمة. تم تسجيل الخطأ." : "End Task failed. The error was logged.", true);
            }
            finally
            {
                if (btn != null) btn.IsEnabled = true;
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

        private void SettingsRestore_Click(object sender, RoutedEventArgs e)
            => SelectShellSection("Protection", "RestoreHistory");

        private void BtnCopyDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var (totalGb, usedGb, _, pct) = _hardwareMonitor.GetRamMetrics();
                var (cpuPct, _, _) = _hardwareMonitor.GetCpuMetrics();
                Clipboard.SetText($"Tempo v{UpdateService.GetCurrentVersion()} | OS: {Environment.OSVersion.VersionString} | RAM: {usedGb:F1}GB/{totalGb:F1}GB ({pct:F0}%) | CPU: {cpuPct:F0}%");
                if (sender is Button b) b.Content = LocalizationManager.GetString("FeedbackDiagnosticsCopied", "✓ Diagnostics copied");
            }
            catch (Exception ex) { LogError("CopyDiagnostics", ex); }
        }

        private async void BtnSubmitFeedback_Click(object sender, RoutedEventArgs e)
        {
            string message = TxtFeedbackMessage?.Text?.Trim() ?? "";
            bool isAr = LocalizationManager.CurrentLanguage == "ar";

            if (string.IsNullOrWhiteSpace(message))
            {
                string warn = LocalizationManager.GetString("FeedbackEmptyWarning", "Please type your feedback message before sending.");
                ShowToast(warn, true);
                TxtFeedbackMessage?.Focus();
                return;
            }

            string senderContact = TxtFeedbackSender?.Text?.Trim() ?? "";
            string category = "General Feedback";
            if (RadioFeedbackBug?.IsChecked == true) category = "Bug Report";
            else if (RadioFeedbackFeature?.IsChecked == true) category = "Feature Request";

            string hardwareInfo = "None";
            if (ChkIncludeSpecs?.IsChecked == true)
            {
                try
                {
                    var (totalGb, usedGb, _, pct) = _hardwareMonitor.GetRamMetrics();
                    var (cpuPct, _, _) = _hardwareMonitor.GetCpuMetrics();
                    hardwareInfo = $"App: v{UpdateService.GetCurrentVersion()} | OS: {Environment.OSVersion.VersionString} ({(Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit")}) | RAM: {usedGb:F1}GB/{totalGb:F1}GB ({pct:F0}%) | CPU: {cpuPct:F0}%";
                }
                catch (Exception ex)
                {
                    LogError("FeedbackHardwareSpecs", ex);
                }
            }

            if (BtnSubmitFeedback != null)
            {
                BtnSubmitFeedback.IsEnabled = false;
                BtnSubmitFeedback.Opacity = 0.6;
            }

            try
            {
                var payload = new Dictionary<string, string>
                {
                    { "_subject", $"[Tempo App Feedback] {category}" + (string.IsNullOrWhiteSpace(senderContact) ? "" : $" from {senderContact}") },
                    { "category", category },
                    { "sender", string.IsNullOrWhiteSpace(senderContact) ? "Tempo Desktop User" : senderContact },
                    { "message", message },
                    { "hardware", hardwareInfo },
                    { "_captcha", "false" },
                    { "_template", "table" }
                };

                string json = JsonSerializer.Serialize(payload);
                using var request = new HttpRequestMessage(HttpMethod.Post, GetFeedbackApiUrl());
                request.Headers.Add("Accept", "application/json");
                request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

                var response = await _feedbackHttpClient.SendAsync(request);
                string responseBody = await response.Content.ReadAsStringAsync();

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
                    catch (Exception ex) when (ex is JsonException)
                    {
                        LogError("FeedbackResponseJson", ex);
                    }
                }

                if (isSuccess)
                {
                    string success = LocalizationManager.GetString(
                        "FeedbackSentSuccess",
                        isAr ? "شكراً لك! تم إرسال ملاحظتك بنجاح وبشكل فوري." : "Thank you! Your feedback has been sent directly.");
                    ShowToast(success, false);

                    if (TxtFeedbackMessage != null) TxtFeedbackMessage.Text = "";
                    if (TxtFeedbackSender != null) TxtFeedbackSender.Text = "";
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
                    BtnSubmitFeedback.IsEnabled = true;
                    BtnSubmitFeedback.Opacity = 1.0;
                }
            }
        }

        #endregion
    }
}
