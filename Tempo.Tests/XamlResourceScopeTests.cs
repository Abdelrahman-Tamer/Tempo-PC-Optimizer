using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using Tempo.Views;
using Xunit;

namespace Tempo.Tests
{
    // Regression: lazy Views are constructed before entering MainWindow's
    // logical tree, so every StaticResource they use must resolve from the
    // View itself or Application resources -- never MainWindow.Resources.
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
    }
}
