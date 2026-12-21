using System;
using System.Collections.Generic;
using System.IO;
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
    public class DebloatAndHistoryTests : IDisposable
    {
        private readonly string _tempDir;

        public DebloatAndHistoryTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "tempo-t8-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        private sealed class FakePreviewHost : ITunePreviewHost
        {
            public bool ConfirmResult { get; set; } = true;
            public int Calls { get; private set; }
            public string? LastTitle { get; private set; }
            public string? LastBadge { get; private set; }
            public string? LastSummary { get; private set; }
            public string? LastTokenHash { get; private set; }
            public OperationPreview? LastPreview { get; private set; }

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
                LastSummary = summaryBody;
                LastPreview = preview;
                LastTokenHash = preview.Token.Sha256Hash;
                return Task.FromResult(ConfirmResult);
            }
        }

        private sealed class FakeAppxAdapter : IAppxDebloatAdapter
        {
            public List<InstalledAppxPackage> Installed { get; } = new();
            public List<string> RemovedFullNames { get; } = new();
            public bool RemoveSucceeds { get; set; } = true;

            public Task<IReadOnlyList<InstalledAppxPackage>> GetInstalledPackagesAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<InstalledAppxPackage>>(Installed.ToList());

            public Task<AppxRemovalResult> RemoveCurrentUserPackageAsync(string packageFullName, CancellationToken ct = default)
            {
                if (!RemoveSucceeds)
                    return Task.FromResult(new AppxRemovalResult(false, "Simulated removal error."));
                RemovedFullNames.Add(packageFullName);
                Installed.RemoveAll(p => string.Equals(p.PackageFullName, packageFullName, StringComparison.OrdinalIgnoreCase));
                return Task.FromResult(new AppxRemovalResult(true));
            }
        }

        private sealed class FakeRollbackHandler : ITransactionRollbackHandler
        {
            public string ActionId { get; }
            public List<Guid> RolledBackIds { get; } = new();
            public List<string> RolledBackTargets { get; } = new();
            public bool Succeeds { get; set; } = true;

            public FakeRollbackHandler(string actionId) => ActionId = actionId;

            public Task<RollbackStepResult> RollbackAsync(TransactionRecord record, CancellationToken ct = default)
            {
                RolledBackIds.Add(record.TransactionId);
                RolledBackTargets.Add(record.TargetId);
                return Task.FromResult(new RollbackStepResult(Succeeds, Succeeds ? null : "Simulated failure"));
            }
        }

        private OptimizationTransactionEngine CreateEngine(params ITransactionRollbackHandler[] handlers)
        {
            string ledgerPath = Path.Combine(_tempDir, "ledger-" + Guid.NewGuid().ToString("N") + ".json");
            return new OptimizationTransactionEngine(ledgerPath, handlers);
        }

        private DebloatAndHistoryViewModel CreateVm(
            FakeAppxAdapter appx,
            OptimizationTransactionEngine engine,
            FakePreviewHost previewHost,
            bool isPortable = false,
            List<(string Msg, bool IsWarn)>? toasts = null,
            Action<int>? onHistoryChanged = null)
        {
            return new DebloatAndHistoryViewModel(
                appx,
                new PreviewContractEngine(),
                new OptimizationEngineHistoryAdapter(engine),
                previewHost,
                isPortableProvider: () => isPortable,
                toastCallback: (msg, warn) => toasts?.Add((msg, warn)),
                onHistoryCountChanged: onHistoryChanged);
        }

        [Fact]
        public void Allowlist_AllEntriesPassHardcodedRedList()
        {
            Assert.True(DebloaterCatalog.Allowlist.Count >= 10);
            foreach (var entry in DebloaterCatalog.Allowlist)
            {
                Assert.True(HardcodedRedList.ValidateTarget(RedListTargetKind.Debloat, entry.PackageName).IsAllowed,
                    $"Allowlisted package {entry.PackageName} must pass HardcodedRedList.");
                Assert.True(HardcodedRedList.ValidateTarget(RedListTargetKind.Debloat, entry.PackageFamilyName).IsAllowed,
                    $"Allowlisted family {entry.PackageFamilyName} must pass HardcodedRedList.");
                Assert.True(DebloaterCatalog.IsAllowedPackage(entry.PackageFamilyName));
                Assert.True(DebloaterCatalog.IsAllowedPackage(entry.PackageName));
                Assert.False(string.IsNullOrWhiteSpace(entry.ReinstallReference));
            }
        }

        [Theory]
        [InlineData("Microsoft.WindowsStore")]
        [InlineData("Microsoft.WindowsStore_8wekyb3d8bbwe")]
        [InlineData("Microsoft.StorePurchaseApp")]
        [InlineData("Microsoft.DesktopAppInstaller")]
        [InlineData("Microsoft.DesktopAppInstaller_8wekyb3d8bbwe")]
        [InlineData("Microsoft.SecHealthUI")]
        [InlineData("Microsoft.WindowsDefender")]
        [InlineData("Microsoft.MicrosoftEdge")]
        [InlineData("Microsoft.Edge")]
        [InlineData("Microsoft.WindowsTerminal")]
        [InlineData("Microsoft.WindowsCalculator")]
        [InlineData("Microsoft.Paint")]
        [InlineData("Microsoft.WindowsNotepad")]
        [InlineData("Microsoft.Windows.Photos")]
        [InlineData("Microsoft.ScreenSketch")]
        [InlineData("Microsoft.WindowsCamera")]
        [InlineData("Microsoft.UI.Xaml.2.8")]
        [InlineData("Microsoft.VCLibs.140.00")]
        [InlineData("Microsoft.HEIFImageExtension")]
        [InlineData("MicrosoftWindows.Client.CBS")]
        [InlineData("windows.immersivecontrolpanel")]
        [InlineData("Contoso.UnknownApp")]
        [InlineData("Microsoft.*")]
        [InlineData("")]
        public void Allowlist_RejectsProtectedAndUnknownPackages_FailClosed(string packageName)
        {
            Assert.False(DebloaterCatalog.IsAllowedPackage(packageName));
            Assert.False(DebloaterCatalog.IsExactPackageFullNameSafe(packageName + "_1.0.0.0_x64__8wekyb3d8bbwe"));
            Assert.Throws<InvalidOperationException>(() =>
                DebloaterService.BuildRemoveCommandArguments(packageName + "_1.0.0.0_x64__8wekyb3d8bbwe"));
        }

        [Fact]
        public void BuildRemoveCommand_CurrentUserOnly_ZeroAllUsers_ZeroWildcard()
        {
            string fullName = "Microsoft.BingNews_4.55.12345.0_x64__8wekyb3d8bbwe";
            string args = DebloaterService.BuildRemoveCommandArguments(fullName);

            Assert.Contains("Remove-AppxPackage", args, StringComparison.Ordinal);
            Assert.Contains(fullName, args, StringComparison.Ordinal);
            Assert.DoesNotContain("-AllUsers", args, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("*", args, StringComparison.Ordinal);
            Assert.DoesNotContain("runas", args, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task DebloatLoad_ShowsOnlyAllowlistedInstalledPackages()
        {
            var appx = new FakeAppxAdapter();
            appx.Installed.Add(new InstalledAppxPackage("Microsoft.WindowsStore", "Microsoft.WindowsStore_8wekyb3d8bbwe", "Microsoft.WindowsStore_22401.1401.0.0_x64__8wekyb3d8bbwe"));
            appx.Installed.Add(new InstalledAppxPackage("Microsoft.BingNews", "Microsoft.BingNews_8wekyb3d8bbwe", "Microsoft.BingNews_4.55.12345.0_x64__8wekyb3d8bbwe"));
            appx.Installed.Add(new InstalledAppxPackage("Contoso.Custom", "Contoso.Custom_abc123", "Contoso.Custom_1.0.0.0_x64__abc123"));

            using var engine = CreateEngine();
            var vm = CreateVm(appx, engine, new FakePreviewHost());
            await vm.LoadDebloatAsync();

            Assert.Single(vm.DebloatItems);
            Assert.Equal("Microsoft.BingNews", vm.DebloatItems[0].PackageName);
            Assert.False(vm.IsDebloatEmpty);
        }

        [Fact]
        public async Task DebloatRemove_CancelPreview_PerformsZeroRemovalAndZeroAuditLog()
        {
            var appx = new FakeAppxAdapter();
            appx.Installed.Add(new InstalledAppxPackage("Microsoft.BingNews", "Microsoft.BingNews_8wekyb3d8bbwe", "Microsoft.BingNews_4.55.12345.0_x64__8wekyb3d8bbwe"));
            var previewHost = new FakePreviewHost { ConfirmResult = false };
            using var engine = CreateEngine();
            var vm = CreateVm(appx, engine, previewHost);

            await vm.LoadDebloatAsync();
            vm.ToggleDebloatSelection("Microsoft.BingNews_8wekyb3d8bbwe", true);
            bool removed = await vm.RemoveSelectedDebloatAsync();

            Assert.False(removed);
            Assert.Equal(1, previewHost.Calls);
            Assert.NotNull(previewHost.LastTokenHash);
            Assert.Equal(64, previewHost.LastTokenHash!.Length);
            Assert.Empty(appx.RemovedFullNames);
            Assert.Empty(await engine.GetHistoryAsync());
        }

        [Fact]
        public async Task DebloatRemove_Confirmed_RemovesCurrentUserAndLogsNonReversibleAudit()
        {
            string fullName = "Microsoft.BingWeather_4.53.52331.0_x64__8wekyb3d8bbwe";
            var appx = new FakeAppxAdapter();
            appx.Installed.Add(new InstalledAppxPackage("Microsoft.BingWeather", "Microsoft.BingWeather_8wekyb3d8bbwe", fullName));
            var previewHost = new FakePreviewHost { ConfirmResult = true };
            int lastCount = -1;
            using var engine = CreateEngine();
            var vm = CreateVm(appx, engine, previewHost, onHistoryChanged: c => lastCount = c);

            await vm.LoadDebloatAsync();
            vm.ToggleDebloatSelection("Microsoft.BingWeather_8wekyb3d8bbwe", true);
            bool removed = await vm.RemoveSelectedDebloatAsync();

            Assert.True(removed);
            Assert.Single(appx.RemovedFullNames);
            Assert.Equal(fullName, appx.RemovedFullNames[0]);
            Assert.Contains("Store", previewHost.LastSummary ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            var history = await engine.GetHistoryAsync();
            Assert.Single(history);
            Assert.Equal("tune.debloat", history[0].Category);
            Assert.False(history[0].IsReversible);
            Assert.Equal(fullName, history[0].Metadata?["packageFullName"]);
            Assert.False(string.IsNullOrWhiteSpace(history[0].Metadata?["reinstallReference"]));
            Assert.Equal(1, lastCount);
            Assert.True(vm.IsDebloatEmpty);
        }

        [Fact]
        public async Task History_OrdersNewestFirst_AndFiltersByChips()
        {
            var t1 = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
            var t2 = t1.AddMinutes(5);
            var t3 = t1.AddMinutes(10);

            var userHandler = new FakeRollbackHandler(TuneConstants.PrivacyHkcuActionId);
            using var engine = CreateEngine(userHandler);

            var recOldReversible = new TransactionRecord(
                Guid.NewGuid(), Guid.NewGuid(), t1, "tune.privacy", "advertising-id-off",
                TuneConstants.PrivacyHkcuActionId, "Advertising ID",
                new StateValue.Text("1"), new StateValue.Text("0"), true, TransactionRecordStatus.Applied);
            var recMiddleRestored = new TransactionRecord(
                Guid.NewGuid(), Guid.NewGuid(), t2, "tune.profiles", "active-powerplan",
                TuneConstants.PowerPlanActionId, "Power Plan",
                new StateValue.Text("balanced"), new StateValue.Text("high"), true, TransactionRecordStatus.Restored,
                RestoredAtUtc: t2.AddMinutes(1));
            var recNewestAudit = new TransactionRecord(
                Guid.NewGuid(), Guid.NewGuid(), t3, DebloaterCatalog.Category, "Microsoft.BingNews",
                DebloaterCatalog.ActionId, "Microsoft News",
                new StateValue.Text("Installed"), new StateValue.Missing(), false, TransactionRecordStatus.Applied);

            await engine.RecordBatchAsync(new[] { recOldReversible, recMiddleRestored, recNewestAudit });

            var vm = CreateVm(new FakeAppxAdapter(), engine, new FakePreviewHost());
            await vm.LoadHistoryAsync();

            Assert.Equal(3, vm.AllHistoryItems.Count);
            Assert.Equal(recNewestAudit.TransactionId, vm.AllHistoryItems[0].Record.TransactionId);
            Assert.Equal(recMiddleRestored.TransactionId, vm.AllHistoryItems[1].Record.TransactionId);
            Assert.Equal(recOldReversible.TransactionId, vm.AllHistoryItems[2].Record.TransactionId);

            Assert.Equal(HistoryDisplayStatus.AuditOnly, vm.AllHistoryItems[0].DisplayStatus);
            Assert.Equal(HistoryDisplayStatus.Restored, vm.AllHistoryItems[1].DisplayStatus);
            Assert.Equal(HistoryDisplayStatus.Applied, vm.AllHistoryItems[2].DisplayStatus);

            vm.SetHistoryFilter(HistoryFilterChip.Reversible);
            Assert.Single(vm.HistoryItems);
            Assert.Equal(recOldReversible.TransactionId, vm.HistoryItems[0].Record.TransactionId);

            vm.SetHistoryFilter(HistoryFilterChip.Restored);
            Assert.Single(vm.HistoryItems);
            Assert.Equal(recMiddleRestored.TransactionId, vm.HistoryItems[0].Record.TransactionId);

            vm.SetHistoryFilter(HistoryFilterChip.All);
            Assert.Equal(3, vm.HistoryItems.Count);
        }

        [Fact]
        public async Task History_SingleRestore_RequiresPreviewAndUpdatesStateAndCounter()
        {
            var userHandler = new FakeRollbackHandler(TuneConstants.PrivacyHkcuActionId);
            using var engine = CreateEngine(userHandler);

            var rec = new TransactionRecord(
                Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "tune.privacy", "advertising-id-off",
                TuneConstants.PrivacyHkcuActionId, "Advertising ID",
                new StateValue.Text("1"), new StateValue.Text("0"), true, TransactionRecordStatus.Applied);
            await engine.RecordAsync(rec);

            var previewHost = new FakePreviewHost { ConfirmResult = false };
            int lastCount = -1;
            var vm = CreateVm(new FakeAppxAdapter(), engine, previewHost, onHistoryChanged: c => lastCount = c);
            await vm.LoadHistoryAsync();

            // Cancel preview -> no rollback
            Assert.False(await vm.RestoreSingleHistoryAsync(rec.TransactionId));
            Assert.Empty(userHandler.RolledBackIds);

            // Confirm preview -> rollback executed
            previewHost.ConfirmResult = true;
            Assert.True(await vm.RestoreSingleHistoryAsync(rec.TransactionId));
            Assert.Single(userHandler.RolledBackIds);
            Assert.Equal(rec.TransactionId, userHandler.RolledBackIds[0]);
            Assert.Equal(TransactionRecordStatus.Restored, vm.AllHistoryItems[0].Record.Status);
            Assert.Equal(1, lastCount);
        }

        [Fact]
        public async Task History_RestoreAll_ReverseChronological_SkipsMachineScopeInPortable_ZeroUac()
        {
            var t1 = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
            var t2 = t1.AddMinutes(2);
            var t3 = t1.AddMinutes(4);

            var userHandler = new FakeRollbackHandler(TuneConstants.PrivacyHkcuActionId);
            var powerHandler = new FakeRollbackHandler(TuneConstants.PowerPlanActionId);
            var machineHandler = new FakeRollbackHandler(BatchActionAllowlist.ServiceStartupTypeActionId);
            using var engine = CreateEngine(userHandler, powerHandler, machineHandler);

            var recUserOld = new TransactionRecord(
                Guid.NewGuid(), Guid.NewGuid(), t1, "tune.privacy", "advertising-id-off",
                TuneConstants.PrivacyHkcuActionId, "Advertising ID",
                new StateValue.Text("1"), new StateValue.Text("0"), true, TransactionRecordStatus.Applied);
            var recMachineMid = new TransactionRecord(
                Guid.NewGuid(), Guid.NewGuid(), t2, "tune.services", "Spooler",
                BatchActionAllowlist.ServiceStartupTypeActionId, "Print Spooler",
                new StateValue.Text("automatic"), new StateValue.Text("manual"), true, TransactionRecordStatus.Applied);
            var recUserNew = new TransactionRecord(
                Guid.NewGuid(), Guid.NewGuid(), t3, "tune.profiles", "active-powerplan",
                TuneConstants.PowerPlanActionId, "Power Plan",
                new StateValue.Text("balanced"), new StateValue.Text("high"), true, TransactionRecordStatus.Applied);

            await engine.RecordBatchAsync(new[] { recUserOld, recMachineMid, recUserNew });

            var toasts = new List<(string Msg, bool IsWarn)>();
            var previewHost = new FakePreviewHost { ConfirmResult = true };
            var vm = CreateVm(new FakeAppxAdapter(), engine, previewHost, isPortable: true, toasts: toasts);
            await vm.LoadHistoryAsync();

            var machineVm = vm.AllHistoryItems.Single(i => i.Record.TransactionId == recMachineMid.TransactionId);
            Assert.Equal(HistoryDisplayStatus.AdminRequiredPortable, machineVm.DisplayStatus);
            Assert.False(machineVm.CanRestore);
            Assert.Equal(2, vm.EligibleRestoreAllCount);
            Assert.Equal(1, vm.SkippedPortableCount);

            int restored = await vm.RestoreAllHistoryAsync();

            Assert.Equal(2, restored);
            Assert.Empty(machineHandler.RolledBackIds); // Zero UAC / zero machine rollback in Portable
            Assert.Single(powerHandler.RolledBackIds);
            Assert.Single(userHandler.RolledBackIds);
            Assert.Contains(toasts, t => t.Msg.Contains("Portable", StringComparison.OrdinalIgnoreCase) || t.Msg.Contains("admin", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void ViewModels_ContainZeroConfigureAwaitFalse()
        {
            string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
            string vmFile = Path.Combine(repoRoot, "ViewModels", "DebloatAndHistoryViewModel.cs");
            if (File.Exists(vmFile))
            {
                string content = File.ReadAllText(vmFile);
                Assert.DoesNotContain("ConfigureAwait(false)", content, StringComparison.Ordinal);
            }
        }
    }
}
