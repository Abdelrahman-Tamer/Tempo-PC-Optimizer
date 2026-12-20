using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using Tempo.Services;
using Tempo.ViewModels;
using Xunit;

namespace Tempo.Tests
{
    [Collection("LocalizationState")]
    public class ThemeAndLocalizationTests
    {
        private static string RepoRoot() => Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", ".."));

        [Fact]
        public void ThemeManager_DefaultsToDark_AndSwitchesLive()
        {
            string prev = ThemeManager.CurrentTheme;
            string? notified = null;
            void Handler(string t) => notified = t;

            try
            {
                ThemeManager.ThemeChanged += Handler;
                ThemeManager.Initialize(null);
                Assert.Equal("dark", ThemeManager.CurrentTheme);

                ThemeManager.SetTheme("light");
                Assert.Equal("light", ThemeManager.CurrentTheme);
                Assert.Equal("light", notified);

                ThemeManager.SetTheme("dark");
                Assert.Equal("dark", ThemeManager.CurrentTheme);
                Assert.Equal("dark", notified);

                ThemeManager.Initialize("invalid-theme");
                Assert.Equal("dark", ThemeManager.CurrentTheme);
            }
            finally
            {
                ThemeManager.ThemeChanged -= Handler;
                ThemeManager.Initialize(prev);
            }
        }

        [Fact]
        public void ThemeDictionaries_DarkAndLight_HaveMatchingKeys()
        {
            string root = RepoRoot();
            string darkPath = Path.Combine(root, "Resources", "Themes", "Dark.xaml");
            string lightPath = Path.Combine(root, "Resources", "Themes", "Light.xaml");

            Assert.True(File.Exists(darkPath), $"Dark.xaml must exist at {darkPath}");
            Assert.True(File.Exists(lightPath), $"Light.xaml must exist at {lightPath}");

            var keyRegex = new Regex(@"x:Key=""([^""]+)""", RegexOptions.Compiled);
            var darkKeys = keyRegex.Matches(File.ReadAllText(darkPath)).Select(m => m.Groups[1].Value).ToHashSet();
            var lightKeys = keyRegex.Matches(File.ReadAllText(lightPath)).Select(m => m.Groups[1].Value).ToHashSet();

            Assert.NotEmpty(darkKeys);
            Assert.Empty(darkKeys.Except(lightKeys));
            Assert.Empty(lightKeys.Except(darkKeys));
        }

        [Fact]
        public void StringsEn_ContainsZeroMixedArabicCharacters()
        {
            string enPath = Path.Combine(RepoRoot(), "Resources", "Strings.en.xaml");
            Assert.True(File.Exists(enPath), $"Strings.en.xaml must exist at {enPath}");

            string enText = File.ReadAllText(enPath);
            // Strip XML comments before scanning string values
            string withoutComments = Regex.Replace(enText, @"<!--.*?-->", "", RegexOptions.Singleline);
            Assert.DoesNotMatch(@"[\u0600-\u06FF]", withoutComments);
        }

        [Fact]
        public void StringsEnAndAr_HaveExactKeyParity()
        {
            string root = RepoRoot();
            string enPath = Path.Combine(root, "Resources", "Strings.en.xaml");
            string arPath = Path.Combine(root, "Resources", "Strings.ar.xaml");

            var keyRegex = new Regex(@"x:Key=""([^""]+)""", RegexOptions.Compiled);
            var enKeys = keyRegex.Matches(File.ReadAllText(enPath)).Select(m => m.Groups[1].Value).ToHashSet();
            var arKeys = keyRegex.Matches(File.ReadAllText(arPath)).Select(m => m.Groups[1].Value).ToHashSet();

            Assert.Empty(enKeys.Except(arKeys));
            Assert.Empty(arKeys.Except(enKeys));
        }

        [Fact]
        public void MainWindow_TogglesFlowDirectionAndTheme_OnStaThread()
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
                        Assert.Equal(FlowDirection.LeftToRight, win.FlowDirection);
                        Assert.Equal(FlowDirection.LeftToRight, win.ShellViewModel.FlowDirection);

                        LocalizationManager.SetLanguage("ar");
                        win.ApplyLanguageUi("ar");
                        Assert.Equal(FlowDirection.RightToLeft, win.FlowDirection);
                        Assert.Equal(FlowDirection.RightToLeft, win.ShellViewModel.FlowDirection);

                        win.ApplyTheme("light");
                        Assert.Equal("light", ThemeManager.CurrentTheme);
                        Assert.Equal("light", win.ShellViewModel.CurrentTheme);

                        win.ApplyTheme("dark");
                        Assert.Equal("dark", ThemeManager.CurrentTheme);
                        Assert.Equal("dark", win.ShellViewModel.CurrentTheme);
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
    }
}
