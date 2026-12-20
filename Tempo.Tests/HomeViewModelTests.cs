using System;
using System.Collections.Generic;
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
    public class HomeViewModelTests
    {
        private sealed class FakeCleanupAdapter : IHomeCleanupAdapter
        {
            public int SmartCareCalls { get; private set; }
            public int TempCleanCalls { get; private set; }
            public int RecycleEmptyCalls { get; private set; }
            public bool LastPortableFlag { get; private set; }
            public OperationPreview? LastPreview { get; private set; }
            public bool ReturnReversibleRecord { get; set; }

            public Task<HomeSmartCareExecutionResult> ExecuteSmartCareAsync(
                bool isPortableMode,
                OperationPreview approvedPreview,
                CancellationToken ct = default)
            {
                SmartCareCalls++;
                LastPortableFlag = isPortableMode;
                LastPreview = approvedPreview;

                var records = ReturnReversibleRecord
                    ? new[]
                    {
                        new TransactionRecord(
                            TransactionId: Guid.NewGuid(),
                            BatchGroupId: Guid.NewGuid(),
                            TimestampUtc: DateTimeOffset.UtcNow,
                            Category: "home.smart-care",
                            TargetId: "test-reversible-target",
                            ActionId: "test.reversible",
                            DisplayTitleKey: "HomeSmartCarePreviewTitle",
                            BeforeState: new StateValue.Text("before"),
                            AfterState: new StateValue.Text("after"),
                            IsReversible: true,
                            Status: TransactionRecordStatus.Applied)
                    }
                    : Array.Empty<TransactionRecord>();

                return Task.FromResult(new HomeSmartCareExecutionResult(
                    RamFreedMb: 120.5,
                    TempFreedMb: 42.0,
                    DeletedTempFiles: 12,
                    SkippedElevatedScope: isPortableMode,
                    UsedElevation: false,
                    RecordedTransactions: records));
            }

            public Task<CleanupResult> ExecuteTempCleanAsync(
                bool isPortableMode,
                OperationPreview approvedPreview,
                CancellationToken ct = default)
            {
                TempCleanCalls++;
                LastPortableFlag = isPortableMode;
                LastPreview = approvedPreview;
                return Task.FromResult(new CleanupResult
                {
                    Success = true,
                    ActionName = "Quick Clean (Temp)",
                    ReclaimedBytes = 42L * 1024 * 1024,
                    DeletedFilesCount = 12,
                    Message = "Temp cleaned"
                });
            }

            public Task<CleanupResult> ExecuteRecycleBinEmptyAsync(
                OperationPreview approvedPreview,
                CancellationToken ct = default)
            {
                RecycleEmptyCalls++;
                LastPreview = approvedPreview;
                return Task.FromResult(new CleanupResult
                {
                    Success = true,
                    ActionName = "Empty Recycle Bin",
                    ReclaimedBytes = 10L * 1024 * 1024,
                    DeletedFilesCount = 3,
                    Message = "Recycle Bin emptied"
                });
            }
        }

        private sealed class FakeTransactionAdapter : IHomeTransactionAdapter
        {
            public List<TransactionRecord> Records { get; } = new();
            public List<Guid> RolledBackGroups { get; } = new();

            public Task RecordBatchAsync(IEnumerable<TransactionRecord> records, CancellationToken ct = default)
            {
                Records.AddRange(records);
                return Task.CompletedTask;
            }

            public Task<int> GetCountAsync(CancellationToken ct = default)
                => Task.FromResult(Records.Count);

            public Task<RollbackExecutionResult> RollbackGroupAsync(Guid batchGroupId, CancellationToken ct = default)
            {
                RolledBackGroups.Add(batchGroupId);
                return Task.FromResult(new RollbackExecutionResult(
                    RollbackOperationStatus.Succeeded,
                    RestoredCount: 1,
                    FailedCount: 0,
                    SkippedNotReversibleCount: 0,
                    SkippedAlreadyRestoredCount: 0,
                    RestoredTransactionIds: Records.Select(r => r.TransactionId).ToList(),
                    FailedTransactionIds: Array.Empty<Guid>()));
            }
        }

        private sealed class FakePreviewHost : IHomePreviewHost
        {
            public bool ConfirmResult { get; set; } = true;
            public int Calls { get; private set; }
            public OperationPreview? LastPreview { get; private set; }
            public bool LastIsWarning { get; private set; }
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
                LastBody = summaryBody;
                return Task.FromResult(ConfirmResult);
            }
        }

        private static (HomeViewModel vm, FakeCleanupAdapter cleanup, FakeTransactionAdapter tx, FakePreviewHost preview)
            CreateSut(bool isPortable = false, Action? onStartup = null, Action? onHistory = null)
        {
            var cleanup = new FakeCleanupAdapter();
            var tx = new FakeTransactionAdapter();
            var preview = new FakePreviewHost();
            var vm = new HomeViewModel(
                new PreviewContractEngine(),
                cleanup,
                tx,
                preview,
                onStartup ?? (() => { }),
                onHistory ?? (() => { }),
                () => isPortable);
            return (vm, cleanup, tx, preview);
        }

        [Fact]
        public async Task SmartCare_CancelPreview_PerformsZeroMutationsAndLogsNothing()
        {
            var (vm, cleanup, tx, preview) = CreateSut();
            preview.ConfirmResult = false;

            bool ran = await vm.RunSmartCareAsync();

            Assert.False(ran);
            Assert.Equal(1, preview.Calls);
            Assert.NotNull(preview.LastPreview?.Token?.Sha256Hash);
            Assert.Equal(64, preview.LastPreview!.Token.Sha256Hash.Length);
            Assert.Equal(0, cleanup.SmartCareCalls);
            Assert.Empty(tx.Records);
        }

        [Fact]
        public async Task SmartCare_ConfirmPreview_ExecutesAndLogsAuditRecord_NonReversibleDoesNotShowUndo()
        {
            var (vm, cleanup, tx, preview) = CreateSut();
            vm.ApplyCounters(new HomeQuickActionCounters(15 * 1024 * 1024, 5, 3, 2 * 1024 * 1024, 1, 0));

            bool ran = await vm.RunSmartCareAsync();

            Assert.True(ran);
            Assert.Equal(1, preview.Calls);
            Assert.Equal(1, cleanup.SmartCareCalls);
            Assert.Single(tx.Records);
            Assert.Equal(1, vm.HistoryTransactionCount);
            Assert.False(vm.CanUndo);
            Assert.True(vm.IsSuccess);
            Assert.False(vm.IsRunning);
            Assert.NotEmpty(vm.UndoSummaryText);
        }

        [Fact]
        public async Task SmartCare_ReversibleTransaction_RevealsUndoAndInvokesRollback()
        {
            var (vm, cleanup, tx, _) = CreateSut();
            cleanup.ReturnReversibleRecord = true;

            bool ran = await vm.RunSmartCareAsync();
            Assert.True(ran);
            Assert.True(vm.CanUndo);
            Assert.NotNull(vm.LastBatchGroupId);

            Guid groupId = vm.LastBatchGroupId!.Value;
            bool undone = await vm.UndoLastSmartCareAsync();

            Assert.True(undone);
            Assert.Contains(groupId, tx.RolledBackGroups);
            Assert.False(vm.CanUndo);
        }

        [Fact]
        public async Task SmartCare_PortableMode_SkipsElevatedScopeAndSurfacesNotice()
        {
            var (vm, cleanup, _, preview) = CreateSut(isPortable: true);

            Assert.True(vm.HasPortableNotice);
            Assert.NotEmpty(vm.PortableNoticeText);

            bool ran = await vm.RunSmartCareAsync();

            Assert.True(ran);
            Assert.True(cleanup.LastPortableFlag);
            Assert.Contains("Portable", preview.LastBody, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task RecycleBin_RequiresWarningPreview_BeforeEmptying()
        {
            var (vm, cleanup, _, preview) = CreateSut();
            vm.ApplyCounters(new HomeQuickActionCounters(0, 0, 2, 1024 * 1024, 4, 1));
            preview.ConfirmResult = false;

            bool cancelled = await vm.RunEmptyRecycleBinAsync();
            Assert.False(cancelled);
            Assert.True(preview.LastIsWarning);
            Assert.Equal(0, cleanup.RecycleEmptyCalls);

            preview.ConfirmResult = true;
            bool emptied = await vm.RunEmptyRecycleBinAsync();
            Assert.True(emptied);
            Assert.Equal(1, cleanup.RecycleEmptyCalls);
        }

        [Fact]
        public void ApplyTelemetry_FormatsHonestLoadAndFallbackWithoutFakeTemperature()
        {
            var (vm, _, _, _) = CreateSut();

            vm.ApplyTelemetry(new HomeTelemetrySnapshot(
                CpuPercent: 20,
                CpuTempC: null,
                CpuClockGhz: 3.45f,
                RamTotalGb: 16,
                RamUsedGb: 8,
                RamFreeGb: 8,
                RamPercent: 50,
                StorageFreeGb: 120.5,
                StorageTotalGb: 512.0,
                StorageUsedPercent: 76.5));

            Assert.Equal(35, vm.LoadPercent);
            Assert.Equal("35%", vm.LoadPercentText);
            Assert.Equal("Optimal", vm.LoadSeverity);
            Assert.DoesNotContain("°C", vm.CpuSecondaryText, StringComparison.Ordinal);
            Assert.Contains("3.45 GHz", vm.CpuSecondaryText, StringComparison.Ordinal);
            Assert.Contains("120.5 GB", vm.StorageFreeSummaryText, StringComparison.Ordinal);
            Assert.Contains("512.0 GB", vm.StorageFreeSummaryText, StringComparison.Ordinal);

            vm.ApplyTelemetry(new HomeTelemetrySnapshot(90, 78, 4.10f, 16, 14, 2, 87.5));
            Assert.Equal("High", vm.LoadSeverity);
            Assert.Contains("78°C", vm.CpuSecondaryText, StringComparison.Ordinal);
        }

        [Fact]
        public void QuickActionNavigationCallbacks_InvokeTargets()
        {
            bool startupHit = false;
            bool historyHit = false;
            var (vm, _, _, _) = CreateSut(
                onStartup: () => startupHit = true,
                onHistory: () => historyHit = true);

            vm.NavigateToStartup();
            vm.NavigateToHistory();

            Assert.True(startupHit);
            Assert.True(historyHit);
        }
    }
}
