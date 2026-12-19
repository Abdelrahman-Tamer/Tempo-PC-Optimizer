using System;
using System.IO;
using System.Linq;
using Tempo.Services;
using Xunit;

namespace Tempo.Tests
{
    // Slice 11: lightweight hub + legacy retirement.
    public class LightweightHubTests
    {
        private static string RepoFile(params string[] parts)
            => File.ReadAllText(Path.Combine(
                new[] { AppDomain.CurrentDomain.BaseDirectory,
                    "..", "..", "..", ".." }.Concat(parts).ToArray()));

        [Fact]
        public void LegacyElevatedCommands_AreRejected()
        {
            string guid = Guid.NewGuid().ToString("N");
            foreach (var args in new[]
            {
                new[] { "--set-approved", "a", "b", "c" },
                new[] { "--measure-boot" },
                new[] { "--trim", "C", "SSD" },
                new[] { "--clean-system-temp", guid },
            })
                Assert.False(
                    ElevatedHelperValidation.HasValidArgumentCount(args),
                    args[0] + " must be retired");
            string app = RepoFile("App.xaml.cs");
            Assert.DoesNotContain("--set-approved", app);
            Assert.DoesNotContain("--measure-boot", app);
            Assert.DoesNotContain("--clean-system-temp", app);
            Assert.DoesNotContain("--run-batch", app);
        }

        [Fact]
        public void HubViews_AreLazySlotsNotEagerXaml()
        {
            string xaml = RepoFile("MainWindow.xaml");
            Assert.DoesNotContain("<views:", xaml);
            foreach (string slot in new[]
            {
                "SlotSmartCare", "SlotGaming", "SlotWinGet",
                "SlotBenchmarks", "SlotSmartCleaner", "SlotPrivacy",
                "SlotServices", "SlotRestoreHistory",
                "SlotBootInspector",
            })
                Assert.Contains(slot, xaml);
            string code = RepoFile("MainWindow.xaml.cs");
            Assert.Contains("EnsureSlot(SlotSmartCare", code);
            Assert.Contains("SelectHubSection", code);
            // 44px hub tap targets, wrapping nav (RTL-safe).
            Assert.Contains("MinHeight=\"44\"", xaml);
            Assert.Contains("<WrapPanel", xaml);
        }

        [Fact]
        public void Tray_PausesTimersAndSensors()
        {
            string code = RepoFile("MainWindow.xaml.cs");
            Assert.Contains("PauseBackgroundTimers()", code);
            Assert.Contains("_hardwareMonitor.PauseSensors()", code);
            Assert.Contains("_hardwareMonitor.EnsureSensorsOpen()", code);
            string hw = RepoFile("Services",
                "HardwareMonitorService.cs");
            Assert.Contains("public void PauseSensors()", hw);
            Assert.Contains("public void EnsureSensorsOpen()", hw);
        }

        [Fact]
        public void Publish_NoTrimmedNoSingleFile_SizeGate()
        {
            string csproj = RepoFile("Tempo.csproj");
            Assert.DoesNotContain("PublishTrimmed", csproj);
            Assert.DoesNotContain("PublishSingleFile", csproj);
            // CI size gate: when the publish step exports the dir,
            // output must stay within the Slice 11 budget.
            string? dir = Environment.GetEnvironmentVariable(
                "TEMPO_PUBLISH_DIR");
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                long bytes = Directory
                    .EnumerateFiles(dir, "*",
                        SearchOption.AllDirectories)
                    .Sum(f => new FileInfo(f).Length);
                Assert.True(bytes <= 40L * 1024 * 1024,
                    $"publish output {bytes} bytes over 40MB budget");
            }
        }
    }
}
