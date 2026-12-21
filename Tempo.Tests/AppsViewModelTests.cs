using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;
using Tempo.Services.Safety;
using Tempo.ViewModels;
using Xunit;

namespace Tempo.Tests
{
    public class AppsViewModelTests
    {
        private sealed class FakePreviewHost : IAppsPreviewHost
        {
            public bool ConfirmResult { get; set; } = true;
            public int Calls { get; private set; }
            public string? LastTitle { get; private set; }
            public string? LastBadge { get; private set; }
            public string? LastBody { get; private set; }
            public OperationPreview? LastPreview { get; private set; }
            public bool LastIsWarning { get; private set; }

            public Task<bool> ConfirmPreviewAsync(
                string title,
                string badgeText,
                string summaryBody,
                OperationPreview preview,
                bool isWarning,
                CancellationToken ct = default)
            {
                Calls++;
                LastTitle = title;
                LastBadge = badgeText;
                LastBody = summaryBody;
                LastPreview = preview;
                LastIsWarning = isWarning;
                return Task.FromResult(ConfirmResult);
            }
        }

        private sealed class FakeRunningAppsAdapter : IRunningAppsAdapter
        {
            public List<RunningAppSnapshot> Apps { get; set; } = new();
            public List<IReadOnlyList<ProcessIdentity>> CloseCalls { get; } = new();

            public Task<IReadOnlyList<RunningAppSnapshot>> GetRunningAppsAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<RunningAppSnapshot>>(Apps.ToList());

            public Task<(bool Succeeded, double FreedMb, string Message)> CloseAppsGracefullyAsync(
                IReadOnlyList<ProcessIdentity> instances,
                CancellationToken ct = default)
            {
                CloseCalls.Add(instances.ToList());
                double freed = Apps
                    .Where(a => a.Instances.Any(i => instances.Any(x => x.Pid == i.Pid)))
                    .Sum(a => a.RamMb);
                return Task.FromResult((true, freed, $"Closed {instances.Count} instance(s)"));
            }
        }

        private sealed class FakeGamingSleepAdapter : IGamingSleepAdapter
        {
            public Guid BalancedGuid { get; } = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e");
            public Guid HighPerfGuid { get; } = Guid.Parse("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
            public Guid CurrentPlanGuid { get; set; } = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e");
            public List<Guid> SetPlanCalls { get; } = new();
            public List<ProcessIdentity> SleepCalls { get; } = new();
            public List<(ProcessIdentity Identity, ProcessPriorityClass OriginalPriority)> WakeCalls { get; } = new();
            public ProcessPriorityClass DefaultPriority { get; set; } = ProcessPriorityClass.Normal;

            public Guid GetActivePowerPlanGuid() => CurrentPlanGuid;
            public Guid? FindHighPerformancePlanGuid() => HighPerfGuid;

            public bool SetPowerPlan(Guid schemeGuid)
            {
                SetPlanCalls.Add(schemeGuid);
                CurrentPlanGuid = schemeGuid;
                return true;
            }

            public (bool Succeeded, ProcessPriorityClass OriginalPriority, string? Error) SleepProcess(ProcessIdentity identity)
            {
                SleepCalls.Add(identity);
                return (true, DefaultPriority, null);
            }

            public (bool Succeeded, string? Error) WakeProcess(ProcessIdentity identity, ProcessPriorityClass originalPriority)
            {
                WakeCalls.Add((identity, originalPriority));
                return (true, null);
            }
        }

        private sealed class FakeWinGetAdapter : IWinGetAdapter
        {
            public bool IsAvailable { get; set; } = true;
            public string? UnavailableReason { get; set; }
            public List<WinGetPackageUpdate> Updates { get; set; } = new();
            public List<string> UpgradeCalls { get; } = new();
            public int CheckCalls { get; private set; }

            public Task<(bool Available, string? Reason)> CheckAvailabilityAsync(CancellationToken ct = default)
                => Task.FromResult((IsAvailable, UnavailableReason));

            public Task<IReadOnlyList<WinGetPackageUpdate>> GetAvailableUpdatesAsync(CancellationToken ct = default)
            {
                CheckCalls++;
                return Task.FromResult<IReadOnlyList<WinGetPackageUpdate>>(Updates.ToList());
            }

            public Task<(bool Succeeded, string Message)> UpgradePackageAsync(string packageId, CancellationToken ct = default)
            {
                if (!WinGetService.IsValidPackageId(packageId))
                    return Task.FromResult((false, "Invalid package ID"));
                UpgradeCalls.Add(packageId);
                return Task.FromResult((true, $"Updated {packageId}"));
            }
        }

        private sealed class FakeTransactionAdapter : IAppsTransactionAdapter
        {
            public List<TransactionRecord> Records { get; } = new();
            public List<Guid> Rollbacks { get; } = new();

            public Task RecordAsync(TransactionRecord record, CancellationToken ct = default)
            {
                Records.Add(record);
                return Task.CompletedTask;
            }

            public Task<IReadOnlyList<TransactionRecord>> GetHistoryAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<TransactionRecord>>(Records.ToList());

            public Task<RollbackExecutionResult> RollbackAsync(Guid transactionId, CancellationToken ct = default)
            {
                Rollbacks.Add(transactionId);
                return Task.FromResult(new RollbackExecutionResult(
                    RollbackOperationStatus.Succeeded, 1, 0, 0, 0, new[] { transactionId }, Array.Empty<Guid>()));
            }
        }

        private static RunningAppSnapshot MakeApp(string name, string procName, double ramMb, int pid, bool hasWindow = true, string path = @"C:\Apps\app.exe")
        {
            var identity = new ProcessIdentity(pid, DateTime.UtcNow.AddMinutes(-10), path, procName, 1);
            return new RunningAppSnapshot(
                AppKey: procName.ToLowerInvariant(),
                DisplayName: name,
                MainProcessName: procName,
                RamMb: ramMb,
                InstanceCount: 1,
                HasActiveWindow: hasWindow,
                Instances: new[] { identity },
                AssociatedProcesses: new[] { procName });
        }

        private static (AppsViewModel Vm, FakeRunningAppsAdapter Running, FakeGamingSleepAdapter Gaming, FakeWinGetAdapter WinGet, FakeTransactionAdapter Tx, FakePreviewHost Preview) CreateSut()
        {
            var running = new FakeRunningAppsAdapter();
            var gaming = new FakeGamingSleepAdapter();
            var winget = new FakeWinGetAdapter();
            var tx = new FakeTransactionAdapter();
            var preview = new FakePreviewHost();
            var vm = new AppsViewModel(running, gaming, winget, tx, preview, new PreviewContractEngine());
            return (vm, running, gaming, winget, tx, preview);
        }

        [Fact]
        public async Task RefreshRunningApps_FormatsRamSummaryAndFiltersBySearch()
        {
            var (vm, running, _, _, _, _) = CreateSut();
            running.Apps = new List<RunningAppSnapshot>
            {
                MakeApp("Google Chrome", "chrome", 1536.0, 1001, true, @"C:\Program Files\Google\Chrome\Application\chrome.exe"),
                MakeApp("Spotify", "spotify", 512.0, 1002, false, @"C:\Users\Test\AppData\Roaming\Spotify\Spotify.exe")
            };

            await vm.RefreshRunningAppsAsync();

            Assert.Equal(2, vm.RunningApps.Count);
            Assert.Contains("2", vm.SummaryText);
            Assert.Contains("2.00 GB", vm.SummaryText);
            Assert.Equal("1.50 GB", vm.RunningApps[0].RamFormatted);
            Assert.Equal("512 MB", vm.RunningApps[1].RamFormatted);

            vm.SearchQuery = "spot";
            Assert.Single(vm.RunningApps);
            Assert.Equal("Spotify", vm.RunningApps[0].DisplayName);

            vm.SearchQuery = "";
            Assert.Equal(2, vm.RunningApps.Count);
        }

        [Fact]
        public async Task EndApp_WhenPreviewCancelled_DoesNotCloseAnyProcess()
        {
            var (vm, running, _, _, _, preview) = CreateSut();
            running.Apps = new List<RunningAppSnapshot>
            {
                MakeApp("Notepad", "notepad", 64.0, 2001, true, @"C:\Windows\System32\notepad.exe")
            };
            await vm.RefreshRunningAppsAsync();

            preview.ConfirmResult = false;
            var result = await vm.EndAppAsync(vm.RunningApps[0]);

            Assert.False(result);
            Assert.Equal(1, preview.Calls);
            Assert.NotNull(preview.LastPreview);
            Assert.Equal(SafetyBadgeLevel.RequiresConfirmation, preview.LastPreview!.HighestSafetyBadge);
            Assert.Equal(64, preview.LastPreview.Token.Sha256Hash.Length);
            Assert.Contains("unsaved", preview.LastBody!, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(running.CloseCalls);
        }

        [Theory]
        [InlineData("Tempo")]
        [InlineData("Tempo.ElevatedHelper")]
        [InlineData("csrss")]
        [InlineData("lsass")]
        [InlineData("wininit")]
        [InlineData("services")]
        [InlineData("smss")]
        [InlineData("svchost")]
        [InlineData("dwm")]
        [InlineData("explorer")]
        [InlineData("MsMpEng")]
        [InlineData("SecurityHealthService")]
        public async Task EndApp_ProtectedProcess_IsRejectedFailClosed(string protectedName)
        {
            var (vm, running, _, _, _, preview) = CreateSut();
            var item = new RunningAppItemModel(MakeApp(protectedName, protectedName, 128.0, 3001, false, @"C:\Temp\" + protectedName + ".exe"));

            var result = await vm.EndAppAsync(item);

            Assert.False(result);
            Assert.Equal(0, preview.Calls);
            Assert.Empty(running.CloseCalls);
            Assert.True(item.IsProtected);
        }

        [Fact]
        public async Task GamingMode_PreviewCancelMakesZeroChanges()
        {
            var (vm, running, gaming, _, tx, preview) = CreateSut();
            running.Apps = new List<RunningAppSnapshot>
            {
                MakeApp("Discord", "discord", 400.0, 4001, false, @"C:\Users\Test\Discord.exe")
            };
            await vm.RefreshRunningAppsAsync();
            vm.SleepApps[0].IsSelectedForGaming = true;

            preview.ConfirmResult = false;
            await vm.ToggleGamingModeAsync();

            Assert.False(vm.IsGamingModeActive);
            Assert.Equal(1, preview.Calls);
            Assert.Empty(gaming.SetPlanCalls);
            Assert.Empty(gaming.SleepCalls);
            Assert.Empty(tx.Records);
        }

        [Fact]
        public async Task GamingMode_EnableAndDisable_SwitchesPlanSleepsRecordsReversibleAndRestoresAll()
        {
            var (vm, running, gaming, _, tx, preview) = CreateSut();
            running.Apps = new List<RunningAppSnapshot>
            {
                MakeApp("Discord", "discord", 400.0, 4001, false, @"C:\Users\Test\Discord.exe"),
                MakeApp("Spotify", "spotify", 250.0, 4002, false, @"C:\Users\Test\Spotify.exe")
            };
            await vm.RefreshRunningAppsAsync();
            vm.SleepApps.First(s => s.MainProcessName == "discord").IsSelectedForGaming = true;
            vm.SleepApps.First(s => s.MainProcessName == "spotify").IsSelectedForGaming = false;

            preview.ConfirmResult = true;
            await vm.ToggleGamingModeAsync();

            Assert.True(vm.IsGamingModeActive);
            Assert.Equal(gaming.HighPerfGuid, gaming.CurrentPlanGuid);
            Assert.Single(gaming.SleepCalls);
            Assert.Equal(4001, gaming.SleepCalls[0].Pid);
            Assert.Single(tx.Records);
            Assert.Equal("apps.gaming", tx.Records[0].Category);
            Assert.True(tx.Records[0].IsReversible);

            // Disable Gaming Mode -> restores prior plan & wakes slept app
            await vm.ToggleGamingModeAsync();

            Assert.False(vm.IsGamingModeActive);
            Assert.Equal(gaming.BalancedGuid, gaming.CurrentPlanGuid);
            Assert.Single(gaming.WakeCalls);
            Assert.Equal(4001, gaming.WakeCalls[0].Identity.Pid);
        }

        [Fact]
        public async Task SleepApp_ProtectedProcess_CannotBeSlept()
        {
            var (vm, _, gaming, _, _, _) = CreateSut();
            var protectedItem = new SleepAppItemModel(MakeApp("explorer", "explorer", 200.0, 5001, true, @"C:\Windows\explorer.exe"));

            var slept = await vm.SleepAppAsync(protectedItem);

            Assert.False(slept);
            Assert.True(protectedItem.IsProtected);
            Assert.Empty(gaming.SleepCalls);
        }

        [Fact]
        public async Task WakeAndRestoreOnExit_RestoresOriginalPriorityAndPowerPlan()
        {
            var (vm, running, gaming, _, _, preview) = CreateSut();
            gaming.DefaultPriority = ProcessPriorityClass.AboveNormal;
            running.Apps = new List<RunningAppSnapshot>
            {
                MakeApp("Chrome", "chrome", 800.0, 6001, true, @"C:\Apps\chrome.exe"),
                MakeApp("Slack", "slack", 350.0, 6002, false, @"C:\Apps\slack.exe")
            };
            await vm.RefreshRunningAppsAsync();

            await vm.SleepAppAsync(vm.SleepApps[0]);
            Assert.True(vm.SleepApps[0].IsSleeping);
            await vm.WakeAppAsync(vm.SleepApps[0]);
            Assert.False(vm.SleepApps[0].IsSleeping);
            Assert.Single(gaming.WakeCalls);
            Assert.Equal(ProcessPriorityClass.AboveNormal, gaming.WakeCalls[0].OriginalPriority);

            // Enable gaming with Slack selected, then call RestoreOnExit (simulating Window_Closed)
            vm.SleepApps.First(s => s.MainProcessName == "slack").IsSelectedForGaming = true;
            preview.ConfirmResult = true;
            await vm.ToggleGamingModeAsync();
            Assert.True(vm.IsGamingModeActive);
            Assert.Equal(1, vm.ActiveSleepCount);

            vm.RestoreOnExit();

            Assert.False(vm.IsGamingModeActive);
            Assert.Equal(0, vm.ActiveSleepCount);
            Assert.Equal(gaming.BalancedGuid, gaming.CurrentPlanGuid);
            Assert.Equal(2, gaming.WakeCalls.Count);
        }

        [Fact]
        public async Task WinGet_WhenUnavailable_SetsGracefulUnavailableState()
        {
            var (vm, _, _, winget, _, _) = CreateSut();
            winget.IsAvailable = false;
            winget.UnavailableReason = "winget.exe not found";

            await vm.CheckWinGetUpdatesAsync();

            Assert.False(vm.IsWinGetAvailable);
            Assert.Empty(vm.WinGetUpdates);
            Assert.Equal(0, winget.CheckCalls);
        }

        [Theory]
        [InlineData("Valid.App-1_2+3")]
        [InlineData("Microsoft.VisualStudioCode")]
        [InlineData("7zip.7zip")]
        public void WinGetService_IsValidPackageId_AcceptsSafeIds(string id)
            => Assert.True(WinGetService.IsValidPackageId(id));

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("pkg;calc.exe")]
        [InlineData("pkg && whoami")]
        [InlineData("--force")]
        [InlineData("pkg --silent")]
        [InlineData("../evil")]
        [InlineData("pkg\"quoted")]
        [InlineData("pkg|pipe")]
        public void WinGetService_IsValidPackageId_RejectsInjection(string id)
            => Assert.False(WinGetService.IsValidPackageId(id));

        [Fact]
        public async Task WinGet_UpdatePreviewCancel_RunsZeroInstalls_AndConfirmedRecordsNonReversibleAudit()
        {
            var (vm, _, _, winget, tx, preview) = CreateSut();
            winget.Updates = new List<WinGetPackageUpdate>
            {
                new("Visual Studio Code", "Microsoft.VisualStudioCode", "1.95.0", "1.96.2"),
                new("Bad Package", "bad;whoami", "1.0", "2.0")
            };

            await vm.CheckWinGetUpdatesAsync();

            // Injection package must be filtered out fail-closed
            Assert.Single(vm.WinGetUpdates);
            Assert.Equal("Microsoft.VisualStudioCode", vm.WinGetUpdates[0].PackageId);
            vm.WinGetUpdates[0].IsSelected = true;

            // Cancel preview -> 0 installs
            preview.ConfirmResult = false;
            await vm.UpdateSelectedWinGetAsync();
            Assert.Empty(winget.UpgradeCalls);
            Assert.Empty(tx.Records);
            Assert.Contains("UAC", preview.LastBody!, StringComparison.OrdinalIgnoreCase);

            // Confirm preview -> installs + audit record IsReversible == false
            preview.ConfirmResult = true;
            await vm.UpdateSelectedWinGetAsync();
            Assert.Single(winget.UpgradeCalls);
            Assert.Equal("Microsoft.VisualStudioCode", winget.UpgradeCalls[0]);
            Assert.Single(tx.Records);
            Assert.Equal("apps.winget", tx.Records[0].Category);
            Assert.False(tx.Records[0].IsReversible);
        }

        [Fact]
        public void MainShellViewModel_SelectAppsSubTab_NormalizesValues()
        {
            var shell = new MainShellViewModel();
            Assert.Equal("Running", shell.ActiveAppsSubTab);

            shell.SelectAppsSubTab("Gaming");
            Assert.Equal("Gaming", shell.ActiveAppsSubTab);

            shell.SelectAppsSubTab("WinGet");
            Assert.Equal("WinGet", shell.ActiveAppsSubTab);

            shell.SelectAppsSubTab("Unknown");
            Assert.Equal("Running", shell.ActiveAppsSubTab);
        }
    }
}
