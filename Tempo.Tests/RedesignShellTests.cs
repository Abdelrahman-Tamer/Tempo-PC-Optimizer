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
        public void Shell_IsResizableFluentSidebar()
        {
            string xaml = Read("MainWindow.xaml");
            string code = Read("MainWindow.xaml.cs");
            string theme = Read("Resources", "Theme.xaml");
            Assert.Contains("Width=\"960\" Height=\"680\"", xaml);
            Assert.Contains("MinWidth=\"460\" MinHeight=\"600\"", xaml);
            Assert.Contains("ResizeMode=\"CanResizeWithGrip\"", xaml);
            Assert.Contains("x:Name=\"SidebarColumn\" Width=\"220\"", xaml);
            Assert.Contains("compact ? 64 : 220", code);
            Assert.Contains("ActualWidth < 680", code);
            Assert.Contains("Math.Min(1040, available)", code);
            Assert.Contains("#111318", theme);
            Assert.Contains("#181B22", theme);
            Assert.Contains("#1F242E", theme);
            Assert.Contains("#262C38", theme);
            Assert.Contains("#3B82F6", theme);
            Assert.Contains("x:Key=\"PageTitle\"", theme);
            Assert.Contains("x:Key=\"SidebarNavButton\"", theme);
            Assert.Contains("AutomationProperties.Name", xaml);
            Assert.Contains("Key.Escape", code);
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
                "\"Feedback\"",
            })
                Assert.Contains(target, code);
            Assert.Contains("SelectHubSection(\"PrivacyServices\")", code);
            Assert.Contains("EnsureSlot(SlotRestoreHistory", code);
            Assert.Contains("EnsureSlot(SlotBootInspector", code);
        }
    }
}
