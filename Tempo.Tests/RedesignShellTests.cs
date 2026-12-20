using System;
using System.IO;
using System.Linq;
using Xunit;

namespace Tempo.Tests
{
    public class RedesignShellTests
    {
        private static string Read(params string[] parts) =>
            File.ReadAllText(Path.Combine(new[]
            {
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                    "..", "..", "..", ".."))
            }.Concat(parts).ToArray()));

        [Fact]
        public void Shell_IsPcManagerGeometryWithIconRail()
        {
            string xaml = Read("MainWindow.xaml");
            string code = Read("MainWindow.xaml.cs");
            Assert.Contains("Width=\"480\" Height=\"720\"", xaml);
            Assert.Contains("MinWidth=\"460\" MinHeight=\"620\" MaxWidth=\"560\"", xaml);
            Assert.Contains("x:Name=\"SidebarColumn\" Width=\"72\"", xaml);
            Assert.Contains("RailNavButton", xaml);
            Assert.Contains("TempoSubPageHeader", xaml);
            Assert.Contains("BtnShellBack", xaml);
            Assert.Contains("NavigateBack()", code);
            Assert.Contains("AutomationProperties.Name", xaml);
        }

        [Fact]
        public void DesignSystem_LightDarkTokensAndControls()
        {
            string app = Read("App.xaml");
            string light = Read("Resources", "Theme.Light.xaml");
            string dark = Read("Resources", "Theme.Dark.xaml");
            string controls = Read("Resources", "Controls.xaml");
            Assert.Contains("Theme.Dark.xaml", app);
            Assert.Contains("Controls.xaml", app);
            foreach (string hex in new[] { "#D7E1F0", "#E9EFF9", "#FFFFFF", "#1473D9", "#0F1C2E" })
                Assert.Contains(hex, light);
            foreach (string hex in new[] { "#0A0F1A", "#101826", "#1D293D", "#1776D6", "#F5F8FF" })
                Assert.Contains(hex, dark);
            foreach (string key in new[]
            {
                "TempoCard", "TempoHeroCard", "TempoActionTile",
                "TempoListRow", "TempoToggleSwitch", "TempoStatusPill",
                "TempoStateBanner", "TempoSubPageHeader", "RailNavButton",
            })
                Assert.Contains("x:Key=\"" + key + "\"", controls);
            Assert.Contains("{DynamicResource CardBackground}", controls);
            string code = Read("MainWindow.xaml.cs");
            Assert.Contains("ApplyTheme", code);
            Assert.Contains("SelectedTheme", code);
        }

        [Fact]
        public void Shell_U1PrototypeTemplateGaugeAndFeedback()
        {
            string xaml = Read("MainWindow.xaml");
            string code = Read("MainWindow.xaml.cs");
            Assert.Contains("Tempo PC Optimizer", xaml);
            Assert.Contains("BtnShellFeedback", xaml);
            Assert.Contains("BtnShellSettings", xaml);
            Assert.Contains("GaugeValue", xaml);
            Assert.Contains("GaugeNeedle", xaml);
            Assert.Contains("TxtTempoScore", xaml);
            Assert.Contains("UpdateTempoGauge(100 - loadPercent)", code);
            Assert.Contains("OverviewBoosted", code);
            // Active nav: no filled pill, full-height flush indicator.
            Assert.Contains("button.Background = Brushes.Transparent;", code);
            Assert.Contains("VerticalAlignment=\"Stretch\" Visibility=\"Collapsed\"", xaml);
            Assert.DoesNotContain("Height=\"18\" Fill=\"{DynamicResource Accent}\"", xaml);
        }

        [Fact]
        public void Shell_MapsEveryExistingSurface()
        {
            string code = Read("MainWindow.xaml.cs");
            foreach (string target in new[]
            {
                "\"Overview\"", "\"SmartCare\"", "\"Cleanup\"",
                "\"Startup\"", "\"Benchmarks\"", "\"Hardware\"",
                "\"Privacy\"", "\"Gaming\"", "\"WinGet\"",
                "\"Processes\"", "\"Restore\"", "\"Settings\"",
                "\"Feedback\"", "\"Protection\"", "\"Storage\"",
                "\"Toolbox\"",
            })
                Assert.Contains(target, code);
            Assert.Contains("\"ProtectionHub\"", code);
            Assert.Contains("ProtectionHub_Click", code);
            Assert.Contains("EnsureSlot(SlotRestoreHistory", code);
            Assert.Contains("EnsureSlot(SlotBootInspector", code);
        }
        [Fact]
        public void Storage_U2ControlsGroupsDriveBarAndStickyBar()
        {
            string xaml = Read("MainWindow.xaml");
            string code = Read("MainWindow.xaml.cs");
            string controls = Read("Resources", "Controls.xaml");
            string view = Read("Views", "SmartCleanerView.xaml");
            string viewCode = Read("Views", "SmartCleanerView.xaml.cs");
            string vm = Read("ViewModels", "SmartCleanerViewModel.cs");
            Assert.Contains("Title=\"Tempo PC Optimizer\"", xaml);
            Assert.Contains("UseLayoutRounding=\"True\"", xaml);
            Assert.Contains("isMainPage", code);
            Assert.Contains("BtnShellBack.Visibility = isMainPage", code);
            foreach (string key in new[]
            {
                "StickyActionBar", "ThemedTextBox",
                "TempoSegmentedButton", "TempoSecondaryButton",
            })
                Assert.Contains("x:Key=\"" + key + "\"", controls);
            Assert.Contains("Property=\"Height\" Value=\"32\"", controls);
            Assert.DoesNotContain("Value=\"12.5\"", controls);
            Assert.DoesNotContain("Value=\"13.5\"", controls);
            Assert.DoesNotContain("Value=\"10.5\"", controls);
            Assert.Contains("ProgDriveUsed", view);
            Assert.Contains("SystemList", view);
            Assert.Contains("BrowsersList", view);
            Assert.Contains("UserList", view);
            Assert.Contains("StickyActionBar", view);
            Assert.Contains("CleanerScanPreview", view);
            Assert.Contains("Typography.NumeralAlignment=\"Tabular\"", view);
            Assert.Contains("CleanerCleanedInline", viewCode);
            Assert.Contains("GroupKey", vm);
            Assert.Contains("SizeText", vm);
            foreach (string lang in new[] { "en", "ar" })
            {
                string strings = Read("Resources",
                    "Strings." + lang + ".xaml");
                Assert.Contains("CleanerGroupBrowsers", strings);
                Assert.Contains("CleanerDriveFreeFormat", strings);
            }
        }

        [Fact]
        public void Protection_U3HubDrillDownsTogglesAndStickyBars()
        {
            string xaml = Read("MainWindow.xaml");
            string code = Read("MainWindow.xaml.cs");
            string privacy = Read("Views", "PrivacyTweaksView.xaml");
            string services = Read("Views", "ServicesProfilesView.xaml");
            string restore = Read("Views", "RestoreHistoryView.xaml");
            Assert.Contains("PanelProtection", xaml);
            Assert.Contains("ProtectionHub", xaml);
            Assert.Equal(3, xaml.Split("ProtectionHub_Click").Length - 1);
            Assert.Contains("SlotProtectionRestore", xaml);
            Assert.Contains("\"RestoreHistory\"", code);
            foreach (string view in new[] { privacy, services })
            {
                Assert.Contains("TempoToggleSwitch", view);
                Assert.Contains("StickyActionBar", view);
                Assert.Contains("TempoPrimaryButton", view);
                Assert.DoesNotContain("ActionBtnWarningStencil", view);
                Assert.DoesNotContain("StaticResource SurfaceContainer", view);
            }
            Assert.Contains("IsManagedByPolicy", privacy);
            Assert.Contains("PrivacyPolicyBadge", privacy);
            Assert.Contains("HistoryEmptyBanner", restore);
            Assert.Contains("TempoSecondaryButton", restore);
            Assert.DoesNotContain("ActionBtnStencil", restore);
        }

        [Fact]
        public void Apps_U4HubSegmentedStickyAndStartupTemplate()
        {
            string xaml = Read("MainWindow.xaml");
            string winget = Read("Views", "WinGetHubView.xaml");
            Assert.Contains("PanelApps", xaml);
            Assert.Equal(3, xaml.Split("AppsHub_Click").Length - 1);
            Assert.DoesNotContain("#161922", xaml);
            Assert.DoesNotContain("#11141C", xaml);
            Assert.Contains("TempoSegmentedButton", winget);
            Assert.Contains("StickyActionBar", winget);
            Assert.Contains("ThemedTextBox", winget);
            Assert.DoesNotContain("ActionBtnWarningStencil", winget);
        }
    
        [Fact]
        public void Toolbox_U5HubDrillDownsThemedControls()
        {
            string main = Read("MainWindow.xaml");
            string code = Read("MainWindow.xaml.cs");
            string gaming = Read("Views", "GamingView.xaml");
            Assert.Contains("PanelToolbox", main);
            Assert.Contains("ToolboxHub_Click", code);
            Assert.Contains("ThemedTextBox", gaming);
            Assert.Contains("TempoToggleSwitch", gaming);
            Assert.Contains("StickyActionBar", gaming);
            Assert.DoesNotContain("ActionBtnWarningStencil", gaming);
        }

        [Fact]
        public void SettingsFeedback_U6AppearanceRestoreCopyDiagnostics()
        {
            string main = Read("MainWindow.xaml");
            string code = Read("MainWindow.xaml.cs");
            Assert.Contains("SettingsAppearanceTitle", main);
            Assert.Contains("SettingsRestore_Click", main);
            Assert.Contains("BtnCopyDiagnostics_Click", main);
            Assert.Contains("FeedbackDiagnosticsCopied", code);
            Assert.Contains("BorderBootPerformance.Visibility", code);
        }
    }
}
