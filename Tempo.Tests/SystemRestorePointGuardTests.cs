using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;
using Tempo.Services.Safety;
using Xunit;

namespace Tempo.Tests
{
    public class SystemRestorePointGuardTests : IDisposable
    {
        private readonly string _root;
        private readonly string _ledgerPath;

        public SystemRestorePointGuardTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "tempo-rp-guard-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _ledgerPath = Path.Combine(_root, "restore-ledger.json");
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        private sealed class TrackingLauncher : IBatchProcessLauncher
        {
            public int LaunchCount { get; private set; }

            public Task<BatchProcessResult> LaunchAsync(
                IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
            {
                LaunchCount++;
                return Task.FromResult(new BatchProcessResult(false, false, 0, null));
            }
        }

        private static RuntimeModeInfo InstalledTrustedMode()
        {
            string appDir = @"C:\Program Files\Tempo PC Optimizer";
            var trust = new HelperTrustVerdict(
                true,
                HelperTrustFailureReason.None,
                null,
                Path.Combine(appDir, "Tempo.ElevatedHelper.exe"));
            return new RuntimeModeInfo(
                RuntimeMode.Installed,
                IsInstalled: true,
                IsPortable: false,
                CanElevate: true,
                AppDirectory: appDir,
                BlockReason: null,
                HelperTrust: trust);
        }

        [Fact]
        public async Task PortableMode_BlocksFailClosedWithoutCreatingPlanOrTriggeringUac()
        {
            string portableExe = Path.Combine(_root, "Tempo.exe");
            var guard = new SystemRestorePointGuard(portableExe);

            var planResult = guard.PrepareRestorePointPlan(Guid.NewGuid());
            Assert.Equal(RestorePointGuardStatus.SkippedPortable, planResult.Status);
            Assert.Null(planResult.Plan);
            Assert.True(planResult.RuntimeMode.IsPortable);
            Assert.False(planResult.RuntimeMode.CanElevate);
            Assert.False(string.IsNullOrWhiteSpace(planResult.BlockReason));

            var launcher = new TrackingLauncher();
            var client = new BatchElevationClient(_root, launcher, exePathOverride: portableExe);
            using var ledger = new OptimizationTransactionEngine(_ledgerPath);

            var execResult = await guard.ExecuteAndRecordAsync(client, ledger, Guid.NewGuid());
            Assert.Equal(RestorePointGuardStatus.SkippedPortable, execResult.GuardStatus);
            Assert.Equal(0, launcher.LaunchCount);
            Assert.Empty(await ledger.GetHistoryAsync());
        }

        [Fact]
        public void InstalledUntrustedMode_ReturnsBlockedWithoutPlan()
        {
            string appDir = @"C:\Program Files\Tempo PC Optimizer";
            var untrusted = new RuntimeModeInfo(
                RuntimeMode.Installed,
                IsInstalled: true,
                IsPortable: false,
                CanElevate: false,
                AppDirectory: appDir,
                BlockReason: "Helper signature is untrusted.",
                HelperTrust: new HelperTrustVerdict(false, HelperTrustFailureReason.SignatureInvalidOrMissing, "Helper signature is untrusted.", null));

            var guard = new SystemRestorePointGuard(() => untrusted);
            var planResult = guard.PrepareRestorePointPlan(Guid.NewGuid());

            Assert.Equal(RestorePointGuardStatus.Blocked, planResult.Status);
            Assert.Null(planResult.Plan);
            Assert.Equal("Helper signature is untrusted.", planResult.BlockReason);
        }

        [Fact]
        public void InstalledTrustedMode_PreparesValidAllowlistedRestorePointBatchPlan()
        {
            var now = new DateTimeOffset(2026, 12, 20, 14, 0, 0, TimeSpan.Zero);
            var guard = new SystemRestorePointGuard(InstalledTrustedMode, () => now);
            Guid txId = Guid.NewGuid();

            var result = guard.PrepareRestorePointPlan(txId, "TxBeforeOptimization");

            Assert.Equal(RestorePointGuardStatus.Ready, result.Status);
            Assert.NotNull(result.Plan);
            Assert.Equal(txId, result.Plan!.TransactionId);
            Assert.Equal(now, result.Plan.CreatedUtc);
            Assert.False(result.Plan.RequestRestorePoint);
            Assert.Single(result.Plan.Steps);

            var step = result.Plan.Steps[0];
            Assert.Equal(BatchActionAllowlist.RestorePointActionId, step.ActionId);
            Assert.Equal(BatchActionAllowlist.RestorePointTargetId, step.TargetId);
            Assert.IsType<StateValue.Missing>(step.ExpectedBefore);
            Assert.Empty(step.Parameters);

            // Must validate cleanly against the locked 8-action allowlist
            Assert.True(BatchActionAllowlist.ValidatePlan(result.Plan, out string error), error);
            Assert.Equal(8, BatchActionAllowlist.ProductionActionIds.Count);
        }

        [Fact]
        public async Task RecordOutcomeAsync_PersistsCreatedRestorePointMetadataInLedger()
        {
            var now = new DateTimeOffset(2026, 12, 20, 14, 30, 0, TimeSpan.Zero);
            var guard = new SystemRestorePointGuard(InstalledTrustedMode, () => now);
            using var ledger = new OptimizationTransactionEngine(_ledgerPath, clock: () => now);

            Guid txId = Guid.NewGuid();
            Guid groupId = Guid.NewGuid();
            var outcome = new RestorePointOutcome(
                RestorePointStatus.CreatedOrRecent,
                SequenceNumber: 42,
                Warning: "Windows may reuse a restore point from the last 24 hours.");

            var recorded = await guard.RecordOutcomeAsync(
                ledger, txId, groupId, "TxBeforeOptimization", outcome);

            Assert.True(recorded.Recorded);
            Assert.NotNull(recorded.Record);
            Assert.Equal(BatchActionAllowlist.RestorePointActionId, recorded.Record!.ActionId);
            Assert.Equal(BatchActionAllowlist.RestorePointTargetId, recorded.Record.TargetId);
            Assert.False(recorded.Record.IsReversible);
            Assert.Equal("42", recorded.Record.Metadata!["sequenceNumber"]);
            Assert.Equal("CreatedOrRecent", recorded.Record.Metadata["restorePointStatus"]);

            var history = await ledger.GetHistoryAsync();
            Assert.Single(history);
            Assert.Equal(txId, history[0].TransactionId);

            // Skipped/failed outcomes are not falsely recorded as created restore points
            var skipped = await guard.RecordOutcomeAsync(
                ledger,
                Guid.NewGuid(),
                groupId,
                "TxSkipped",
                new RestorePointOutcome(RestorePointStatus.SkippedDisabled, Warning: "Disabled"));
            Assert.False(skipped.Recorded);
            Assert.Single(await ledger.GetHistoryAsync());
        }
    }
}
