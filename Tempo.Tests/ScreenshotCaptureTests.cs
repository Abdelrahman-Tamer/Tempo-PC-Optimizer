using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Tempo;
using Tempo.Models;
using Tempo.Services;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;
using Tempo.ViewModels;
using Xunit;

namespace Tempo.Tests
{
    // LocalUI: renders the real WPF MainWindow at 520x826 (1040x1652 @ 192 DPI)
    // and both Mini Bars across Dark/Light and EN/AR into gitignored
    // scratch/v3-rebuild/task-12/screenshots/. CI excludes Category=LocalUI (ADR 0001).
    [Collection("LocalizationState")]
    [Trait("Category", "LocalUI")]
    public class ScreenshotCaptureTests
    {
        private static readonly string[] Themes = { "dark", "light" };
        private static readonly string[] Languages = { "en", "ar" };

        private static readonly string[] ExpectedFilesPerVariant =
        {
            "01_home.png",
            "02_clean_cleaner.png",
            "03_clean_boot.png",
            "04_tune_privacy.png",
            "05_tune_services.png",
            "06_tune_profiles.png",
            "07_tune_debloat.png",
            "08_tune_history.png",
            "09_apps_running.png",
            "10_apps_gaming.png",
            "11_apps_winget.png",
            "12_hardware.png",
            "13_settings.png",
            "14_feedback.png",
            "15_minibar_top.png",
            "16_minibar_side.png"
        };

        [Fact]
        public void GenerateFreshShowcaseScreenshots()
        {
            string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
            string screenshotsRoot = Path.Combine(repoRoot, "scratch", "v3-rebuild", "task-12", "screenshots");
            if (Directory.Exists(screenshotsRoot))
            {
                Directory.Delete(screenshotsRoot, recursive: true);
            }
            Directory.CreateDirectory(screenshotsRoot);

            string settingsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Tempo",
                "settings.json");
            bool hadSettings = File.Exists(settingsPath);
            string? priorSettings = hadSettings ? File.ReadAllText(settingsPath) : null;

            string prevLang = LocalizationManager.CurrentLanguage;
            string prevTheme = ThemeManager.CurrentTheme;

            try
            {
                WpfStaRunner.Run(() =>
                {
                    Application.Current!.ShutdownMode = ShutdownMode.OnExplicitShutdown;

                    var win = new MainWindow
                    {
                        IsShowcaseMode = true,
                        ShowInTaskbar = false,
                        Left = -3000,
                        Top = -3000,
                        Width = 520.0,
                        Height = 826.0
                    };
                    win.PauseBackgroundTimers();
                    win.Show();
                    WaitDispatcher(400);

                    try
                    {
                        SeedViewModelsOnce(win);

                        foreach (string theme in Themes)
                        {
                            win.ApplyTheme(theme);
                            foreach (string lang in Languages)
                            {
                                string variantDir = Path.Combine(screenshotsRoot, theme, lang);
                                Directory.CreateDirectory(variantDir);
                                CaptureSuiteForVariant(win, lang, variantDir);
                            }
                        }
                    }
                    finally
                    {
                        win.Close();
                    }
                });
            }
            finally
            {
                if (hadSettings && priorSettings != null)
                {
                    File.WriteAllText(settingsPath, priorSettings);
                }
                else if (!hadSettings && File.Exists(settingsPath))
                {
                    File.Delete(settingsPath);
                }

                WpfStaRunner.Run(() =>
                {
                    LocalizationManager.Initialize(prevLang);
                    ThemeManager.Initialize(prevTheme);
                });
            }

            int totalVerified = 0;
            foreach (string theme in Themes)
            {
                foreach (string lang in Languages)
                {
                    foreach (string fileName in ExpectedFilesPerVariant)
                    {
                        string path = Path.Combine(screenshotsRoot, theme, lang, fileName);
                        Assert.True(File.Exists(path), $"Expected screenshot missing: {path}");
                        byte[] bytes = File.ReadAllBytes(path);
                        Assert.True(bytes.Length > 1024, $"Screenshot unexpectedly small ({bytes.Length} bytes): {path}");
                        Assert.Equal(0x89, bytes[0]);
                        Assert.Equal((byte)'P', bytes[1]);
                        Assert.Equal((byte)'N', bytes[2]);
                        Assert.Equal((byte)'G', bytes[3]);
                        totalVerified++;
                    }
                }
            }

            Assert.Equal(64, totalVerified);
        }

        private static void SeedViewModelsOnce(MainWindow win)
        {
            // Tune: Privacy, Services, Power Plans
            win.TuneViewModel.PrivacyTweaks.Clear();
            foreach (var def in TuneViewModel.BuildDefaultPrivacyDefinitions())
            {
                bool enabled = def.TweakId is "advertising-id-off" or "telemetry-required-only";
                win.TuneViewModel.PrivacyTweaks.Add(def.ToModel(enabled, new StateValue.Missing(), isPortableMode: false));
            }

            win.TuneViewModel.SafeServices.Clear();
            foreach (var svc in TuneCatalog.SafeServices)
            {
                win.TuneViewModel.SafeServices.Add(
                    SafeServiceModel.Create(svc, "automatic", true, true, false, canRestore: svc.ServiceName == "Spooler"));
            }

            win.TuneViewModel.PowerPlans.Clear();
            win.TuneViewModel.PowerPlans.Add(new PowerPlanModel(Guid.NewGuid(), "Balanced", true));
            win.TuneViewModel.PowerPlans.Add(new PowerPlanModel(Guid.NewGuid(), "High performance", false));
            win.TuneViewModel.PowerPlans.Add(new PowerPlanModel(Guid.NewGuid(), "Power saver", false));

            // Debloat & Restore History
            win.DebloatHistoryViewModel.DebloatItems.Clear();
            win.DebloatHistoryViewModel.DebloatItems.Add(new DebloatAppItemModel
            {
                PackageName = "Microsoft.BingNews",
                PackageFamilyName = "Microsoft.BingNews_8wekyb3d8bbwe",
                PackageFullName = "Microsoft.BingNews_4.55.12345.0_x64__8wekyb3d8bbwe",
                Version = "4.55.12345.0",
                DisplayNameEn = "Microsoft News",
                DisplayNameAr = "أخبار Microsoft",
                ReinstallReference = "Microsoft Store / winget install 9WZDNCRFHVFW"
            });
            win.DebloatHistoryViewModel.DebloatItems.Add(new DebloatAppItemModel
            {
                PackageName = "Clipchamp.Clipchamp",
                PackageFamilyName = "Clipchamp.Clipchamp_yxz26nhyzhsrt",
                PackageFullName = "Clipchamp.Clipchamp_3.0.10000.0_x64__yxz26nhyzhsrt",
                Version = "3.0.10000.0",
                DisplayNameEn = "Microsoft Clipchamp",
                DisplayNameAr = "Microsoft Clipchamp",
                ReinstallReference = "Microsoft Store / winget install 9P1J8S7CCWWT"
            });

            var now = DateTimeOffset.UtcNow;
            win.DebloatHistoryViewModel.HistoryItems.Clear();
            win.DebloatHistoryViewModel.HistoryItems.Add(new HistoryItemModel
            {
                Record = new TransactionRecord(
                    Guid.NewGuid(), Guid.NewGuid(), now, "tune.privacy", "advertising-id-off",
                    TuneConstants.PrivacyHkcuActionId, "Advertising ID",
                    new StateValue.Text("1"), new StateValue.Text("0"),
                    true, TransactionRecordStatus.Applied),
                IsMachineScope = false,
                DisplayStatus = HistoryDisplayStatus.Applied
            });
            win.DebloatHistoryViewModel.HistoryItems.Add(new HistoryItemModel
            {
                Record = new TransactionRecord(
                    Guid.NewGuid(), Guid.NewGuid(), now.AddMinutes(-5), "tune.debloat", "Microsoft.BingNews",
                    DebloaterCatalog.ActionId, "Microsoft News",
                    new StateValue.Text("Installed"), new StateValue.Text("Removed (Current User)"),
                    false, TransactionRecordStatus.Applied,
                    Metadata: new Dictionary<string, string> { ["reinstallReference"] = "Microsoft Store / winget install 9WZDNCRFHVFW" }),
                IsMachineScope = false,
                DisplayStatus = HistoryDisplayStatus.AuditOnly
            });
            win.DebloatHistoryViewModel.HistoryItems.Add(new HistoryItemModel
            {
                Record = new TransactionRecord(
                    Guid.NewGuid(), Guid.NewGuid(), now.AddMinutes(-10), "tune.services", "Spooler",
                    BatchActionAllowlist.ServiceStartupTypeActionId, "Print Spooler",
                    new StateValue.Text("automatic"), new StateValue.Text("manual"),
                    true, TransactionRecordStatus.Applied),
                IsMachineScope = true,
                DisplayStatus = HistoryDisplayStatus.AdminRequiredPortable
            });

            // Apps: Running, Gaming/Sleep, WinGet
            var utcNow = DateTime.UtcNow;
            var app1 = new RunningAppSnapshot(
                "chrome", "Google Chrome", "chrome", 840.0, 8, true,
                new[] { new ProcessIdentity(101, utcNow.AddMinutes(-15), @"C:\Program Files\Google\Chrome\Application\chrome.exe", "chrome", 1) },
                new[] { "chrome" }, RamPercentOfTotal: 14.5);
            var app2 = new RunningAppSnapshot(
                "code", "Visual Studio Code", "code", 620.0, 4, true,
                new[] { new ProcessIdentity(102, utcNow.AddMinutes(-12), @"C:\Program Files\Microsoft VS Code\Code.exe", "code", 1) },
                new[] { "code" }, RamPercentOfTotal: 10.7);
            var app3 = new RunningAppSnapshot(
                "discord", "Discord", "Discord", 380.0, 3, false,
                new[] { new ProcessIdentity(103, utcNow.AddMinutes(-10), @"C:\Users\Demo\AppData\Local\Discord\Discord.exe", "Discord", 1) },
                new[] { "Discord" }, RamPercentOfTotal: 6.5);
            var app4 = new RunningAppSnapshot(
                "spotify", "Spotify Music", "Spotify", 215.0, 2, false,
                new[] { new ProcessIdentity(104, utcNow.AddMinutes(-8), @"C:\Users\Demo\AppData\Roaming\Spotify\Spotify.exe", "Spotify", 1) },
                new[] { "Spotify" }, RamPercentOfTotal: 3.7);

            win.AppsViewModel.RunningApps.Clear();
            win.AppsViewModel.RunningApps.Add(new RunningAppItemModel(app1));
            win.AppsViewModel.RunningApps.Add(new RunningAppItemModel(app2));
            win.AppsViewModel.RunningApps.Add(new RunningAppItemModel(app3));
            win.AppsViewModel.RunningApps.Add(new RunningAppItemModel(app4));

            win.AppsViewModel.SleepApps.Clear();
            win.AppsViewModel.SleepApps.Add(new SleepAppItemModel(app3) { IsSelectedForGaming = true });
            win.AppsViewModel.SleepApps.Add(new SleepAppItemModel(app4) { IsSleeping = true });

            win.AppsViewModel.WinGetUpdates.Clear();
            win.AppsViewModel.WinGetUpdates.Add(new WinGetUpdateItemModel(
                new WinGetPackageUpdate("Visual Studio Code", "Microsoft.VisualStudioCode", "1.95.0", "1.96.2")));
            win.AppsViewModel.WinGetUpdates.Add(new WinGetUpdateItemModel(
                new WinGetPackageUpdate("7-Zip", "7zip.7zip", "24.08", "24.09")));

            // Hardware Specs, Top RAM & Storage Drives
            win.HardwareViewModel.ApplySpecs(new HardwareSpecsSnapshot(
                "Dell XPS 15 9500", "Intel Core i7-10750H", 2.60, 14, 44,
                "NVIDIA GeForce GTX 1650 Ti", 18, 49, 1228, 4096,
                "32 GB DDR4 @ 2667 MHz • 2 Slots", "12.4 MB/s", "2.1 MB/s", 14, "1d 4h 22m", "88% (Charging)"));
            win.HardwareViewModel.UpdateTopRamProcesses(new[]
            {
                new HardwareTopRamItem("chrome", "Google Chrome", 840.0, null),
                new HardwareTopRamItem("code", "Visual Studio Code", 620.0, null),
                new HardwareTopRamItem("discord", "Discord", 380.0, null),
                new HardwareTopRamItem("telegram", "Telegram Desktop", 290.0, null)
            });
            win.HardwareViewModel.StorageDrives.Clear();
            win.HardwareViewModel.StorageDrives.Add(new StorageDriveItemModel(
                new StorageDriveSnapshot("C:", "Windows (OS)", 512.0, 245.0, 52.1, "SSD", "Healthy • Read-Only")));
            win.HardwareViewModel.StorageDrives.Add(new StorageDriveItemModel(
                new StorageDriveSnapshot("D:", "Projects & Media", 1000.0, 620.0, 38.0, "NVMe", "Healthy • Read-Only")));
        }

        private static void CaptureSuiteForVariant(MainWindow win, string lang, string targetDir)
        {
            LocalizationManager.SetLanguage(lang);
            win.ApplyLanguageUi(lang);

            win.Width = 520.0;
            win.Height = 826.0;
            win.ShowDashboardView();

            // Dashboard 520x826 at 2x high-DPI (1040x1652 @ 192 DPI)
            const int dashW = 1040;
            const int dashH = 1652;

            // 1. Home
            win.SelectTab("Home");
            PopulateRichShowcaseData(win, lang);
            WaitDispatcher(200);
            CaptureAndSave(win.MainDashboardView, "01_home.png", dashW, dashH, targetDir);

            // 2. Clean -> Cleaner & Boot
            win.SelectTab("Clean");
            win.SelectCleanSubTab("Cleaner");
            PopulateRichShowcaseData(win, lang);
            WaitDispatcher(150);
            CaptureAndSave(win.MainDashboardView, "02_clean_cleaner.png", dashW, dashH, targetDir);

            win.SelectCleanSubTab("Boot");
            PopulateRichShowcaseData(win, lang);
            WaitDispatcher(150);
            CaptureAndSave(win.MainDashboardView, "03_clean_boot.png", dashW, dashH, targetDir);

            // 3. Tune -> Privacy, Services, Profiles, Debloat, History
            win.SelectTab("Tune");
            foreach (var (sub, file) in new[]
            {
                ("Privacy", "04_tune_privacy.png"),
                ("Services", "05_tune_services.png"),
                ("Profiles", "06_tune_profiles.png"),
                ("Debloat", "07_tune_debloat.png"),
                ("History", "08_tune_history.png")
            })
            {
                win.SelectTuneSubTab(sub);
                PopulateRichShowcaseData(win, lang);
                WaitDispatcher(150);
                CaptureAndSave(win.MainDashboardView, file, dashW, dashH, targetDir);
            }

            // 4. Apps -> Running, Gaming, WinGet
            win.SelectTab("Apps");
            foreach (var (sub, file) in new[]
            {
                ("Running", "09_apps_running.png"),
                ("Gaming", "10_apps_gaming.png"),
                ("WinGet", "11_apps_winget.png")
            })
            {
                win.SelectAppsSubTab(sub);
                PopulateRichShowcaseData(win, lang);
                WaitDispatcher(150);
                CaptureAndSave(win.MainDashboardView, file, dashW, dashH, targetDir);
            }

            // 5. Hardware
            win.SelectTab("Hardware");
            PopulateRichShowcaseData(win, lang);
            WaitDispatcher(150);
            CaptureAndSave(win.MainDashboardView, "12_hardware.png", dashW, dashH, targetDir);

            // 6. Settings
            win.SelectTab("Settings");
            PopulateRichShowcaseData(win, lang);
            WaitDispatcher(150);
            CaptureAndSave(win.MainDashboardView, "13_settings.png", dashW, dashH, targetDir);

            // 7. Feedback
            win.SelectTab("Feedback");
            PopulateRichShowcaseData(win, lang);
            WaitDispatcher(150);
            CaptureAndSave(win.MainDashboardView, "14_feedback.png", dashW, dashH, targetDir);

            // 8. Mini Bar Top (375x38 @ 2x -> 750x76)
            win._toolbarDock = DockPosition.TopToolbar;
            win._isToolbarEnabled = true;
            win.ShowToolbarView();
            win.CompanionBarHorizontal.Visibility = Visibility.Visible;
            win.CompanionBarVertical.Visibility = Visibility.Collapsed;
            win.MainDashboardView.Visibility = Visibility.Collapsed;
            PopulateRichShowcaseData(win, lang);
            WaitDispatcher(200);
            CaptureAndSave(win.CompanionBarHorizontal, "15_minibar_top.png", 750, 76, targetDir);

            // 9. Mini Bar Side (38x295 @ 2x -> 76x590)
            win._toolbarDock = DockPosition.Side;
            win.ShowToolbarView();
            win.CompanionBarHorizontal.Visibility = Visibility.Collapsed;
            win.CompanionBarVertical.Visibility = Visibility.Visible;
            win.MainDashboardView.Visibility = Visibility.Collapsed;
            PopulateRichShowcaseData(win, lang);
            WaitDispatcher(200);
            CaptureAndSave(win.CompanionBarVertical, "16_minibar_side.png", 76, 590, targetDir);
        }

        private static void PopulateRichShowcaseData(MainWindow win, string lang)
        {
            bool isAr = lang == "ar";
            var teal = (SolidColorBrush)win.FindResource("TealHealth");
            var green = (SolidColorBrush)win.FindResource("GreenBrush");

            // Home Health & Metrics
            win.HomeViewModel.ApplyTelemetry(new HomeTelemetrySnapshot(
                CpuPercent: 14f, CpuTempC: 44f, CpuClockGhz: 2.60f,
                RamTotalGb: 32.0, RamUsedGb: 12.2, RamFreeGb: 19.8, RamPercent: 38.0,
                StorageFreeGb: 245.0, StorageTotalGb: 512.0, StorageUsedPercent: 52.0));
            win.HomeViewModel.ApplyCounters(new HomeQuickActionCounters(
                TempBytes: 1_420_000_000L, TempItemCount: 38,
                StartupEnabledCount: 4,
                RecycleBinBytes: 380_000_000L, RecycleBinItemCount: 12,
                HistoryTransactionCount: 3));

            if (win.TxtHealthStatus != null)
                win.TxtHealthStatus.Text = isAr ? "استهلاك الموارد: منخفض ومستقر" : "Resource Usage: Low & Optimal";
            if (win.TxtHealthPercent != null)
            {
                win.TxtHealthPercent.Text = "26%";
                win.TxtHealthPercent.Foreground = green;
            }
            if (win.DotHealthGlow != null)
                win.DotHealthGlow.Fill = teal;

            if (win.TxtCpuPercent != null) win.TxtCpuPercent.Text = LocalizationManager.FormatPercent(14);
            if (win.TxtCpuClockTemp != null) win.TxtCpuClockTemp.Text = "2.60 GHz • 44°C";
            if (win.ProgCpuPercent != null) win.ProgCpuPercent.Value = 14;

            if (win.TxtRamPercentValue != null) win.TxtRamPercentValue.Text = LocalizationManager.FormatPercent(38);
            if (win.TxtRamUsageFormatted != null)
                win.TxtRamUsageFormatted.Text = LocalizationManager.FormatRamSummary(12.2, 32.0);
            if (win.ProgRamPercent != null) win.ProgRamPercent.Value = 38;

            if (win.TxtStorageFree != null)
                win.TxtStorageFree.Text = isAr ? "\u200E245 GB\u200E متاح من أصل \u200E512 GB\u200E" : "\u200E245 GB\u200E free of \u200E512 GB\u200E";
            if (win.ProgStorageUsed != null) win.ProgStorageUsed.Value = 52;

            if (win.TxtRecTempSize != null) win.TxtRecTempSize.Text = "1.42 GB";
            if (win.TxtRecStartupCount != null) win.TxtRecStartupCount.Text = isAr ? "4 برامج" : "4 apps";
            if (win.TxtRecRecycleBinSize != null) win.TxtRecRecycleBinSize.Text = "380 MB";
            if (win.TxtRecHistoryCount != null) win.TxtRecHistoryCount.Text = "3";

            // Clean -> Cleaner
            if (win.TxtScanSummary != null)
                win.TxtScanSummary.Text = isAr ? "جاهز للتنظيف • تم رصد 2.18 GB مخلفات قابلة للتفريغ" : "Ready for cleanup • 2.18 GB reclaimable junk detected";
            if (win.TxtTempDetails != null)
                win.TxtTempDetails.Text = isAr ? "ملفات مؤقتة وكاش نظام (1.42 GB)" : "Temp files & system cache (1.42 GB)";
            if (win.TxtWuDetails != null)
                win.TxtWuDetails.Text = isAr ? "تنظيف ملفات التحديثات المؤقتة (680 MB)" : "Windows Update cache (680 MB)";
            if (win.TxtRecycleBinDetails != null)
                win.TxtRecycleBinDetails.Text = isAr ? "12 عنصر (380 MB)" : "12 items (380 MB)";
            if (win.TxtBrowserDetails != null)
                win.TxtBrowserDetails.Text = isAr ? "كاش المتصفحات المؤقت (320 MB)" : "Browser cache files (320 MB)";
            if (win.TxtDevDetails != null)
                win.TxtDevDetails.Text = isAr ? "مخلفات بيئات التطوير (65 MB)" : "Developer cache files (65 MB)";
            if (win.TxtDismDetails != null)
                win.TxtDismDetails.Text = isAr ? "تم الفحص: 410 MB قابلة للاسترداد بأمان" : "Analyzed: 410 MB safely reclaimable";
            if (win.TxtRamBoostDetails != null)
                win.TxtRamBoostDetails.Text = isAr ? "الذاكرة المستخدمة: 38% • جاهز لتحرير مجموعة العمل" : "38% in use • Ready to trim standby working sets";

            // Clean -> Boot
            if (win.TxtBiosTimeVal != null) win.TxtBiosTimeVal.Text = "4.2 s";
            if (win.TxtTotalBootVal != null) win.TxtTotalBootVal.Text = "16.8 s";
            if (win.TxtAppsDelayVal != null) win.TxtAppsDelayVal.Text = "2.1 s";
            if (win.TxtBootAt != null) win.TxtBootAt.Text = isAr ? "آخر إقلاع: 08:14" : "Booted: 08:14";
            if (win.TxtBootUptime != null) win.TxtBootUptime.Text = isAr ? "مدة التشغيل: 1ي 4س" : "Uptime: 1d 4h";
            if (win.TxtBootRating != null)
            {
                win.TxtBootRating.Text = isAr ? "سريع ومثالي" : "Optimal";
                win.TxtBootRating.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "GreenBrush");
            }
            if (win.ListStartupSecurityApps != null)
            {
                win.ListStartupSecurityApps.ItemsSource = new List<StartupEntryModel>
                {
                    new StartupEntryModel
                    {
                        Name = "SecurityHealth",
                        DisplayName = "Windows Security notification icon",
                        Command = @"C:\Windows\System32\SecurityHealthSystray.exe",
                        IsEnabled = true,
                        IsSecurityApp = true,
                        IsSystemManaged = true,
                        IsLockedProtected = true,
                        Impact = StartupImpactLevel.Low
                    }
                };
            }
            if (win.ListStartupRegularApps != null)
            {
                win.ListStartupRegularApps.ItemsSource = new List<StartupEntryModel>
                {
                    new StartupEntryModel { Name = "Steam", DisplayName = "Steam Client Bootstrapper", Command = @"C:\Program Files (x86)\Steam\steam.exe -silent", IsEnabled = true, Impact = StartupImpactLevel.High },
                    new StartupEntryModel { Name = "Discord", DisplayName = "Discord", Command = @"C:\Users\Demo\AppData\Local\Discord\Update.exe", IsEnabled = true, Impact = StartupImpactLevel.High },
                    new StartupEntryModel { Name = "Spotify", DisplayName = "Spotify", Command = @"C:\Users\Demo\AppData\Roaming\Spotify\Spotify.exe", IsEnabled = true, Impact = StartupImpactLevel.Medium },
                    new StartupEntryModel { Name = "OneDrive", DisplayName = "Microsoft OneDrive", Command = @"C:\Program Files\Microsoft OneDrive\OneDrive.exe", IsEnabled = false, Impact = StartupImpactLevel.Low }
                };
            }
            if (win.TxtSecurityAppsCount != null) win.TxtSecurityAppsCount.Text = "1/1";
            if (win.TxtRegularAppsCount != null) win.TxtRegularAppsCount.Text = "3/4";

            // Tune -> History Summary
            if (win.TxtTuneHistorySummary != null)
            {
                win.TxtTuneHistorySummary.Text = isAr
                    ? "السجل: 3 معاملة (1 قابلة للاستعادة الآن)."
                    : "Ledger: 3 transaction(s) recorded (1 eligible to restore).";
            }

            // Apps & Hardware summaries
            if (win.TxtProcessesSummary != null)
            {
                win.TxtProcessesSummary.Text = isAr
                    ? "التطبيقات النشطة: 4 • إجمالي الذاكرة: 2.06 GB"
                    : "Running Apps: 4 • Total RAM: 2.06 GB";
            }
            if (win.TxtBenchCpuVal != null) win.TxtBenchCpuVal.Text = "12,480";
            if (win.TxtBenchCpuMs != null) win.TxtBenchCpuMs.Text = "412 ms";
            if (win.TxtBenchRamVal != null) win.TxtBenchRamVal.Text = "18.6 GB/s";
            if (win.TxtBenchRamMs != null) win.TxtBenchRamMs.Text = "285 ms";
            if (win.TxtBenchDiskReadVal != null) win.TxtBenchDiskReadVal.Text = "R: 2,840 MB/s";
            if (win.TxtBenchDiskWriteVal != null) win.TxtBenchDiskWriteVal.Text = "W: 1,920 MB/s";

            // Mini Bar Telemetry
            if (win.BarCpuTextH != null) win.BarCpuTextH.Text = "14%";
            if (win.BarRamTextH != null) win.BarRamTextH.Text = "38%";
            if (win.BarCpuTextV != null) win.BarCpuTextV.Text = "14%";
            if (win.BarRamTextV != null) win.BarRamTextV.Text = "38%";
            if (win.BarCpuKpiArcH != null)
            {
                win.BarCpuKpiArcH.Data = MainWindow.CreateArcGeometry(14.0, 14.0, 11.25, 14);
                win.BarCpuKpiArcH.Stroke = teal;
            }
            if (win.BarRamKpiArcH != null)
            {
                win.BarRamKpiArcH.Data = MainWindow.CreateArcGeometry(14.0, 14.0, 11.25, 38);
                win.BarRamKpiArcH.Stroke = teal;
            }
            if (win.BarCpuKpiArcV != null)
            {
                win.BarCpuKpiArcV.Data = MainWindow.CreateArcGeometry(14.0, 14.0, 11.25, 14);
                win.BarCpuKpiArcV.Stroke = teal;
            }
            if (win.BarRamKpiArcV != null)
            {
                win.BarRamKpiArcV.Data = MainWindow.CreateArcGeometry(14.0, 14.0, 11.25, 38);
                win.BarRamKpiArcV.Stroke = teal;
            }
        }

        private static void CaptureAndSave(FrameworkElement el, string filename, int targetWidth, int targetHeight, string targetDir)
        {
            string primaryPath = Path.Combine(targetDir, filename);
            CaptureElement(el, primaryPath, targetWidth, targetHeight);
        }

        private static void WaitDispatcher(int ms)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }

        private static void CaptureElement(FrameworkElement el, string outFile, int targetWidth, int targetHeight)
        {
            double w = el.ActualWidth > 0 ? el.ActualWidth : (el.Width > 0 ? el.Width : targetWidth / 2.0);
            double h = el.ActualHeight > 0 ? el.ActualHeight : (el.Height > 0 ? el.Height : targetHeight / 2.0);

            el.Measure(new Size(w, h));
            el.Arrange(new Rect(new Size(w, h)));
            el.UpdateLayout();

            double dpiX = (targetWidth / w) * 96.0;
            double dpiY = (targetHeight / h) * 96.0;

            var rtb = new RenderTargetBitmap(targetWidth, targetHeight, dpiX, dpiY, PixelFormats.Pbgra32);
            if (el.FlowDirection == FlowDirection.RightToLeft)
            {
                // RenderTargetBitmap.Render(child) skips the ancestor Window's RTL mirror transform,
                // leaving child glyphs flipped. Paint via VisualBrush with the RTL mirror applied
                // so the captured PNG matches the actual on-screen RTL layout and readable text.
                var dv = new DrawingVisual();
                using (DrawingContext dc = dv.RenderOpen())
                {
                    dc.PushTransform(new ScaleTransform(-1.0, 1.0, w / 2.0, 0.0));
                    dc.DrawRectangle(new VisualBrush(el) { Stretch = Stretch.None }, null, new Rect(0, 0, w, h));
                    dc.Pop();
                }
                rtb.Render(dv);
            }
            else
            {
                rtb.Render(el);
            }

            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using var ms = new MemoryStream();
            enc.Save(ms);
            byte[] bytes = ms.ToArray();

            for (int retry = 0; retry < 5; retry++)
            {
                try
                {
                    File.WriteAllBytes(outFile, bytes);
                    break;
                }
                catch (IOException) when (retry < 4)
                {
                    Thread.Sleep(200);
                }
            }
        }
    }
}
