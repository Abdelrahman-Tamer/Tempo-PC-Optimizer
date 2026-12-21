using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services;
using Tempo.Services.Elevation;
using Tempo.ViewModels;
using Xunit;

namespace Tempo.Tests
{
    public class HardwareViewModelTests
    {
        private sealed class FakeSpecsProvider : IHardwareSpecsProvider
        {
            public HardwareSpecsSnapshot Snapshot { get; set; } = new(
                DeviceModel: "Dell XPS 15",
                CpuName: "Intel Core i7-10750H",
                CpuClockGhz: 2.60,
                CpuPercent: 18.0,
                CpuTempC: 54.0,
                GpuName: "NVIDIA GTX 1650 Ti",
                GpuLoadPercent: 12.0,
                GpuTempC: 48.0,
                VramUsedMb: 1024.0,
                VramTotalMb: 4096.0,
                RamSpecs: "32 GB DDR4 @ 2667 MHz",
                NetDownDisplay: "12.4MB/s",
                NetUpDisplay: "2.1MB/s",
                PingMs: 14,
                Uptime: "1d 4h 22m",
                PowerSummary: "88% (Charging)");

            public HardwareSpecsSnapshot GetSpecsSnapshot() => Snapshot;
        }

        private sealed class FakeStorageProvider : IStorageHealthProvider
        {
            public List<StorageDriveSnapshot> Drives { get; set; } = new()
            {
                new StorageDriveSnapshot("C:", "Windows", 512.0, 245.0, 52.1, "SSD", "Read-Only"),
                new StorageDriveSnapshot("D:", "Data", 1000.0, 620.0, 38.0, "HDD", "Read-Only")
            };

            public Task<IReadOnlyList<StorageDriveSnapshot>> GetDrivesAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<StorageDriveSnapshot>>(Drives.ToList());
        }

        private sealed class FakeToolLauncher : IWindowsToolLauncher
        {
            public List<string> LaunchedKeys { get; } = new();
            public bool FailLaunch { get; set; }

            public bool TryLaunch(string toolKey, out string displayName, out string error)
            {
                if (!System32WindowsToolLauncher.IsAllowlisted(toolKey))
                {
                    displayName = string.Empty;
                    error = "Tool is not allowlisted.";
                    return false;
                }

                if (FailLaunch)
                {
                    displayName = System32WindowsToolLauncher.GetDisplayName(toolKey);
                    error = "Launch blocked";
                    return false;
                }

                LaunchedKeys.Add(toolKey);
                displayName = System32WindowsToolLauncher.GetDisplayName(toolKey);
                error = string.Empty;
                return true;
            }
        }

        private sealed class FakeBenchmarkService : IBenchmarkService
        {
            public BenchmarkResult NextResult { get; set; } = new(
                TimestampUtc: new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero),
                CpuSha256MbPerSec: 1420.5,
                CpuElapsedMs: 45.1,
                CpuBytesProcessed: 64L * 1024 * 1024,
                RamCopyGbPerSec: 24.8,
                RamElapsedMs: 41.3,
                RamBytesCopied: 1024L * 1024 * 1024,
                DiskSeqWriteMbPerSec: 1850.2,
                DiskWriteElapsedMs: 17.3,
                DiskSeqReadMbPerSec: 2420.7,
                DiskReadElapsedMs: 13.2,
                DiskPayloadBytes: BenchmarkOptions.DefaultDiskPayloadBytes);

            public bool BlockUntilCancelled { get; set; }
            public int RunCalls { get; private set; }
            public int ExportCalls { get; private set; }
            public string? LastSavedPath { get; private set; }

            public async Task<BenchmarkResult> RunAllAsync(IProgress<BenchmarkProgress>? progress = null, CancellationToken ct = default)
            {
                RunCalls++;
                progress?.Report(new BenchmarkProgress("cpu", 1, 3));
                if (BlockUntilCancelled)
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                ct.ThrowIfCancellationRequested();
                progress?.Report(new BenchmarkProgress("done", 3, 3));
                return NextResult;
            }

            public string ExportJson(BenchmarkResult result)
            {
                ExportCalls++;
                return new BenchmarkService().ExportJson(result);
            }

            public async Task SaveJsonAsync(BenchmarkResult result, string filePath, CancellationToken ct = default)
            {
                LastSavedPath = filePath;
                await File.WriteAllTextAsync(filePath, ExportJson(result), ct);
            }
        }

        private static string RepoRoot() => Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", ".."));

        private static string CreateTempSubdir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "tempo-bench-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        [Fact]
        public void BenchmarkOptions_DefaultDiskPayloadIs32Mb()
        {
            var opts = new BenchmarkOptions();
            Assert.Equal(32L * 1024 * 1024, opts.DiskPayloadBytes);
            Assert.Equal(32L * 1024 * 1024, BenchmarkOptions.DefaultDiskPayloadBytes);
        }

        [Fact]
        public async Task BenchmarkService_RunAll_ReturnsRawUnitsAndDeletesTempFile()
        {
            string tempDir = CreateTempSubdir();
            try
            {
                var svc = new BenchmarkService(new BenchmarkOptions
                {
                    CpuPayloadBytes = 2L * 1024 * 1024,
                    RamBufferBytes = 2L * 1024 * 1024,
                    RamPasses = 4,
                    DiskPayloadBytes = 1L * 1024 * 1024,
                    TempDirectory = tempDir
                });

                var stages = new List<string>();
                var progress = new Progress<BenchmarkProgress>(p => stages.Add(p.Stage));

                var result = await svc.RunAllAsync(progress);

                Assert.True(result.CpuSha256MbPerSec > 0);
                Assert.True(result.CpuElapsedMs > 0);
                Assert.True(result.RamCopyGbPerSec > 0);
                Assert.True(result.RamElapsedMs > 0);
                Assert.True(result.DiskSeqWriteMbPerSec > 0);
                Assert.True(result.DiskWriteElapsedMs > 0);
                Assert.True(result.DiskSeqReadMbPerSec > 0);
                Assert.True(result.DiskReadElapsedMs > 0);
                Assert.Equal(1L * 1024 * 1024, result.DiskPayloadBytes);
                Assert.Empty(Directory.GetFiles(tempDir));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        [Fact]
        public async Task BenchmarkService_CancelDuringRun_DeletesTempFileInFinally()
        {
            string tempDir = CreateTempSubdir();
            try
            {
                var svc = new BenchmarkService(new BenchmarkOptions
                {
                    CpuPayloadBytes = 1L * 1024 * 1024,
                    RamBufferBytes = 1L * 1024 * 1024,
                    RamPasses = 1,
                    DiskPayloadBytes = 16L * 1024 * 1024,
                    TempDirectory = tempDir
                });

                using var cts = new CancellationTokenSource();
                var progress = new Progress<BenchmarkProgress>(p =>
                {
                    if (p.Stage == "disk")
                        cts.Cancel();
                });

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svc.RunAllAsync(progress, cts.Token));
                Assert.Empty(Directory.GetFiles(tempDir));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        [Fact]
        public async Task BenchmarkService_WriteError_DeletesTempFileInFinally()
        {
            string tempDir = CreateTempSubdir();
            try
            {
                string? createdTempPath = null;
                var svc = new BenchmarkService(
                    new BenchmarkOptions
                    {
                        CpuPayloadBytes = 512L * 1024,
                        RamBufferBytes = 512L * 1024,
                        RamPasses = 1,
                        DiskPayloadBytes = 1L * 1024 * 1024,
                        TempDirectory = tempDir
                    },
                    diskWriteHookForTest: (path, chunkIndex) =>
                    {
                        createdTempPath = path;
                        if (chunkIndex == 0)
                            throw new IOException("Simulated disk write failure");
                    });

                await Assert.ThrowsAsync<IOException>(() => svc.RunAllAsync());
                Assert.NotNull(createdTempPath);
                Assert.False(File.Exists(createdTempPath));
                Assert.Empty(Directory.GetFiles(tempDir));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        [Fact]
        public void BenchmarkService_ExportJson_HasRawUnitsAndZeroScoreAndZeroPii()
        {
            var svc = new BenchmarkService();
            var result = new BenchmarkResult(
                TimestampUtc: new DateTimeOffset(2026, 12, 21, 15, 30, 0, TimeSpan.Zero),
                CpuSha256MbPerSec: 1234.56,
                CpuElapsedMs: 51.8,
                CpuBytesProcessed: 64L * 1024 * 1024,
                RamCopyGbPerSec: 21.4,
                RamElapsedMs: 47.8,
                RamBytesCopied: 1024L * 1024 * 1024,
                DiskSeqWriteMbPerSec: 1600.2,
                DiskWriteElapsedMs: 20.0,
                DiskSeqReadMbPerSec: 2500.8,
                DiskReadElapsedMs: 12.8,
                DiskPayloadBytes: 32L * 1024 * 1024);

            string json = svc.ExportJson(result);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("MB/s", root.GetProperty("cpuSha256").GetProperty("unit").GetString());
            Assert.Equal("GB/s", root.GetProperty("ramCopy").GetProperty("unit").GetString());
            Assert.Equal("MB/s", root.GetProperty("diskSequential").GetProperty("writeUnit").GetString());
            Assert.Equal("MB/s", root.GetProperty("diskSequential").GetProperty("readUnit").GetString());

            Assert.DoesNotContain("score", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("percentile", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("points", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Environment.UserName, json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Environment.MachineName, json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Path.GetTempPath(), json, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task HardwareViewModel_LoadsSpecsTopRamReadOnlyDrivesAndNavigatesToApps()
        {
            bool navigated = false;
            var vm = new HardwareViewModel(
                new FakeSpecsProvider(),
                new FakeStorageProvider(),
                new FakeBenchmarkService(),
                new FakeToolLauncher(),
                navigateToApps: () => navigated = true);

            vm.RefreshSpecs();
            await vm.LoadStorageDrivesAsync();
            vm.UpdateTopRamProcesses(new[]
            {
                new HardwareTopRamItem("chrome", "Google Chrome", 840.5, null),
                new HardwareTopRamItem("code", "VS Code", 620.0, null)
            });
            vm.NavigateToApps();

            Assert.Equal("Dell XPS 15", vm.DeviceModel);
            Assert.Contains("Intel Core i7-10750H", vm.CpuInfo);
            Assert.Contains("14 ms", vm.PingInfo);
            Assert.True(vm.ShowVram);
            Assert.Equal(2, vm.TopRamProcesses.Count);
            Assert.Equal(2, vm.StorageDrives.Count);
            Assert.All(vm.StorageDrives, d => Assert.True(d.IsReadOnly));
            Assert.True(navigated);
        }

        [Fact]
        public async Task HardwareViewModel_RunCancelAndExportBenchmark_BehavesHonestly()
        {
            var bench = new FakeBenchmarkService();
            var toasts = new List<(string Message, bool IsWarning)>();
            var vm = new HardwareViewModel(
                new FakeSpecsProvider(),
                new FakeStorageProvider(),
                bench,
                new FakeToolLauncher(),
                toastCallback: (m, w) => toasts.Add((m, w)));

            Assert.False(vm.HasBenchmarkResult);
            Assert.Null(vm.BuildBenchmarkExportJson());

            await vm.RunBenchmarkAsync();
            Assert.True(vm.HasBenchmarkResult);
            Assert.Contains("MB/s", vm.CpuBenchDisplay);
            Assert.Contains("ms", vm.CpuElapsedDisplay);
            Assert.Contains("GB/s", vm.RamBenchDisplay);
            Assert.Contains("MB/s", vm.DiskWriteDisplay);
            Assert.Contains("MB/s", vm.DiskReadDisplay);
            Assert.DoesNotContain("score", vm.CpuBenchDisplay, StringComparison.OrdinalIgnoreCase);

            string? json = vm.BuildBenchmarkExportJson();
            Assert.NotNull(json);
            Assert.DoesNotContain("percentile", json!, StringComparison.OrdinalIgnoreCase);

            string exportPath = Path.Combine(Path.GetTempPath(), $"tempo-bench-export-{Guid.NewGuid():N}.json");
            try
            {
                bool saved = await vm.ExportBenchmarkToFileAsync(exportPath);
                Assert.True(saved);
                Assert.True(File.Exists(exportPath));
            }
            finally
            {
                if (File.Exists(exportPath)) File.Delete(exportPath);
            }

            bench.BlockUntilCancelled = true;
            var runTask = vm.RunBenchmarkAsync();
            await Task.Delay(30);
            Assert.True(vm.IsBenchmarkRunning);
            vm.CancelBenchmark();
            await runTask;
            Assert.False(vm.IsBenchmarkRunning);
        }

        [Theory]
        [InlineData("taskmgr", true)]
        [InlineData("diskmgmt", true)]
        [InlineData("resmon", true)]
        [InlineData("eventvwr", true)]
        [InlineData("services", true)]
        [InlineData("devmgmt", true)]
        [InlineData("ncpa", true)]
        [InlineData("defrag", false)]
        [InlineData("cmd", false)]
        [InlineData("powershell", false)]
        [InlineData("../evil.exe", false)]
        [InlineData("optimize-volume", false)]
        public void WindowsToolLauncher_AllowlistEnforcedStrictly(string toolKey, bool expectedAllowed)
        {
            var launcher = new FakeToolLauncher();
            var toasts = new List<(string Message, bool IsWarning)>();
            var vm = new HardwareViewModel(
                new FakeSpecsProvider(),
                new FakeStorageProvider(),
                new FakeBenchmarkService(),
                launcher,
                toastCallback: (m, w) => toasts.Add((m, w)));

            bool ok = vm.LaunchWindowsTool(toolKey);
            Assert.Equal(expectedAllowed, ok);
            if (expectedAllowed)
                Assert.Contains(toolKey, launcher.LaunchedKeys);
            else
                Assert.Empty(launcher.LaunchedKeys);
        }

        [Fact]
        public void HardwareViewModel_HasZeroConfigureAwaitFalse()
        {
            string vmPath = Path.Combine(RepoRoot(), "ViewModels", "HardwareViewModel.cs");
            Assert.True(File.Exists(vmPath));
            string source = File.ReadAllText(vmPath);
            Assert.DoesNotContain("ConfigureAwait(false)", source, StringComparison.Ordinal);
        }

        [Fact]
        public void SecurityRedLines_AllowlistLockedAt8_AndNoTrimInPanelDiagnostic()
        {
            Assert.Equal(8, BatchActionAllowlist.ProductionActionIds.Count);

            string xamlPath = Path.Combine(RepoRoot(), "MainWindow.xaml");
            string xaml = File.ReadAllText(xamlPath);
            int start = xaml.IndexOf("x:Name=\"PanelDiagnostic\"", StringComparison.Ordinal);
            Assert.True(start >= 0);
            int end = xaml.IndexOf("x:Name=\"PanelSettings\"", start, StringComparison.Ordinal);
            Assert.True(end > start);
            string section = xaml.Substring(start, end - start);

            Assert.DoesNotContain("BtnSsdTrim", section, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Retrim", section, StringComparison.OrdinalIgnoreCase);
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(section, @"\bTRIM\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase),
                "PanelDiagnostic must not contain TRIM UI.");
            Assert.DoesNotContain("Defrag", section, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Optimize-Volume", section, StringComparison.OrdinalIgnoreCase);
        }
    }
}
