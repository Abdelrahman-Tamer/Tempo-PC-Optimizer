using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Xml.Linq;
using Tempo.Services;
using Xunit;

namespace Tempo.Tests
{
    // LocalizationManager and WPF Application.Current are process-wide shared state;
    // share the non-parallel LocalizationState collection so STA UI tests never race.
    [Collection("LocalizationState")]
    public class XamlResourceScopeTests
    {
        private static string RepoRoot() => Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", ".."));

        private static IEnumerable<string> EnumerateProjectXamlFiles(string root)
        {
            yield return Path.Combine(root, "App.xaml");
            yield return Path.Combine(root, "MainWindow.xaml");

            string resourcesDir = Path.Combine(root, "Resources");
            if (Directory.Exists(resourcesDir))
            {
                foreach (string f in Directory.GetFiles(resourcesDir, "*.xaml", SearchOption.AllDirectories))
                    yield return f;
            }

            string viewsDir = Path.Combine(root, "Views");
            if (Directory.Exists(viewsDir))
            {
                foreach (string f in Directory.GetFiles(viewsDir, "*.xaml", SearchOption.AllDirectories))
                    yield return f;
            }
        }

        private static HashSet<string> CollectKeys(string xaml) => new(
            Regex.Matches(xaml, @"x:Key=""([^""]+)""")
                .Select(m => m.Groups[1].Value));

        private static string NormalizeTypeName(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string trimmed = raw.Trim();
            if (trimmed.StartsWith("{x:Type ", StringComparison.Ordinal) && trimmed.EndsWith("}", StringComparison.Ordinal))
            {
                trimmed = trimmed.Substring(8, trimmed.Length - 9).Trim();
            }
            int colon = trimmed.IndexOf(':');
            return colon >= 0 ? trimmed.Substring(colon + 1) : trimmed;
        }

        [Fact]
        public void AllXaml_StyleUsagesMatchTargetType()
        {
            string root = RepoRoot();
            string appXaml = File.ReadAllText(Path.Combine(root, "App.xaml"));
            var appKeys = CollectKeys(appXaml);
            var styleTargets = new Dictionary<string, string>(StringComparer.Ordinal);

            void IndexStyles(string filePath)
            {
                var doc = XDocument.Load(filePath);
                XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
                foreach (var styleEl in doc.Descendants().Where(e => e.Name.LocalName == "Style"))
                {
                    string? key = styleEl.Attribute(xNs + "Key")?.Value;
                    string? targetType = NormalizeTypeName(styleEl.Attribute("TargetType")?.Value);
                    if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(targetType))
                    {
                        styleTargets[key] = targetType;
                    }
                }
            }

            IndexStyles(Path.Combine(root, "App.xaml"));
            foreach (Match m in Regex.Matches(appXaml, @"ResourceDictionary\s+Source=""([^""]+)"""))
            {
                string dictPath = Path.Combine(root, m.Groups[1].Value.Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(dictPath), $"App merged dictionary missing: {m.Groups[1].Value}");
                appKeys.UnionWith(CollectKeys(File.ReadAllText(dictPath)));
                IndexStyles(dictPath);
            }

            // Include Light.xaml so theme keys are checked too
            string lightPath = Path.Combine(root, "Resources", "Themes", "Light.xaml");
            Assert.True(File.Exists(lightPath), "Light.xaml must exist");
            string arPath = Path.Combine(root, "Resources", "Strings.ar.xaml");
            Assert.True(File.Exists(arPath), "Strings.ar.xaml must exist");

            foreach (string xamlFile in EnumerateProjectXamlFiles(root))
            {
                string rel = Path.GetRelativePath(root, xamlFile);
                string text = File.ReadAllText(xamlFile);
                var localKeys = CollectKeys(text);
                IndexStyles(xamlFile);

                foreach (Match m in Regex.Matches(text, @"\{StaticResource\s+([^}]+)\}"))
                {
                    string key = m.Groups[1].Value.Trim();
                    Assert.True(localKeys.Contains(key) || appKeys.Contains(key),
                        $"{rel} uses StaticResource '{key}' which is missing from local and App resources");
                }

                var doc = XDocument.Load(xamlFile);
                XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";

                // 1. Validate Style="{StaticResource ...}" matches element type
                foreach (var el in doc.Descendants())
                {
                    var styleAttr = el.Attribute("Style");
                    if (styleAttr == null) continue;
                    var match = Regex.Match(styleAttr.Value, @"^\{StaticResource\s+([^}]+)\}$");
                    if (!match.Success) continue;

                    string styleKey = match.Groups[1].Value.Trim();
                    Assert.True(styleTargets.TryGetValue(styleKey, out string? targetType),
                        $"{rel}: Style '{{StaticResource {styleKey}}}' not found or missing TargetType");

                    string elementType = el.Name.LocalName;
                    bool compatible = string.Equals(elementType, targetType, StringComparison.Ordinal)
                        || string.Equals(targetType, "FrameworkElement", StringComparison.Ordinal)
                        || string.Equals(targetType, "Control", StringComparison.Ordinal);
                    Assert.True(compatible,
                        $"{rel}: Element <{elementType}> uses Style '{styleKey}' targeting '{targetType}'");
                }

                // 2. Validate Style BasedOn="{StaticResource ...}" TargetType compatibility
                foreach (var styleEl in doc.Descendants().Where(e => e.Name.LocalName == "Style"))
                {
                    var basedOnAttr = styleEl.Attribute("BasedOn");
                    if (basedOnAttr == null) continue;
                    var match = Regex.Match(basedOnAttr.Value, @"^\{StaticResource\s+([^}]+)\}$");
                    if (!match.Success) continue;

                    string baseKey = match.Groups[1].Value.Trim();
                    string thisTarget = NormalizeTypeName(styleEl.Attribute("TargetType")?.Value);
                    Assert.True(styleTargets.TryGetValue(baseKey, out string? baseTarget),
                        $"{rel}: Style BasedOn '{baseKey}' not found");
                    Assert.True(string.Equals(thisTarget, baseTarget, StringComparison.Ordinal)
                        || string.Equals(baseTarget, "Control", StringComparison.Ordinal)
                        || string.Equals(baseTarget, "FrameworkElement", StringComparison.Ordinal),
                        $"{rel}: Style '{styleEl.Attribute(xNs + "Key")?.Value}' ({thisTarget}) has BasedOn '{baseKey}' ({baseTarget})");
                }
            }
        }

        [Fact]
        public void MainWindow_AllSectionsThemesLanguages_ApplyTemplates()
        {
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
                    };
                    win.PauseBackgroundTimers();

                    try
                    {
                        Assert.Equal(520.0, win.Width);
                        Assert.Equal(826.0, win.Height);
                        Assert.Equal(480.0, win.MinWidth);
                        Assert.Equal(640.0, win.MinHeight);

                        string[] sections = { "Home", "Clean", "Tune", "Apps", "Hardware", "Settings", "Feedback" };
                        string[] cleanTabs = { "Cleaner", "Boot" };
                        string[] tuneTabs = { "Privacy", "Services", "Profiles", "Debloat", "History" };
                        string[] appsTabs = { "Running", "Gaming", "WinGet" };
                        string[] themes = { "dark", "light" };
                        string[] langs = { "en", "ar" };

                        foreach (string theme in themes)
                        {
                            win.ApplyTheme(theme);
                            foreach (string lang in langs)
                            {
                                LocalizationManager.SetLanguage(lang);
                                win.ApplyLanguageUi(lang);

                                foreach (string section in sections)
                                {
                                    win.SelectTab(section);
                                    if (section == "Clean")
                                    {
                                        foreach (string sub in cleanTabs)
                                        {
                                            win.SelectCleanSubTab(sub);
                                            PumpAndLayout(win);
                                            Assert.Equal(0.0, win.MainContentScrollViewer.ScrollableWidth);
                                        }
                                    }
                                    else if (section == "Tune")
                                    {
                                        foreach (string sub in tuneTabs)
                                        {
                                            win.SelectTuneSubTab(sub);
                                            PumpAndLayout(win);
                                            Assert.Equal(0.0, win.MainContentScrollViewer.ScrollableWidth);
                                        }
                                    }
                                    else if (section == "Apps")
                                    {
                                        foreach (string sub in appsTabs)
                                        {
                                            win.SelectAppsSubTab(sub);
                                            PumpAndLayout(win);
                                            Assert.Equal(0.0, win.MainContentScrollViewer.ScrollableWidth);
                                        }
                                    }
                                    else
                                    {
                                        PumpAndLayout(win);
                                        Assert.Equal(0.0, win.MainContentScrollViewer.ScrollableWidth);
                                    }
                                }
                            }
                        }

                        // Verify minimum compact responsive footprint (480x640) has zero horizontal scrollbar across Clean subviews too
                        win.Width = 480.0;
                        win.Height = 640.0;
                        foreach (string theme in themes)
                        {
                            win.ApplyTheme(theme);
                            foreach (string lang in langs)
                            {
                                LocalizationManager.SetLanguage(lang);
                                win.ApplyLanguageUi(lang);
                                foreach (string section in sections)
                                {
                                    win.SelectTab(section);
                                    if (section == "Clean")
                                    {
                                        foreach (string sub in cleanTabs)
                                        {
                                            win.SelectCleanSubTab(sub);
                                            PumpAndLayout(win);
                                            Assert.Equal(0.0, win.MainContentScrollViewer.ScrollableWidth);
                                        }
                                    }
                                    else if (section == "Tune")
                                    {
                                        foreach (string sub in tuneTabs)
                                        {
                                            win.SelectTuneSubTab(sub);
                                            PumpAndLayout(win);
                                            Assert.Equal(0.0, win.MainContentScrollViewer.ScrollableWidth);
                                        }
                                    }
                                    else if (section == "Apps")
                                    {
                                        foreach (string sub in appsTabs)
                                        {
                                            win.SelectAppsSubTab(sub);
                                            PumpAndLayout(win);
                                            Assert.Equal(0.0, win.MainContentScrollViewer.ScrollableWidth);
                                        }
                                    }
                                    else
                                    {
                                        PumpAndLayout(win);
                                        Assert.Equal(0.0, win.MainContentScrollViewer.ScrollableWidth);
                                    }
                                }
                            }
                        }

                        ApplyAllTemplates(win);
                    }
                    finally
                    {
                        win.Close();
                    }
                });
            }
            finally
            {
                WpfStaRunner.Run(() =>
                {
                    LocalizationManager.Initialize(prevLang);
                    ThemeManager.Initialize(prevTheme);
                });
            }
        }

        private static void PumpAndLayout(Window win)
        {
            if (win.Content is FrameworkElement content)
            {
                content.UpdateLayout();
            }
        }

        [Fact]
        public void MainWindow_TunePopulatedLists_ZeroHorizontalScrollAt480x640()
        {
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
                        Width = 480.0,
                        Height = 640.0
                    };
                    win.PauseBackgroundTimers();
                    try
                    {
                        foreach (var def in ViewModels.TuneViewModel.BuildDefaultPrivacyDefinitions())
                            win.TuneViewModel.PrivacyTweaks.Add(def.ToModel(false, new Tempo.Services.Elevation.StateValue.Missing(), false));

                        foreach (var svc in Tempo.Services.Elevation.TuneCatalog.SafeServices)
                            win.TuneViewModel.SafeServices.Add(ViewModels.SafeServiceModel.Create(svc, "automatic", true, true, false, canRestore: true));

                        win.TuneViewModel.PowerPlans.Add(new ViewModels.PowerPlanModel(Guid.NewGuid(), "Balanced (Long OEM Display Name Test)", true));
                        win.TuneViewModel.PowerPlans.Add(new ViewModels.PowerPlanModel(Guid.NewGuid(), "High performance", false));
                        win.TuneViewModel.PowerPlans.Add(new ViewModels.PowerPlanModel(Guid.NewGuid(), "Power saver", false));

                        win.DebloatHistoryViewModel.DebloatItems.Add(new ViewModels.DebloatAppItemModel
                        {
                            PackageName = "Microsoft.BingNews",
                            PackageFamilyName = "Microsoft.BingNews_8wekyb3d8bbwe",
                            PackageFullName = "Microsoft.BingNews_4.55.12345.0_x64__8wekyb3d8bbwe",
                            Version = "4.55.12345.0",
                            DisplayNameEn = "Microsoft News",
                            DisplayNameAr = "أخبار Microsoft",
                            ReinstallReference = "Microsoft Store / winget install 9WZDNCRFHVFW"
                        });
                        win.DebloatHistoryViewModel.DebloatItems.Add(new ViewModels.DebloatAppItemModel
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
                        win.DebloatHistoryViewModel.HistoryItems.Add(new ViewModels.HistoryItemModel
                        {
                            Record = new Tempo.Services.Optimization.Transactions.TransactionRecord(
                                Guid.NewGuid(), Guid.NewGuid(), now, "tune.privacy", "advertising-id-off",
                                Tempo.Services.TuneConstants.PrivacyHkcuActionId, "Advertising ID",
                                new Tempo.Services.Elevation.StateValue.Text("1"),
                                new Tempo.Services.Elevation.StateValue.Text("0"),
                                true, Tempo.Services.Optimization.Transactions.TransactionRecordStatus.Applied),
                            IsMachineScope = false,
                            DisplayStatus = ViewModels.HistoryDisplayStatus.Applied
                        });
                        win.DebloatHistoryViewModel.HistoryItems.Add(new ViewModels.HistoryItemModel
                        {
                            Record = new Tempo.Services.Optimization.Transactions.TransactionRecord(
                                Guid.NewGuid(), Guid.NewGuid(), now.AddMinutes(-5), "tune.debloat", "Microsoft.BingNews",
                                Tempo.Services.DebloaterCatalog.ActionId, "Microsoft News",
                                new Tempo.Services.Elevation.StateValue.Text("Installed"),
                                new Tempo.Services.Elevation.StateValue.Text("Removed (Current User)"),
                                false, Tempo.Services.Optimization.Transactions.TransactionRecordStatus.Applied,
                                Metadata: new Dictionary<string, string> { ["reinstallReference"] = "Microsoft Store / winget install 9WZDNCRFHVFW" }),
                            IsMachineScope = false,
                            DisplayStatus = ViewModels.HistoryDisplayStatus.AuditOnly
                        });
                        win.DebloatHistoryViewModel.HistoryItems.Add(new ViewModels.HistoryItemModel
                        {
                            Record = new Tempo.Services.Optimization.Transactions.TransactionRecord(
                                Guid.NewGuid(), Guid.NewGuid(), now.AddMinutes(-10), "tune.services", "Spooler",
                                Tempo.Services.Elevation.BatchActionAllowlist.ServiceStartupTypeActionId, "Print Spooler",
                                new Tempo.Services.Elevation.StateValue.Text("automatic"),
                                new Tempo.Services.Elevation.StateValue.Text("manual"),
                                true, Tempo.Services.Optimization.Transactions.TransactionRecordStatus.Applied),
                            IsMachineScope = true,
                            DisplayStatus = ViewModels.HistoryDisplayStatus.AdminRequiredPortable
                        });
                        win.DebloatHistoryViewModel.HistoryItems.Add(new ViewModels.HistoryItemModel
                        {
                            Record = new Tempo.Services.Optimization.Transactions.TransactionRecord(
                                Guid.NewGuid(), Guid.NewGuid(), now.AddMinutes(-15), "tune.profiles", "active-powerplan",
                                Tempo.Services.TuneConstants.PowerPlanActionId, "Power Plan",
                                new Tempo.Services.Elevation.StateValue.Text("balanced"),
                                new Tempo.Services.Elevation.StateValue.Text("high"),
                                true, Tempo.Services.Optimization.Transactions.TransactionRecordStatus.Restored),
                            IsMachineScope = false,
                            DisplayStatus = ViewModels.HistoryDisplayStatus.Restored
                        });

                        win.SelectTab("Tune");
                        foreach (var (w, h) in new[] { (520.0, 826.0), (480.0, 640.0) })
                        {
                            win.Width = w;
                            win.Height = h;
                            foreach (string theme in new[] { "dark", "light" })
                            {
                                win.ApplyTheme(theme);
                                foreach (string lang in new[] { "en", "ar" })
                                {
                                    LocalizationManager.SetLanguage(lang);
                                    win.ApplyLanguageUi(lang);
                                    foreach (string sub in new[] { "Privacy", "Services", "Profiles", "Debloat", "History" })
                                    {
                                        win.SelectTuneSubTab(sub);
                                        PumpAndLayout(win);
                                        Assert.Equal(0.0, win.MainContentScrollViewer.ScrollableWidth);
                                    }
                                }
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
                WpfStaRunner.Run(() =>
                {
                    LocalizationManager.Initialize(prevLang);
                    ThemeManager.Initialize(prevTheme);
                });
            }
        }

        [Fact]
        public void MainWindow_AppsPopulatedLists_ZeroHorizontalScrollAt520And480()
        {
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
                    try
                    {
                        var sample1 = new ViewModels.RunningAppSnapshot(
                            "chrome", "Google Chrome (Long Window Title Test)", "chrome",
                            1536.0, 8, true,
                            new[] { new Tempo.Services.ProcessIdentity(101, DateTime.UtcNow.AddMinutes(-5), @"C:\Program Files\Google\Chrome\Application\chrome.exe", "chrome", 1) },
                            new[] { "chrome" },
                            RamPercentOfTotal: 25.0);
                        var sample2 = new ViewModels.RunningAppSnapshot(
                            "spotify", "Spotify Music", "spotify",
                            512.0, 3, false,
                            new[] { new Tempo.Services.ProcessIdentity(102, DateTime.UtcNow.AddMinutes(-5), @"C:\Users\Test\AppData\Roaming\Spotify\Spotify.exe", "spotify", 1) },
                            new[] { "spotify" },
                            RamPercentOfTotal: 8.5);

                        win.AppsViewModel.RunningApps.Add(new ViewModels.RunningAppItemModel(sample1));
                        win.AppsViewModel.RunningApps.Add(new ViewModels.RunningAppItemModel(sample2));
                        win.AppsViewModel.SleepApps.Add(new ViewModels.SleepAppItemModel(sample1));
                        win.AppsViewModel.SleepApps.Add(new ViewModels.SleepAppItemModel(sample2) { IsSleeping = true });
                        win.AppsViewModel.WinGetUpdates.Add(new ViewModels.WinGetUpdateItemModel(
                            new Tempo.Services.WinGetPackageUpdate("Visual Studio Code", "Microsoft.VisualStudioCode", "1.95.0", "1.96.2")));
                        win.AppsViewModel.WinGetUpdates.Add(new ViewModels.WinGetUpdateItemModel(
                            new Tempo.Services.WinGetPackageUpdate("7-Zip Compression Utility", "7zip.7zip", "24.08", "24.09")));

                        win.SelectTab("Apps");
                        foreach (var (w, h) in new[] { (520.0, 826.0), (480.0, 640.0) })
                        {
                            win.Width = w;
                            win.Height = h;
                            foreach (string theme in new[] { "dark", "light" })
                            {
                                win.ApplyTheme(theme);
                                foreach (string lang in new[] { "en", "ar" })
                                {
                                    LocalizationManager.SetLanguage(lang);
                                    win.ApplyLanguageUi(lang);
                                    foreach (string sub in new[] { "Running", "Gaming", "WinGet" })
                                    {
                                        win.SelectAppsSubTab(sub);
                                        PumpAndLayout(win);
                                        Assert.Equal(0.0, win.MainContentScrollViewer.ScrollableWidth);
                                    }
                                }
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
                WpfStaRunner.Run(() =>
                {
                    LocalizationManager.Initialize(prevLang);
                    ThemeManager.Initialize(prevTheme);
                });
            }
        }

        [Fact]
        public void MainWindow_HardwarePopulated_ZeroHorizontalScrollAndNoTrimAt520And480()
        {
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
                    try
                    {
                        win.HardwareViewModel.ApplySpecs(new ViewModels.HardwareSpecsSnapshot(
                            "Dell XPS 15 9500", "Intel Core i7-10750H", 2.60, 22, 56,
                            "NVIDIA GeForce GTX 1650 Ti", 18, 49, 1024, 4096,
                            "32 GB DDR4 @ 2667 MHz", "12.4MB/s", "2.1MB/s", 14, "1d 4h 22m", "88% (Charging)"));
                        win.HardwareViewModel.UpdateTopRamProcesses(new[]
                        {
                            new ViewModels.HardwareTopRamItem("chrome", "Google Chrome (Long Title Test)", 840.5, null),
                            new ViewModels.HardwareTopRamItem("code", "Visual Studio Code", 620.0, null)
                        });
                        win.HardwareViewModel.StorageDrives.Add(new ViewModels.StorageDriveItemModel(
                            new ViewModels.StorageDriveSnapshot("C:", "Windows (OS) Very Long Volume Label", 512.0, 245.0, 52.1, "SSD", "Read-Only")));
                        win.HardwareViewModel.StorageDrives.Add(new ViewModels.StorageDriveItemModel(
                            new ViewModels.StorageDriveSnapshot("D:", "Data Archive", 1000.0, 620.0, 38.0, "HDD", "Read-Only")));
                        win.SyncHardwareUiFromViewModel();

                        win.SelectTab("Hardware");
                        foreach (var (w, h) in new[] { (520.0, 826.0), (480.0, 640.0) })
                        {
                            win.Width = w;
                            win.Height = h;
                            foreach (string theme in new[] { "dark", "light" })
                            {
                                win.ApplyTheme(theme);
                                foreach (string lang in new[] { "en", "ar" })
                                {
                                    LocalizationManager.SetLanguage(lang);
                                    win.ApplyLanguageUi(lang);
                                    PumpAndLayout(win);
                                    Assert.Equal(0.0, win.MainContentScrollViewer.ScrollableWidth);

                                    foreach (var tb in FindDescendants<System.Windows.Controls.TextBlock>(win.PanelDiagnostic))
                                    {
                                        string txt = tb.Text ?? string.Empty;
                                        Assert.DoesNotContain("TRIM", txt, StringComparison.OrdinalIgnoreCase);
                                        Assert.DoesNotContain("Retrim", txt, StringComparison.OrdinalIgnoreCase);
                                        Assert.DoesNotContain("Defrag", txt, StringComparison.OrdinalIgnoreCase);
                                    }
                                    foreach (var btn in FindDescendants<System.Windows.Controls.Button>(win.PanelDiagnostic))
                                    {
                                        string content = btn.Content?.ToString() ?? string.Empty;
                                        Assert.DoesNotContain("TRIM", content, StringComparison.OrdinalIgnoreCase);
                                        Assert.DoesNotContain("Retrim", content, StringComparison.OrdinalIgnoreCase);
                                        Assert.DoesNotContain("Defrag", content, StringComparison.OrdinalIgnoreCase);
                                    }
                                }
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
                WpfStaRunner.Run(() =>
                {
                    LocalizationManager.Initialize(prevLang);
                    ThemeManager.Initialize(prevTheme);
                });
            }
        }

        [Fact]
        public void MainWindow_SettingsAndFeedback_ZeroHorizontalScrollAt520And480()
        {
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
                    try
                    {
                        foreach (var (w, h) in new[] { (520.0, 826.0), (480.0, 640.0) })
                        {
                            win.Width = w;
                            win.Height = h;
                            foreach (string theme in new[] { "dark", "light" })
                            {
                                win.ApplyTheme(theme);
                                foreach (string lang in new[] { "en", "ar" })
                                {
                                    LocalizationManager.SetLanguage(lang);
                                    win.ApplyLanguageUi(lang);

                                    foreach (string section in new[] { "Settings", "Feedback" })
                                    {
                                        win.SelectTab(section);
                                        PumpAndLayout(win);
                                        Assert.Equal(0.0, win.MainContentScrollViewer.ScrollableWidth);
                                    }

                                    Assert.NotNull(win.BtnSettingsQuickBoot);
                                    Assert.NotNull(win.BtnSettingsQuickHistory);
                                    Assert.NotNull(win.BtnCopyDiagnostics);
                                    Assert.NotNull(win.BtnSubmitFeedback);
                                }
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
                WpfStaRunner.Run(() =>
                {
                    LocalizationManager.Initialize(prevLang);
                    ThemeManager.Initialize(prevTheme);
                });
            }
        }

        [Fact]
        public void MainWindow_MiniBarTopAndSide_DarkLightEnAr_CleanAndSynced()
        {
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
                    };
                    win.PauseBackgroundTimers();
                    try
                    {
                        foreach (var dock in new[] { DockPosition.TopToolbar, DockPosition.Side })
                        {
                            win._toolbarDock = dock;
                            win._isToolbarEnabled = true;

                            foreach (string theme in new[] { "dark", "light" })
                            {
                                win.ApplyTheme(theme);
                                foreach (string lang in new[] { "en", "ar" })
                                {
                                    LocalizationManager.SetLanguage(lang);
                                    win.ApplyLanguageUi(lang);

                                    var expectedDir = lang == "ar" ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
                                    Assert.Equal(expectedDir, win.CompanionBarHorizontal.FlowDirection);
                                    Assert.Equal(expectedDir, win.CompanionBarVertical.FlowDirection);

                                    var activeBar = dock == DockPosition.Side
                                        ? win.CompanionBarVertical
                                        : win.CompanionBarHorizontal;
                                    Assert.NotNull(activeBar.Background);
                                    Assert.NotNull(activeBar.BorderBrush);
                                    Assert.True(win.BarCpuKpiArcH.Stroke != null);
                                    Assert.True(win.BarRamKpiArcH.Stroke != null);
                                    Assert.True(win.BarCpuKpiArcV.Stroke != null);
                                    Assert.True(win.BarRamKpiArcV.Stroke != null);
                                }
                            }
                        }

                        // Ensure no legacy hardcoded dark hex animation values remain in MainWindow.xaml.cs
                        string csPath = Path.Combine(RepoRoot(), "MainWindow.xaml.cs");
                        string cs = File.ReadAllText(csPath);
                        Assert.DoesNotContain("Color.FromRgb(0x2E, 0x3A, 0x52)", cs, StringComparison.Ordinal);
                        Assert.DoesNotContain("Color.FromRgb(0x00, 0xE5, 0xFF)", cs, StringComparison.Ordinal);
                    }
                    finally
                    {
                        win.Close();
                    }
                });
            }
            finally
            {
                WpfStaRunner.Run(() =>
                {
                    LocalizationManager.Initialize(prevLang);
                    ThemeManager.Initialize(prevTheme);
                });
            }
        }

        [Fact]
        public void MainWindow_CopyDiagnosticsLabel_ResetsOnLanguageSwitch()
        {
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
                    };
                    win.PauseBackgroundTimers();
                    try
                    {
                        LocalizationManager.SetLanguage("en");
                        win.ApplyLanguageUi("en");

                        // Simulate post-copy confirmation state
                        win.TxtCopyDiagnosticsBtn.Text = "Diagnostics Copied";
                        Tempo.Controls.ButtonProgress.SetIsSuccess(win.BtnCopyDiagnostics, true);

                        // Switching EN -> AR must reset the label to Arabic default (never stale English)
                        LocalizationManager.SetLanguage("ar");
                        win.ApplyLanguageUi("ar");

                        Assert.Equal("نسخ التشخيص", win.TxtCopyDiagnosticsBtn.Text);
                        Assert.False(Tempo.Controls.ButtonProgress.GetIsSuccess(win.BtnCopyDiagnostics));
                        Assert.False(win.SettingsFeedbackViewModel.DiagnosticsCopied);

                        // Switching AR -> EN must restore English default cleanly
                        LocalizationManager.SetLanguage("en");
                        win.ApplyLanguageUi("en");
                        Assert.Equal("Copy Diagnostics", win.TxtCopyDiagnosticsBtn.Text);
                    }
                    finally
                    {
                        win.Close();
                    }
                });
            }
            finally
            {
                WpfStaRunner.Run(() =>
                {
                    LocalizationManager.Initialize(prevLang);
                    ThemeManager.Initialize(prevTheme);
                });
            }
        }

        [Fact]
        public void MainWindow_LanguageButtonsAndApplyTheme_SyncSettingsFeedbackViewModel()
        {
            string prevLang = LocalizationManager.CurrentLanguage;
            string prevTheme = ThemeManager.CurrentTheme;
            string settingsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Tempo",
                "settings.json");
            bool hadSettings = File.Exists(settingsPath);
            string? priorSettings = hadSettings ? File.ReadAllText(settingsPath) : null;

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
                    };
                    win.PauseBackgroundTimers();
                    try
                    {
                        win._toolbarDock = DockPosition.Side;
                        win.ApplyTheme("light");
                        Assert.Equal("light", win.SettingsFeedbackViewModel.Theme);
                        Assert.Equal(DockPosition.Side, win._toolbarDock);

                        win.BtnLangArabic.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        Assert.Equal("ar", win.SettingsFeedbackViewModel.Language);
                        Assert.Equal(FlowDirection.RightToLeft, win.FlowDirection);

                        win.BtnLangEnglish.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        Assert.Equal("en", win.SettingsFeedbackViewModel.Language);
                        Assert.Equal(FlowDirection.LeftToRight, win.FlowDirection);

                        win.ApplyTheme("dark");
                        Assert.Equal("dark", win.SettingsFeedbackViewModel.Theme);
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
        }

        private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T match)
                    yield return match;
                foreach (var nested in FindDescendants<T>(child))
                    yield return nested;
            }
        }

        private static void ApplyAllTemplates(DependencyObject root)
        {
            if (root is FrameworkElement fe)
            {
                fe.ApplyTemplate();
            }
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                ApplyAllTemplates(VisualTreeHelper.GetChild(root, i));
            }
        }
    }
}
