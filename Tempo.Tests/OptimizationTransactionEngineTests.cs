using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;
using Xunit;

namespace Tempo.Tests
{
    public class OptimizationTransactionEngineTests : IDisposable
    {
        private readonly string _root;
        private readonly string _ledgerPath;

        public OptimizationTransactionEngineTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "tempo-tx-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _ledgerPath = Path.Combine(_root, "restore-ledger.json");
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        private sealed class FakeRollbackHandler : ITransactionRollbackHandler
        {
            public string ActionId { get; }
            public List<(Guid TransactionId, string TargetId)> Calls { get; } = new();
            public Func<TransactionRecord, RollbackStepResult>? OnRollback { get; set; }

            public FakeRollbackHandler(string actionId) => ActionId = actionId;

            public Task<RollbackStepResult> RollbackAsync(TransactionRecord record, CancellationToken ct = default)
            {
                Calls.Add((record.TransactionId, record.TargetId));
                if (OnRollback != null)
                    return Task.FromResult(OnRollback(record));
                return Task.FromResult(new RollbackStepResult(true));
            }
        }

        private static TransactionRecord MakeRecord(
            Guid? txId = null,
            Guid? groupId = null,
            DateTimeOffset? timestamp = null,
            string category = "Services",
            string targetId = "DiagTrack",
            string actionId = BatchActionAllowlist.ServiceStartupTypeActionId,
            string titleKey = "TxServiceManual",
            StateValue? before = null,
            StateValue? after = null,
            bool isReversible = true)
            => new(
                txId ?? Guid.NewGuid(),
                groupId ?? Guid.NewGuid(),
                timestamp ?? DateTimeOffset.UtcNow,
                category,
                targetId,
                actionId,
                titleKey,
                before ?? new StateValue.Text("automatic"),
                after ?? new StateValue.Text("manual"),
                isReversible,
                TransactionRecordStatus.Applied);

        [Fact]
        public async Task RecordAndReload_PersistsAtomicallyAndListsReverseChronological()
        {
            var t0 = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
            var engine = new OptimizationTransactionEngine(_ledgerPath);

            var r1 = MakeRecord(timestamp: t0, targetId: "First");
            var groupId = Guid.NewGuid();
            var r2 = MakeRecord(groupId: groupId, timestamp: t0.AddMinutes(1), targetId: "BatchA");
            var r3 = MakeRecord(groupId: groupId, timestamp: t0.AddMinutes(1), targetId: "BatchB");

            await engine.RecordAsync(r1);
            await engine.RecordBatchAsync(new[] { r2, r3 });

            Assert.True(File.Exists(_ledgerPath));
            Assert.Empty(Directory.GetFiles(_root, "*.tmp"));

            // Reload into a brand-new engine instance from disk
            var reloaded = new OptimizationTransactionEngine(_ledgerPath);
            var history = await reloaded.GetHistoryAsync();

            Assert.Equal(3, history.Count);
            Assert.Equal("BatchB", history[0].TargetId);
            Assert.Equal("BatchA", history[1].TargetId);
            Assert.Equal("First", history[2].TargetId);
            Assert.Equal(new StateValue.Text("automatic"), history[0].BeforeState);
            Assert.Equal(new StateValue.Text("manual"), history[0].AfterState);
        }

        [Fact]
        public async Task Load_QuarantinesCorruptLedgerInsteadOfCrashing()
        {
            await File.WriteAllTextAsync(_ledgerPath, "{ invalid json ::: truncated !!!");

            var engine = new OptimizationTransactionEngine(_ledgerPath);
            var history = await engine.GetHistoryAsync();

            Assert.Empty(history);
            Assert.True(engine.LastLoadDiagnostics.WasCorruptQuarantined);
            Assert.NotNull(engine.LastLoadDiagnostics.QuarantinedFilePath);
            Assert.True(File.Exists(engine.LastLoadDiagnostics.QuarantinedFilePath));
            Assert.False(File.Exists(_ledgerPath));

            // Engine continues working normally after quarantine
            var rec = MakeRecord(targetId: "RecoveredTarget");
            await engine.RecordAsync(rec);
            var after = await engine.GetHistoryAsync();
            Assert.Single(after);
            Assert.Equal("RecoveredTarget", after[0].TargetId);
        }

        [Fact]
        public async Task Load_QuarantinesUnsupportedSchemaVersion()
        {
            await File.WriteAllTextAsync(_ledgerPath, "{\"schemaVersion\":999,\"records\":[]}");

            var engine = new OptimizationTransactionEngine(_ledgerPath);
            var history = await engine.GetHistoryAsync();

            Assert.Empty(history);
            Assert.True(engine.LastLoadDiagnostics.WasCorruptQuarantined);
        }

        [Fact]
        public async Task RollbackAsync_SingleEntry_RestoresAndEnforcesIdempotentReRollback()
        {
            var t0 = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var handler = new FakeRollbackHandler(BatchActionAllowlist.ServiceStartupTypeActionId);
            var engine = new OptimizationTransactionEngine(
                _ledgerPath,
                new[] { handler },
                () => t0.AddMinutes(5));

            var rec = MakeRecord(timestamp: t0, targetId: "DiagTrack");
            await engine.RecordAsync(rec);

            var first = await engine.RollbackAsync(rec.TransactionId);
            Assert.Equal(RollbackOperationStatus.Succeeded, first.Status);
            Assert.Equal(1, first.RestoredCount);
            Assert.Equal(0, first.FailedCount);
            Assert.Single(handler.Calls);

            // Second rollback of same transaction is idempotent and must NOT invoke handler again
            var second = await engine.RollbackAsync(rec.TransactionId);
            Assert.Equal(RollbackOperationStatus.AlreadyRestored, second.Status);
            Assert.Equal(0, second.RestoredCount);
            Assert.Equal(1, second.SkippedAlreadyRestoredCount);
            Assert.Single(handler.Calls);

            // Verify persisted Restored state & RestoredAtUtc
            var reloaded = new OptimizationTransactionEngine(_ledgerPath);
            var active = await reloaded.GetActiveHistoryAsync();
            var restored = await reloaded.GetRestoredHistoryAsync();
            Assert.Empty(active);
            Assert.Single(restored);
            Assert.Equal(TransactionRecordStatus.Restored, restored[0].Status);
            Assert.Equal(t0.AddMinutes(5), restored[0].RestoredAtUtc);
        }

        [Fact]
        public async Task RollbackGroupAsync_ExecutesStrictlyInReverseOrder()
        {
            var t0 = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var handler = new FakeRollbackHandler(BatchActionAllowlist.ServiceStartupTypeActionId);
            var engine = new OptimizationTransactionEngine(_ledgerPath, new[] { handler }, () => t0.AddMinutes(10));

            Guid groupA = Guid.NewGuid();
            Guid groupB = Guid.NewGuid();

            var a1 = MakeRecord(groupId: groupA, timestamp: t0, targetId: "A1");
            var a2 = MakeRecord(groupId: groupA, timestamp: t0, targetId: "A2");
            var a3 = MakeRecord(groupId: groupA, timestamp: t0, targetId: "A3");
            var b1 = MakeRecord(groupId: groupB, timestamp: t0.AddMinutes(1), targetId: "B1");

            await engine.RecordBatchAsync(new[] { a1, a2, a3 });
            await engine.RecordAsync(b1);

            var outcome = await engine.RollbackGroupAsync(groupA);

            Assert.Equal(RollbackOperationStatus.Succeeded, outcome.Status);
            Assert.Equal(3, outcome.RestoredCount);
            Assert.Equal(new[] { "A3", "A2", "A1" }, handler.Calls.Select(c => c.TargetId).ToArray());

            // Group B remains Applied
            var active = await engine.GetActiveHistoryAsync();
            Assert.Single(active);
            Assert.Equal("B1", active[0].TargetId);
        }

        [Fact]
        public async Task RollbackAllAsync_ExecutesInReverseOrderAndSkipsIrreversibleAndAlreadyRestored()
        {
            var t0 = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var handler = new FakeRollbackHandler(BatchActionAllowlist.ServiceStartupTypeActionId);
            var engine = new OptimizationTransactionEngine(_ledgerPath, new[] { handler }, () => t0.AddMinutes(10));

            var r1 = MakeRecord(timestamp: t0, targetId: "First");
            var r2Irreversible = MakeRecord(timestamp: t0.AddMinutes(1), targetId: "TempPurge",
                actionId: BatchActionAllowlist.CleanSystemPurgeActionId, isReversible: false);
            var r3 = MakeRecord(timestamp: t0.AddMinutes(2), targetId: "Second");
            var r4 = MakeRecord(timestamp: t0.AddMinutes(3), targetId: "Third");

            await engine.RecordBatchAsync(new[] { r1, r2Irreversible, r3, r4 });

            // Pre-restore r3 individually
            await engine.RollbackAsync(r3.TransactionId);
            handler.Calls.Clear();

            var all = await engine.RollbackAllAsync();

            Assert.Equal(RollbackOperationStatus.Succeeded, all.Status);
            Assert.Equal(2, all.RestoredCount);
            Assert.Equal(1, all.SkippedAlreadyRestoredCount);
            Assert.Equal(1, all.SkippedNotReversibleCount);
            Assert.Equal(new[] { "Third", "First" }, handler.Calls.Select(c => c.TargetId).ToArray());
        }

        [Fact]
        public async Task RollbackGroupAsync_PartialFailure_UpdatesLedgerAccuratelyAndAllowsRetry()
        {
            var t0 = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            bool failSecond = true;
            var handler = new FakeRollbackHandler(BatchActionAllowlist.ServiceStartupTypeActionId)
            {
                OnRollback = rec =>
                {
                    if (failSecond && rec.TargetId == "S2")
                        return new RollbackStepResult(false, "Access denied");
                    return new RollbackStepResult(true);
                }
            };

            var engine = new OptimizationTransactionEngine(_ledgerPath, new[] { handler }, () => t0.AddMinutes(5));
            Guid groupId = Guid.NewGuid();
            var s1 = MakeRecord(groupId: groupId, timestamp: t0, targetId: "S1");
            var s2 = MakeRecord(groupId: groupId, timestamp: t0, targetId: "S2");
            var s3 = MakeRecord(groupId: groupId, timestamp: t0, targetId: "S3");
            await engine.RecordBatchAsync(new[] { s1, s2, s3 });

            var partial = await engine.RollbackGroupAsync(groupId);
            Assert.Equal(RollbackOperationStatus.PartiallySucceeded, partial.Status);
            Assert.Equal(2, partial.RestoredCount);
            Assert.Equal(1, partial.FailedCount);
            Assert.Equal(new[] { "S3", "S2", "S1" }, handler.Calls.Select(c => c.TargetId).ToArray());

            var reloaded = new OptimizationTransactionEngine(_ledgerPath, new[] { handler }, () => t0.AddMinutes(6));
            var records = (await reloaded.GetHistoryAsync()).ToDictionary(r => r.TargetId);
            Assert.Equal(TransactionRecordStatus.Restored, records["S3"].Status);
            Assert.Equal(TransactionRecordStatus.RestoreFailed, records["S2"].Status);
            Assert.Equal("Access denied", records["S2"].ErrorMessage);
            Assert.Equal(TransactionRecordStatus.Restored, records["S1"].Status);

            // Retry group after transient failure clears: ONLY S2 executes!
            handler.Calls.Clear();
            failSecond = false;
            var retry = await reloaded.RollbackGroupAsync(groupId);
            Assert.Equal(RollbackOperationStatus.Succeeded, retry.Status);
            Assert.Equal(1, retry.RestoredCount);
            Assert.Equal(2, retry.SkippedAlreadyRestoredCount);
            Assert.Single(handler.Calls);
            Assert.Equal("S2", handler.Calls[0].TargetId);
        }
    }
}
