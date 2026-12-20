using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Tempo.Services;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;
using Tempo.Services.Safety;
using Tempo.ViewModels;
using Xunit;

namespace Tempo.Tests
{
    public class CleanViewModelTests
    {
        private sealed class FakeCleanOperationsAdapter : ICleanOperationsAdapter
        {
            public int ScanCalls { get; private set; }
            public int UserTempCleanCalls { get; private set; }
            public int SystemCategoryCleanCalls { get; private set; }
            public int BrowserCleanCalls { get; private set; }
            public int RecycleBinEmptyCalls { get; private set; }
            public int DevCacheCleanCalls { get; private set; }
            public int DismAnalyzeCalls { get; private set; }
            public int DismCleanCalls { get; private set; }
            public int OptimizeRamCalls { get; private set; }

            public string? LastSystemCategory { get; private set; }
            public string? LastDismMode { get; private set; }
            public string? LastDismArgs { get; private set; }
            public bool LastRequestRestorePoint { get; private set; }
            public OperationPreview? LastPreview { get; private set; }
            public bool BrowserRunningBlock { get; set; }

            public CleanScanBreakdown ScanResultToReturn { get; set; } = new(
                UserTempBytes: 100L * 1024 * 1024,
                UserTempFiles: 12,
                WindowsUpdateBytes: 250L * 1024 * 1024,
                WindowsUpdateFiles: 8,
                BrowserCacheBytes: 64L * 1024 * 1024,
                BrowserCacheFiles: 40,
                RecycleBinBytes: 32L * 1024 * 1024,
                RecycleBinItems: 4,
                DevCacheBytes: 16L * 1024 * 1024,
                DevCacheFiles: 10);

            public Task<CleanScanBreakdown> ScanAsync(bool isPortableMode, CancellationToken ct = default)
            {
                ScanCalls++;
                return Task.FromResult(ScanResultToReturn);
            }

            public Task<CleanupResult> CleanUserTempAsync(OperationPreview approvedPreview, CancellationToken ct = default)
            {
                UserTempCleanCalls++;
                LastPreview = approvedPreview;
                return Task.FromResult(new CleanupResult
                {
                    Success = true,
                    ActionName = "Temporary Files",
                    ReclaimedBytes = ScanResultToReturn.UserTempBytes,
                    DeletedFilesCount = ScanResultToReturn.UserTempFiles,
                    Message = "Cleaned user temp"
                });
            }

            public Task<CleanElevatedResult> CleanSystemCategoryAsync(
                string category,
                OperationPreview approvedPreview,
                bool requestRestorePoint,
                CancellationToken ct = default)
            {
                SystemCategoryCleanCalls++;
                LastSystemCategory = category;
                LastPreview = approvedPreview;
                LastRequestRestorePoint = requestRestorePoint;
                return Task.FromResult(new CleanElevatedResult(
                    Success: true,
                    ActionId: BatchActionAllowlist.CleanSystemPurgeActionId,
                    ReclaimedBytes: ScanResultToReturn.WindowsUpdateBytes,
                    DeletedCount: ScanResultToReturn.WindowsUpdateFiles,
                    Message: "Windows Update cache cleaned",
                    RestorePointStatus: requestRestorePoint ? RestorePointStatus.CreatedOrRecent : RestorePointStatus.NotRequested));
            }

            public Task<CleanupResult> CleanBrowserCacheAsync(OperationPreview approvedPreview, CancellationToken ct = default)
            {
                BrowserCleanCalls++;
                LastPreview = approvedPreview;
                if (BrowserRunningBlock)
                {
                    return Task.FromResult(new CleanupResult
                    {
                        Success = false,
                        ActionName = "Browser Cache Flush",
                        Message = "Please close Google Chrome first",
                        Warning = "Browser is running: (Google Chrome)."
                    });
                }
                return Task.FromResult(new CleanupResult
                {
                    Success = true,
                    ActionName = "Browser Cache Flush",
                    ReclaimedBytes = ScanResultToReturn.BrowserCacheBytes,
                    DeletedFilesCount = ScanResultToReturn.BrowserCacheFiles,
                    Message = "Browser cache cleaned"
                });
            }

            public Task<CleanupResult> EmptyRecycleBinAsync(OperationPreview approvedPreview, CancellationToken ct = default)
            {
                RecycleBinEmptyCalls++;
                LastPreview = approvedPreview;
                return Task.FromResult(new CleanupResult
                {
                    Success = true,
                    ActionName = "Empty Recycle Bin",
                    ReclaimedBytes = ScanResultToReturn.RecycleBinBytes,
                    DeletedFilesCount = (int)ScanResultToReturn.RecycleBinItems,
                    Message = "Recycle Bin emptied"
                });
            }

            public Task<CleanupResult> CleanDevCacheAsync(OperationPreview approvedPreview, CancellationToken ct = default)
            {
                DevCacheCleanCalls++;
                LastPreview = approvedPreview;
                return Task.FromResult(new CleanupResult
                {
                    Success = true,
                    ActionName = "Dev Caches Flush",
                    ReclaimedBytes = ScanResultToReturn.DevCacheBytes,
                    DeletedFilesCount = ScanResultToReturn.DevCacheFiles,
                    Message = "Developer cache cleaned"
                });
            }

            public Task<DismAnalyzeResult> AnalyzeDismAsync(OperationPreview approvedPreview, CancellationToken ct = default)
            {
                DismAnalyzeCalls++;
                LastDismMode = "analyze";
                LastDismArgs = DismCommandLine.ArgumentsFor("analyze");
                LastPreview = approvedPreview;
                return Task.FromResult(new DismAnalyzeResult(
                    Success: true,
                    ReclaimableBytes: 512L * 1024 * 1024,
                    CleanupRecommended: true,
                    Message: "Component store cleanup recommended (512.0 MB reclaimable)"));
            }

            public Task<DismCleanResult> CleanDismAsync(
                OperationPreview approvedPreview,
                bool requestRestorePoint,
                CancellationToken ct = default)
            {
                DismCleanCalls++;
                LastDismMode = "cleanup";
                LastDismArgs = DismCommandLine.ArgumentsFor("cleanup");
                LastPreview = approvedPreview;
                LastRequestRestorePoint = requestRestorePoint;
                return Task.FromResult(new DismCleanResult(
                    Success: true,
                    ReclaimedBytes: 512L * 1024 * 1024,
                    Message: "DISM component cleanup completed",
                    RestorePointStatus: requestRestorePoint ? RestorePointStatus.CreatedOrRecent : RestorePointStatus.NotRequested));
            }

            public Task<CleanupResult> OptimizeRamAsync(CancellationToken ct = default)
            {
                OptimizeRamCalls++;
                return Task.FromResult(new CleanupResult
                {
                    Success = true,
                    ActionName = "Turbo RAM Boost",
                    ReclaimedBytes = 180L * 1024 * 1024,
                    DeletedFilesCount = 4,
                    Message = "RAM Boosted: 180.0 MB freed from 4 processes"
                });
            }
        }

        private sealed class FakeRestorePointAdapter : IRestorePointAdapter
        {
            public int CreateCalls { get; private set; }
            public string? LastDescriptionKey { get; private set; }

            public Task<RestorePointActionResult> CreateRestorePointAsync(string descriptionKey, CancellationToken ct = default)
            {
                CreateCalls++;
                LastDescriptionKey = descriptionKey;
                return Task.FromResult(new RestorePointActionResult(
                    Success: true,
                    GuardStatus: RestorePointGuardStatus.Ready,
                    SequenceNumber: 77,
                    Message: "Restore point created (#77)"));
            }
        }

        private sealed class FakeBootStartupAdapter : IBootStartupAdapter
        {
            public int LoadCalls { get; private set; }
            public int MeasureCalls { get; private set; }
            public int ToggleCalls { get; private set; }
            public List<StartupEntryModel> Items { get; } = new();
            public BootPerformanceInfo BootInfo { get; set; } = new()
            {
                BiosTimeSeconds = 9.4,
                MainPathBootSeconds = 28.2,
                ActiveAppsDelaySeconds = 2.1,
                IsMeasured = true,
                Rating = "Moderate",
                RatingText = "Can Improve",
                LastBootUpTime = DateTime.Now.AddHours(-2),
                Uptime = TimeSpan.FromHours(2),
                Recommendation = "Disable high-impact apps."
            };
            public StartupEntryModel? LastToggledItem { get; private set; }
            public bool LastTargetEnabled { get; private set; }
            public bool LastUsedAllowlistElevation { get; private set; }
            public string? LastAllowlistActionId { get; private set; }

            public Task<BootAndStartupSnapshot> LoadBootAndStartupAsync(CancellationToken ct = default)
            {
                LoadCalls++;
                return Task.FromResult(new BootAndStartupSnapshot(BootInfo, Items.ToList()));
            }

            public Task<BootMeasureResult> MeasureBootAsync(CancellationToken ct = default)
            {
                MeasureCalls++;
                return Task.FromResult(BootMeasureResult.Success);
            }

            public Task<StartupToggleOutcome> ToggleStartupItemAsync(
                StartupEntryModel item,
                bool targetEnabled,
                OperationPreview approvedPreview,
                bool isPortableMode,
                bool requestRestorePoint,
                CancellationToken ct = default)
            {
                ToggleCalls++;
                LastToggledItem = item;
                LastTargetEnabled = targetEnabled;
                LastUsedAllowlistElevation = !item.IsUserScope;
                LastAllowlistActionId = item.AllowlistActionId;

                StateValue before = item.CurrentStateValue;
                byte[]? origBytes = item.OriginalApprovedBytes;
                StateValue after;
                if (item.Source == StartupEntrySource.ScheduledTask)
                {
                    after = new StateValue.DWord(targetEnabled ? 1u : 0u);
                }
                else
                {
                    byte[] nextBytes = HardwareMonitorService.BuildApprovedBytes(origBytes, targetEnabled);
                    after = new StateValue.Binary(Convert.ToBase64String(nextBytes));
                    item.OriginalApprovedBytes = nextBytes;
                }
                item.IsEnabled = targetEnabled;
                item.CurrentStateValue = after;

                var tx = new TransactionRecord(
                    TransactionId: Guid.NewGuid(),
                    BatchGroupId: Guid.NewGuid(),
                    TimestampUtc: DateTimeOffset.UtcNow,
                    Category: "boot.startup",
                    TargetId: item.TargetId,
                    ActionId: item.AllowlistActionId,
                    DisplayTitleKey: "CleanStartupToggleTitle",
                    BeforeState: before,
                    AfterState: after,
                    IsReversible: true,
                    Status: TransactionRecordStatus.Applied,
                    Metadata: item.BuildTransactionMetadata());

                return Task.FromResult(new StartupToggleOutcome(true, tx, $"{item.DisplayName} updated"));
            }
        }

        private sealed class FakeCleanTransactionAdapter : ICleanTransactionAdapter
        {
            public List<TransactionRecord> Records { get; } = new();
            public List<Guid> RolledBackTransactions { get; } = new();
            public int RollbackAllStartupCalls { get; private set; }

            public Task RecordBatchAsync(IEnumerable<TransactionRecord> records, CancellationToken ct = default)
            {
                Records.AddRange(records);
                return Task.CompletedTask;
            }

            public Task<RollbackExecutionResult> RollbackTransactionAsync(Guid transactionId, CancellationToken ct = default)
            {
                RolledBackTransactions.Add(transactionId);
                int idx = Records.FindIndex(r => r.TransactionId == transactionId);
                if (idx >= 0)
                {
                    Records[idx] = Records[idx] with { Status = TransactionRecordStatus.Restored };
                }
                return Task.FromResult(new RollbackExecutionResult(
                    RollbackOperationStatus.Succeeded, 1, 0, 0, 0,
                    new[] { transactionId }, Array.Empty<Guid>()));
            }

            public Task<RollbackExecutionResult> RollbackAllStartupAsync(CancellationToken ct = default)
            {
                RollbackAllStartupCalls++;
                var ids = new List<Guid>();
                for (int i = 0; i < Records.Count; i++)
                {
                    if (Records[i].Category == "boot.startup" && Records[i].IsReversible && Records[i].Status == TransactionRecordStatus.Applied)
                    {
                        ids.Add(Records[i].TransactionId);
                        Records[i] = Records[i] with { Status = TransactionRecordStatus.Restored };
                    }
                }
                return Task.FromResult(new RollbackExecutionResult(
                    ids.Count > 0 ? RollbackOperationStatus.Succeeded : RollbackOperationStatus.NothingToRollback,
                    ids.Count, 0, 0, 0, ids, Array.Empty<Guid>()));
            }

            public Task<int> GetActiveStartupUndoCountAsync(CancellationToken ct = default)
                => Task.FromResult(Records.Count(r => r.Category == "boot.startup" && r.IsReversible && r.Status == TransactionRecordStatus.Applied));
        }

        private sealed class FakeCleanPreviewHost : ICleanPreviewHost
        {
            public bool ConfirmResult { get; set; } = true;
            public int Calls { get; private set; }
            public OperationPreview? LastPreview { get; private set; }
            public bool LastIsWarning { get; private set; }
            public string LastBadge { get; private set; } = string.Empty;
            public string LastBody { get; private set; } = string.Empty;

            public Task<bool> ShowPreviewAsync(
                OperationPreview preview,
                string title,
                string badgeText,
                string summaryBody,
                bool isWarning)
            {
                Calls++;
                LastPreview = preview;
                LastIsWarning = isWarning;
                LastBadge = badgeText;
                LastBody = summaryBody;
                return Task.FromResult(ConfirmResult);
            }
        }

        private static (CleanViewModel vm, FakeCleanOperationsAdapter clean, FakeRestorePointAdapter rp, FakeBootStartupAdapter boot, FakeCleanTransactionAdapter tx, FakeCleanPreviewHost preview)
            CreateSut(bool isPortable = false)
        {
            var clean = new FakeCleanOperationsAdapter();
            var rp = new FakeRestorePointAdapter();
            var boot = new FakeBootStartupAdapter();
            var tx = new FakeCleanTransactionAdapter();
            var preview = new FakeCleanPreviewHost();
            var vm = new CleanViewModel(
                new PreviewContractEngine(),
                clean,
                rp,
                boot,
                tx,
                preview,
                () => isPortable);
            return (vm, clean, rp, boot, tx, preview);
        }

        [Fact]
        public async Task ScanAsync_ComputesHonestTotalsAcrossRealTargets_WithoutFakeDismBytes()
        {
            var (vm, clean, _, _, _, _) = CreateSut();

            bool ok = await vm.ScanAllAsync();

            Assert.True(ok);
            Assert.Equal(1, clean.ScanCalls);
            Assert.True(vm.HasScanned);
            // 100 + 250 + 64 + 32 + 16 = 462 MB (0 MB DISM before Analyze)
            long expectedBytes = (100L + 250 + 64 + 32 + 16) * 1024 * 1024;
            Assert.Equal(expectedBytes, vm.TotalReclaimableBytes);
            Assert.Contains("462.0 MB", vm.ScanSummaryText, StringComparison.Ordinal);
            Assert.False(vm.IsDismAnalyzed);
            Assert.False(vm.CanCleanDism);
        }

        [Fact]
        public async Task CancelPreview_PerformsZeroMutationsAndLogsNothing()
        {
            var (vm, clean, _, _, tx, preview) = CreateSut();
            await vm.ScanAllAsync();
            preview.ConfirmResult = false;

            Assert.False(await vm.CleanTargetAsync(CleanTargetKind.TemporaryFiles));
            Assert.False(await vm.CleanTargetAsync(CleanTargetKind.WindowsUpdateCache));
            Assert.False(await vm.CleanTargetAsync(CleanTargetKind.BrowserCaches));
            Assert.False(await vm.CleanTargetAsync(CleanTargetKind.RecycleBin));
            Assert.False(await vm.CleanTargetAsync(CleanTargetKind.DeveloperCaches));

            Assert.Equal(5, preview.Calls);
            Assert.NotNull(preview.LastPreview?.Token?.Sha256Hash);
            Assert.Equal(64, preview.LastPreview!.Token.Sha256Hash.Length);
            Assert.Equal(0, clean.UserTempCleanCalls);
            Assert.Equal(0, clean.SystemCategoryCleanCalls);
            Assert.Equal(0, clean.BrowserCleanCalls);
            Assert.Equal(0, clean.RecycleBinEmptyCalls);
            Assert.Equal(0, clean.DevCacheCleanCalls);
            Assert.Empty(tx.Records);
        }

        [Fact]
        public async Task DismWorkflow_RequiresAnalyzeBeforeClean_AndNeverUsesResetBase()
        {
            var (vm, clean, _, _, _, preview) = CreateSut();

            // Clean blocked before Analyze
            bool earlyClean = await vm.CleanDismAsync();
            Assert.False(earlyClean);
            Assert.Equal(0, clean.DismCleanCalls);

            // Step 1: Analyze
            bool analyzed = await vm.AnalyzeDismAsync();
            Assert.True(analyzed);
            Assert.Equal(1, clean.DismAnalyzeCalls);
            Assert.Equal("/Online /Cleanup-Image /AnalyzeComponentStore", clean.LastDismArgs);
            Assert.True(vm.IsDismAnalyzed);
            Assert.True(vm.CanCleanDism);

            // Step 2: Clean via PreviewContractEngine
            bool cleaned = await vm.CleanDismAsync();
            Assert.True(cleaned);
            Assert.Equal(1, preview.Calls);
            Assert.Equal(1, clean.DismCleanCalls);
            Assert.Equal("/Online /Cleanup-Image /StartComponentCleanup", clean.LastDismArgs);
            Assert.DoesNotContain("ResetBase", clean.LastDismArgs ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(BatchActionAllowlist.CleanDismActionId, preview.LastPreview!.Items.Single().ActionId);
        }

        [Fact]
        public async Task PortableMode_FailClosedZeroUac_DisablesSystemWuDismRestoreAndMachineStartup()
        {
            var (vm, clean, rp, boot, _, preview) = CreateSut(isPortable: true);
            boot.Items.Add(new StartupEntryModel
            {
                Name = "UserApp",
                DisplayName = "User App",
                Command = @"C:\Apps\UserApp.exe",
                Source = StartupEntrySource.RegistryHkcu,
                Hive = RegistryHive.CurrentUser,
                View = RegistryView.Registry64,
                IsEnabled = true,
                TargetId = "boot|run|user|64|UserApp",
                CurrentStateValue = new StateValue.Missing()
            });
            boot.Items.Add(new StartupEntryModel
            {
                Name = "MachineApp",
                DisplayName = "Machine App",
                Command = @"C:\Program Files\MachineApp.exe",
                Source = StartupEntrySource.RegistryHklm,
                Hive = RegistryHive.LocalMachine,
                View = RegistryView.Registry64,
                IsEnabled = true,
                TargetId = "boot|run|system|64|MachineApp",
                CurrentStateValue = new StateValue.Missing()
            });
            await vm.LoadBootAndStartupAsync();

            Assert.True(vm.IsPortableMode);
            Assert.True(vm.HasPortableNotice);
            Assert.False(vm.IsRestorePointEnabled);
            Assert.False(vm.CanCreateRestorePoint);
            Assert.False(vm.CanCleanWindowsUpdate);
            Assert.False(vm.CanAnalyzeDism);
            Assert.False(vm.CanMeasureBoot);

            // Elevated operations blocked fail-closed without showing preview or invoking UAC
            Assert.False(await vm.CreateRestorePointAsync());
            Assert.False(await vm.CleanTargetAsync(CleanTargetKind.WindowsUpdateCache));
            Assert.False(await vm.AnalyzeDismAsync());
            Assert.False(await vm.CleanDismAsync());
            Assert.Equal(BootMeasureResult.Failed, await vm.MeasureBootAsync());

            var machineItem = vm.StartupEntries.Single(s => s.Name == "MachineApp");
            Assert.True(machineItem.IsDisabledInPortable);
            Assert.False(await vm.ToggleStartupEntryAsync(machineItem));

            Assert.Equal(0, rp.CreateCalls);
            Assert.Equal(0, clean.SystemCategoryCleanCalls);
            Assert.Equal(0, clean.DismAnalyzeCalls);
            Assert.Equal(0, clean.DismCleanCalls);
            Assert.Equal(0, boot.MeasureCalls);
            Assert.Equal(0, boot.ToggleCalls);
            Assert.Equal(0, preview.Calls);

            // User-scope HKCU toggle & User Temp still work with zero UAC!
            var userItem = vm.StartupEntries.Single(s => s.Name == "UserApp");
            Assert.False(userItem.IsDisabledInPortable);
            Assert.True(await vm.ToggleStartupEntryAsync(userItem));
            Assert.Equal(1, boot.ToggleCalls);
            Assert.False(boot.LastUsedAllowlistElevation);
        }

        [Fact]
        public async Task StartupToggle_RecordsExactBeforeAfterReversibleTransaction_AndRollbackRestores()
        {
            var (vm, _, _, boot, tx, preview) = CreateSut(isPortable: false);
            byte[] originalBytes = { 0x02, 0x00, 0x00, 0x00, 0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80 };
            boot.Items.Add(new StartupEntryModel
            {
                Name = "Discord",
                DisplayName = "Discord",
                Command = @"C:\Apps\Discord.exe",
                Source = StartupEntrySource.RegistryHkcu,
                Hive = RegistryHive.CurrentUser,
                View = RegistryView.Registry64,
                IsEnabled = true,
                OriginalApprovedBytes = originalBytes,
                TargetId = "boot|run|user|64|Discord",
                CurrentStateValue = new StateValue.Binary(Convert.ToBase64String(originalBytes))
            });
            boot.Items.Add(new StartupEntryModel
            {
                Name = "VendorTask",
                DisplayName = "Vendor Helper Task",
                Command = @"\Vendor\HelperTask",
                Source = StartupEntrySource.ScheduledTask,
                IsEnabled = true,
                TargetId = "boot|task|system|" + Uri.EscapeDataString(@"\Vendor\HelperTask"),
                TaskPath = @"\Vendor\HelperTask",
                CurrentStateValue = new StateValue.DWord(1)
            });
            await vm.LoadBootAndStartupAsync();

            var hkcuEntry = vm.StartupEntries.Single(s => s.Name == "Discord");
            Assert.True(await vm.ToggleStartupEntryAsync(hkcuEntry));
            Assert.False(hkcuEntry.IsEnabled);
            Assert.False(boot.LastUsedAllowlistElevation);

            var taskEntry = vm.StartupEntries.Single(s => s.Name == "VendorTask");
            Assert.True(await vm.ToggleStartupEntryAsync(taskEntry));
            Assert.False(taskEntry.IsEnabled);
            Assert.True(boot.LastUsedAllowlistElevation);
            Assert.Equal(BatchActionAllowlist.BootScheduledTaskActionId, boot.LastAllowlistActionId);

            Assert.Equal(2, tx.Records.Count);
            Assert.All(tx.Records, r => Assert.True(r.IsReversible));
            Assert.IsType<StateValue.Binary>(tx.Records[0].BeforeState);
            Assert.IsType<StateValue.Binary>(tx.Records[0].AfterState);
            Assert.NotEqual(tx.Records[0].BeforeState, tx.Records[0].AfterState);
            Assert.Equal(new StateValue.DWord(1), tx.Records[1].BeforeState);
            Assert.Equal(new StateValue.DWord(0), tx.Records[1].AfterState);
            Assert.True(vm.CanUndoStartup);

            bool restoredAll = await vm.RestoreAllStartupAsync();
            Assert.True(restoredAll);
            Assert.Equal(1, tx.RollbackAllStartupCalls);
            Assert.False(vm.CanUndoStartup);
            Assert.Equal(2, preview.Calls);
        }

        [Fact]
        public async Task HardcodedRedList_BlocksProtectedStartupEntries_WithZeroMutation()
        {
            var (vm, _, _, boot, tx, preview) = CreateSut(isPortable: false);
            boot.Items.Add(new StartupEntryModel
            {
                Name = "WinDefendTray",
                DisplayName = "Windows Defender Notification",
                Command = @"C:\Program Files\Windows Defender\MSASCuiL.exe",
                Source = StartupEntrySource.RegistryHklm,
                Hive = RegistryHive.LocalMachine,
                View = RegistryView.Registry64,
                IsEnabled = true,
                IsSystemManaged = true,
                TargetId = "boot|run|system|64|WinDefendTray",
                CurrentStateValue = new StateValue.Binary(Convert.ToBase64String(new byte[] { 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }))
            });
            boot.Items.Add(new StartupEntryModel
            {
                Name = "MsTask",
                DisplayName = "ScheduledDefrag",
                Command = @"\Microsoft\Windows\Defrag\ScheduledDefrag",
                Source = StartupEntrySource.ScheduledTask,
                TaskPath = @"\Microsoft\Windows\Defrag\ScheduledDefrag",
                IsEnabled = true,
                TargetId = @"boot|task|system|\Microsoft\Windows\Defrag\ScheduledDefrag",
                CurrentStateValue = new StateValue.DWord(1)
            });
            await vm.LoadBootAndStartupAsync();

            Assert.All(vm.StartupEntries, e => Assert.True(e.IsLockedProtected));
            foreach (var entry in vm.StartupEntries)
            {
                Assert.False(await vm.ToggleStartupEntryAsync(entry));
                Assert.True(entry.IsEnabled);
            }
            Assert.Equal(0, boot.ToggleCalls);
            Assert.Equal(0, preview.Calls);
            Assert.Empty(tx.Records);
        }

        [Fact]
        public void Navigation_SubTabSwitchesBetweenCleanerAndBoot()
        {
            var (vm, _, _, _, _, _) = CreateSut();
            Assert.Equal("Cleaner", vm.ActiveSubTab);

            vm.SelectSubTab("Boot");
            Assert.Equal("Boot", vm.ActiveSubTab);
            Assert.True(vm.IsBootSubTabActive);
            Assert.False(vm.IsCleanerSubTabActive);

            vm.SelectSubTab("Cleaner");
            Assert.Equal("Cleaner", vm.ActiveSubTab);
            Assert.True(vm.IsCleanerSubTabActive);
        }
    }
}
