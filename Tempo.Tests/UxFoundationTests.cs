using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Tempo.Tests
{
    public class UxFoundationTests
    {
        private static string Root() => Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", ".."));
        private static string Read(params string[] parts) =>
            File.ReadAllText(Path.Combine(new[] { Root() }.Concat(parts).ToArray()));

        [Fact]
        public void Shell_HasFiveSectionsSettingsAndFeedbackFooter()
        {
            string xaml = Read("MainWindow.xaml");
            var tags = Regex.Matches(xaml,
                    "RailNavButton[^>]*Tag=\"([^\"]+)\"")
                .Select(m => m.Groups[1].Value).ToArray();
            Assert.Equal(new[] { "Home", "Protection", "Storage",
                "Apps", "Toolbox", "Settings", "Feedback" }, tags);
        }

        [Fact]
        public void Home_IsScanSummaryExecuteWithDetailsCollapsed()
        {
            string xaml = Read("Views", "SmartCareView.xaml");
            Assert.Contains("HomeScan", xaml);
            Assert.Contains("HomeExecute", xaml);
            Assert.Equal(3, Regex.Matches(xaml, "Txt(Space|Startup|Privacy)Summary").Count);
            Assert.Contains("<Expander Header=\"{DynamicResource HomeDetails}\"", xaml);
            Assert.DoesNotContain("SmartCarePreview}\" Padding", xaml);
        }

        [Fact]
        public void HomeStrings_ExistInArabicAndEnglish()
        {
            string ar = Read("Resources", "Strings.ar.xaml");
            string en = Read("Resources", "Strings.en.xaml");
            foreach (string key in new[] { "ShellHome", "ShellProtection", "ShellStorage", "ShellToolbox", "ShellBack", "ShellTheme", "ShellCleanup",
                "ShellStartupPerformance", "ShellPrivacy", "ShellGaming",
                "ShellApps", "ShellRestore", "ShellSettings",
                "HomeScan", "HomeExecute", "HomeSpace", "HomeStartup",
                "HomePrivacy", "HomeDetails" })
            {
                Assert.Contains("x:Key=\"" + key + "\"", ar);
                Assert.Contains("x:Key=\"" + key + "\"", en);
            }
            Assert.Contains("افحص جهازي", ar);
            Assert.Contains("نفّذ التحسينات الآمنة", ar);
        }
    }
}
