using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using Tempo.Views;
using Xunit;

namespace Tempo.Tests
{
    // Regression: lazy Views are constructed before entering MainWindow's
    // logical tree, so every StaticResource they use must resolve from the
    // View itself or Application resources -- never MainWindow.Resources.
    [CollectionDefinition("WpfSta", DisableParallelization = true)]
    public class WpfStaCollection { }

    [Collection("WpfSta")]
    public class XamlResourceScopeTests
    {
        private static string RepoRoot() => Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", ".."));

        private static HashSet<string> Keys(string xaml) => new(
            Regex.Matches(xaml, "x:Key=\"([^\"]+)\"")
                .Select(m => m.Groups[1].Value));

        [Fact]
        public void LazyViews_StaticResourcesResolveWithoutMainWindow()
        {
            string root = RepoRoot();
            string appXaml = File.ReadAllText(Path.Combine(root, "App.xaml"));
            var appKeys = Keys(appXaml);

            // Follow merged dictionaries declared by App.xaml.
            foreach (Match m in Regex.Matches(appXaml,
                         "ResourceDictionary Source=\"([^\"]+)\""))
            {
                string path = Path.Combine(root,
                    m.Groups[1].Value.Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(path),
                    "App merged dictionary missing: " + m.Groups[1].Value);
                appKeys.UnionWith(Keys(File.ReadAllText(path)));
            }

            string[] views = Directory.GetFiles(
                Path.Combine(root, "Views"), "*.xaml");
            Assert.Equal(9, views.Length);
            foreach (string view in views)
            {
                string xaml = File.ReadAllText(view);
                var local = Keys(xaml);
                foreach (Match m in Regex.Matches(xaml,
                             "\\{StaticResource ([^}]+)\\}"))
                {
                    string key = m.Groups[1].Value.Trim();
                    Assert.True(local.Contains(key) || appKeys.Contains(key),
                        Path.GetFileName(view) + " uses StaticResource '" +
                        key + "' that is not local or in App resources");
                }
            }
        }

        [Fact]
        public void LazyViews_ConstructStandaloneOnStaThread()
        {
            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    if (Application.Current == null)
                    {
                        var app = new Tempo.App();
                        app.InitializeComponent();
                    }
                    var views = new FrameworkElement[]
                    {
                        new SmartCareView(),
                        new SmartCleanerView(),
                        new BootInspectorView(),
                        new PrivacyTweaksView(),
                        new ServicesProfilesView(),
                        new GamingView(),
                        new WinGetHubView(),
                        new BenchmarksView(),
                        new RestoreHistoryView(),
                    };
                    Assert.Equal(9, views.Length);
                    Assert.All(views, v => Assert.NotNull(v));
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(60)),
                "STA view construction timed out");
            if (error != null)
                throw new Exception(
                    "Standalone lazy View construction failed: " +
                    error.Message, error);
        }

        [Fact]
        public void MainWindow_ConstructsOnStaThread()
        {
            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    if (Application.Current == null)
                    {
                        var app = new Tempo.App();
                        app.InitializeComponent();
                    }
                    var win = new MainWindow();
                    Assert.NotNull(win);
                    win.Close();
                }
                catch (Exception ex) { error = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(60)),
                "MainWindow construction timed out");
            if (error != null)
                throw new Exception("MainWindow construction failed: " +
                    error.Message, error);
        }

        // Regression (startup Style crash, PR #30 + device retest): a Style
        // whose TargetType does not match the element it is applied to
        // throws "Set property 'System.Windows.FrameworkElement.Style'
        // threw an exception" at runtime. Audit every keyed style usage in
        // every XAML file statically so a mismatch fails CI, not the user.
        [Fact]
        public void AllXaml_StyleUsagesMatchTargetType()
        {
            string root = RepoRoot();
            var files = new List<string>
            {
                Path.Combine(root, "App.xaml"),
                Path.Combine(root, "MainWindow.xaml"),
            };
            files.AddRange(Directory.GetFiles(
                Path.Combine(root, "Views"), "*.xaml"));
            files.AddRange(Directory.GetFiles(
                Path.Combine(root, "Resources"), "*.xaml"));

            string Norm(string? target)
            {
                if (string.IsNullOrWhiteSpace(target)) return "";
                var m = Regex.Match(target, @"\{x:Type\s+([\w:]+)\}");
                string t = m.Success ? m.Groups[1].Value : target.Trim();
                return t.Split(':').Last();
            }
            string? Attr(XElement e, string name) => e.Attributes()
                .FirstOrDefault(a => a.Name.LocalName == name)?.Value;

            var styles = new Dictionary<string, string>();
            var docs = new List<(string File, XDocument Doc)>();
            foreach (string file in files)
            {
                var doc = XDocument.Load(file);
                docs.Add((file, doc));
                foreach (var e in doc.Descendants()
                             .Where(e => e.Name.LocalName == "Style"))
                {
                    string? key = Attr(e, "Key");
                    if (key != null) styles[key] = Norm(Attr(e, "TargetType"));
                }
            }
            Assert.True(styles.Count >= 40,
                "Expected the design-system styles to be found, got " +
                styles.Count);

            // Minimal WPF inheritance chain for the element types used.
            var parent = new Dictionary<string, string>
            {
                ["ToggleButton"] = "ButtonBase", ["Button"] = "ButtonBase",
                ["CheckBox"] = "ToggleButton",
                ["RadioButton"] = "ToggleButton",
                ["RepeatButton"] = "ButtonBase",
                ["ButtonBase"] = "ContentControl",
                ["ContentControl"] = "Control", ["Control"] = "FrameworkElement",
                ["TextBox"] = "TextBoxBase", ["TextBoxBase"] = "Control",
                ["Border"] = "Decorator", ["Decorator"] = "FrameworkElement",
                ["TextBlock"] = "FrameworkElement",
                ["ScrollBar"] = "RangeBase", ["RangeBase"] = "Control",
                ["Window"] = "ContentControl",
                ["UserControl"] = "ContentControl",
                ["ScrollViewer"] = "ContentControl",
                ["ItemsControl"] = "Control",
                ["Expander"] = "HeaderedContentControl",
                ["HeaderedContentControl"] = "ContentControl",
            };
            bool DerivesFrom(string element, string target)
            {
                string? cur = element;
                while (cur != null)
                {
                    if (cur == target) return true;
                    cur = parent.TryGetValue(cur, out var p) ? p : null;
                }
                return false;
            }

            var failures = new List<string>();
            foreach (var (file, doc) in docs)
            {
                string rel = Path.GetRelativePath(root, file);
                foreach (var e in doc.Descendants())
                {
                    string elem = e.Name.LocalName;
                    string? styleAttr = Attr(e, "Style");
                    var m = styleAttr == null ? Match.Empty : Regex.Match(
                        styleAttr, @"\{(?:StaticResource|DynamicResource)\s+([\w.\-]+)\}");
                    if (m.Success)
                    {
                        string key = m.Groups[1].Value;
                        if (!styles.TryGetValue(key, out string? target))
                            failures.Add(rel + ": <" + elem +
                                "> uses unknown style '" + key + "'");
                        else if (target.Length > 0 &&
                                 !DerivesFrom(elem, target))
                            failures.Add(rel + ": <" + elem +
                                "> uses style '" + key +
                                "' with TargetType " + target);
                    }
                    if (elem == "Style")
                    {
                        string? basedOn = Attr(e, "BasedOn");
                        var bm = basedOn == null ? Match.Empty : Regex.Match(
                            basedOn, @"\{StaticResource\s+([\w.\-]+)\}");
                        if (bm.Success &&
                            styles.TryGetValue(bm.Groups[1].Value,
                                out string? baseTarget) &&
                            baseTarget.Length > 0 &&
                            !DerivesFrom(Norm(Attr(e, "TargetType")),
                                baseTarget))
                            failures.Add(rel + ": style '" +
                                Attr(e, "Key") + "' BasedOn '" +
                                bm.Groups[1].Value +
                                "' has incompatible TargetType");
                    }
                    if (elem == "Setter" &&
                        Attr(e, "Property") == "FocusVisualStyle")
                    {
                        string? val = Attr(e, "Value");
                        var vm = val == null ? Match.Empty : Regex.Match(
                            val, @"\{StaticResource\s+([\w.\-]+)\}");
                        if (vm.Success &&
                            styles.TryGetValue(vm.Groups[1].Value,
                                out string? fvTarget) &&
                            fvTarget.Length > 0 &&
                            !DerivesFrom(fvTarget, "Control"))
                            failures.Add(rel + ": FocusVisualStyle '" +
                                vm.Groups[1].Value +
                                "' must target Control, targets " +
                                fvTarget);
                    }
                }
            }
            Assert.True(failures.Count == 0,
                "Style TargetType mismatches:\n" +
                string.Join("\n", failures));
        }

        // Runtime counterpart: construction alone does not apply templates
        // for collapsed panels or lazy views. Show the real window
        // off-screen, walk every shell/hub section in both themes and
        // languages, force layout, and apply every template in the
        // visual tree. Any Style/template fault throws here, in CI.
        [Fact]
        public void MainWindow_AllSectionsThemesLanguages_ApplyTemplates()
        {
            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    if (Application.Current == null)
                    {
                        var app = new Tempo.App();
                        app.InitializeComponent();
                    }
                    // Showing then closing the window must not shut down
                    // the shared test-host Application.
                    Application.Current.ShutdownMode =
                        ShutdownMode.OnExplicitShutdown;
                    var win = new MainWindow
                    {
                        IsShowcaseMode = true,
                        ShowInTaskbar = false,
                        Left = -3000,
                        Top = -3000,
                    };
                    win.PauseBackgroundTimers();
                    // Do not Show() in CI: force measure/arrange/layout
                    // instead, which applies templates without needing an
                    // interactive desktop session.
                    PumpAndLayout(win);
                    try
                    {
                        var sections = new[]
                        {
                            ("Home", "Overview"), ("Home", "SmartCare"),
                            ("Protection", "ProtectionHub"),
                            ("Protection", "Privacy"),
                            ("Protection", "Services"),
                            ("Protection", "RestoreHistory"),
                            ("Storage", "Cleanup"),
                            ("Apps", "AppsHub"), ("Apps", "WinGet"),
                            ("Apps", "Processes"),
                            ("Toolbox", "ToolboxHub"),
                            ("Toolbox", "Gaming"), ("Toolbox", "Boot"),
                            ("Toolbox", "Benchmarks"),
                            ("Toolbox", "Hardware"),
                            ("Settings", "Settings"),
                            ("Settings", "Startup"),
                            ("Feedback", "Feedback"),
                        };
                        foreach (var (section, sub) in sections)
                        {
                            win.SelectShellSection(section, sub);
                            PumpAndLayout(win);
                        }
                        foreach (string hub in new[]
                                 {
                                     "SmartCare", "CleanBoot",
                                     "PrivacyServices", "GamingSleep",
                                     "Apps", "Advanced",
                                     "BenchmarksHistory",
                                 })
                        {
                            win.SelectHubSection(hub);
                            PumpAndLayout(win);
                        }
                        // Theme + language swaps re-evaluate every
                        // DynamicResource in the tree.
                        win.ApplyTheme("light");
                        LocalizationManagerForTests.Set("ar");
                        win.ApplyLanguageUi("ar");
                        win.SelectShellSection("Settings", "Settings");
                        PumpAndLayout(win);
                        win.ApplyTheme("dark");
                        LocalizationManagerForTests.Set("en");
                        win.ApplyLanguageUi("en");
                        win.SelectShellSection("Home", "Overview");
                        PumpAndLayout(win);
                        ApplyAllTemplates(win);
                    }
                    finally
                    {
                        win.Close();
                    }
                }
                catch (Exception ex) { error = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(120)),
                "MainWindow all-sections STA test timed out");
            if (error != null)
                throw new Exception(
                    "MainWindow all-sections template application failed: " +
                    error.Message, error);
        }

        private static void PumpAndLayout(Window win)
        {
            // Layout the content, not the Window itself: measuring an
            // unshown Window is not a supported CI operation.
            if (win.Content is FrameworkElement content)
            {
                content.Measure(new Size(480, 720));
                content.Arrange(new Rect(0, 0, 480, 720));
                content.UpdateLayout();
            }
            win.Dispatcher.Invoke(() => { },
                DispatcherPriority.Background);
            if (win.Content is FrameworkElement again)
                again.UpdateLayout();
        }

        private static void ApplyAllTemplates(DependencyObject root)
        {
            if (root is FrameworkElement fe) fe.ApplyTemplate();
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
                ApplyAllTemplates(VisualTreeHelper.GetChild(root, i));
        }

        // LocalizationManager lives in Tempo.Services; alias kept local so
        // this file needs no extra using for one call.
        private static class LocalizationManagerForTests
        {
            public static void Set(string lang) =>
                Tempo.Services.LocalizationManager.SetLanguage(lang);
        }
    }
}
