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
            Assert.Contains("Width=\"468\" Height=\"720\"", xaml);
            Assert.Contains("MinWidth=\"448\" MinHeight=\"620\" MaxWidth=\"560\"", xaml);
            Assert.Contains("x:Name=\"SidebarColumn\" Width=\"64\"", xaml);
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
            foreach (string hex in new[] { "#F3F5F9", "#EAEFF6", "#FFFFFF", "#2563EB", "#0F172A" })
                Assert.Contains(hex, light);
            foreach (string hex in new[] { "#14161B", "#101216", "#1C1F26", "#3B82F6", "#F1F5F9" })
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
            Assert.Contains("SelectHubSection(\"PrivacyServices\")", code);
            Assert.Contains("EnsureSlot(SlotRestoreHistory", code);
            Assert.Contains("EnsureSlot(SlotBootInspector", code);
        }
    }
}
