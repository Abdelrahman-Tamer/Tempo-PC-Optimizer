using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services.Optimization.Transactions;
using Xunit;

namespace Tempo.Tests
{
    public class TransactionEngineTests : IDisposable
    {
        private readonly string _root;
        private readonly string _mutexName;

        public TransactionEngineTests()
        {
            _root = Path.Combine(Path.GetTempPath(),
                "tempo-tx-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _mutexName = "Local\\Tempo.TxTests." + Guid.NewGuid().ToString("N");
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        private sealed class FakeRestorePoints : IRestorePointService
        {
            private readonly RestorePointOutcome _outcome;
            internal int EndCalls;
            internal FakeRestorePoints(RestorePointStatus status)
                => _outcome = new RestorePointOutcome(status,
                    status == RestorePointStatus.CreatedOrRecent ? 42 : null);
            public RestorePointOutcome TryBegin(string description) => _outcome;
            public void TryEnd(long sequenceNumber) => EndCalls++;
        }

        /// <summary>Fake restorer over an in-memory state file: restoring
        /// writes Before back, Missing deletes the key. Idempotent.</summary>
        private sealed class FakeRestorer : IStateRestorer
        {
            internal Dictionary<string, StateValue> State { get; }
                = new Dictionary<string, StateValue>();
            internal int Calls;
            internal bool FailNext;

            public string ActionId => "test.value";

            public Task<RestoreEntryResult> RestoreAsync(
                StateChangeEntry entry, CancellationToken ct)
            {
                Calls++;
                if (FailNext)
                {
                    FailNext = false;
                    return Task.FromResult(new RestoreEntryResult(false, "boom"));
                }
                if (entry.BeforeState is StateValue.Missing)
                    State.Remove(entry.TargetId);
                else
                    State[entry.TargetId] = entry.BeforeState;
                return Task.FromResult(new RestoreEntryResult(true));
            }
        }

        private OptimizationTransactionEngine Engine(
            FakeRestorer? restorer = null,
            RestorePointStatus rp = RestorePointStatus.SkippedNotElevated)
            => new OptimizationTransactionEngine(
                restorer == null ? null : new IStateRestorer[] { restorer },
                new FakeRestorePoints(rp), _root, _mutexName);

        private static TransactionRequest Request()
            => new TransactionRequest("TxStatusCommitted", null, "slice-1-test");

        private static StateChangeEntry Entry(string target, StateValue before,
            bool reversible = true)
            => new StateChangeEntry("test.value", target, before, null,
                reversible, DateTimeOffset.UtcNow);

        [Fact]
        public async Task RoundTrip_RollbackRestoresBeforeAndMissingDeletes()
        {
            var restorer = new FakeRestorer();
            restorer.State["a"] = new StateValue.Text("original");
            var engine = Engine(restorer);

            Guid id;
            await using (var scope = await engine.BeginAsync(Request()))
            {
                id = scope.TransactionId;
                await scope.RecordAsync(Entry("a", new StateValue.Text("original")));
                await scope.RecordAsync(Entry("b", new StateValue.Missing()));
                restorer.State["a"] = new StateValue.Text("changed");
                restorer.State["b"] = new StateValue.DWord(7);
                await scope.MarkAppliedAsync("test.value", "a", new StateValue.Text("changed"));
                await scope.MarkAppliedAsync("test.value", "b", new StateValue.DWord(7));
                Assert.Equal(TransactionStatus.Committed, await scope.CommitAsync());
            }

            var result = await engine.RollbackAsync(id);
            Assert.Equal(TransactionStatus.RolledBack, result.Status);
            Assert.Equal(2, result.RestoredCount);
            Assert.Equal(new StateValue.Text("original"), restorer.State["a"]);
            Assert.False(restorer.State.ContainsKey("b"));
        }

        [Fact]
        public async Task WriteAhead_RecordPersistedBeforeCommit()
        {
            var engine = Engine(new FakeRestorer());
            await using var scope = await engine.BeginAsync(Request());
            await scope.RecordAsync(Entry("a", new StateValue.Binary("AAEC")));
            var loaded = await engine.GetAsync(scope.TransactionId);
            Assert.NotNull(loaded);
            Assert.Equal(TransactionStatus.Pending, loaded!.Status);
            Assert.Single(loaded.Entries);
            Assert.Equal(new StateValue.Binary("AAEC"), loaded.Entries[0].BeforeState);
        }

        [Fact]
        public async Task PartialFailure_StopsAndMarksNotAttempted_NoAutoRollback()
        {
            var restorer = new FakeRestorer();
            var engine = Engine(restorer);
            Guid id;
            await using (var scope = await engine.BeginAsync(Request()))
            {
                id = scope.TransactionId;
                for (int i = 1; i <= 6; i++)
                    await scope.RecordAsync(Entry("t" + i, new StateValue.DWord((uint)i)));
                for (int i = 1; i <= 3; i++)
                    await scope.MarkAppliedAsync("test.value", "t" + i, new StateValue.DWord(99));
                await scope.MarkFailedAsync("test.value", "t4", "denied");
                Assert.Equal(TransactionStatus.PartiallyApplied, await scope.CommitAsync());
            }
            var tx = await engine.GetAsync(id);
            Assert.NotNull(tx);
            Assert.Equal(EntryStepStatus.NotAttempted, tx!.Entries[4].StepStatus);
            Assert.Equal(EntryStepStatus.NotAttempted, tx.Entries[5].StepStatus);
            Assert.Equal(0, restorer.Calls);
        }

        [Fact]
        public async Task Rollback_IsIdempotentAndResumesAfterFailure()
        {
            var restorer = new FakeRestorer();
            var engine = Engine(restorer);
            Guid id;
            await using (var scope = await engine.BeginAsync(Request()))
            {
                id = scope.TransactionId;
                await scope.RecordAsync(Entry("a", new StateValue.Text("before")));
                await scope.MarkAppliedAsync("test.value", "a", new StateValue.Text("after"));
                await scope.CommitAsync();
            }

            restorer.FailNext = true;
            var first = await engine.RollbackAsync(id);
            Assert.Equal(TransactionStatus.RollbackFailed, first.Status);

            var second = await engine.RollbackAsync(id);
            Assert.Equal(TransactionStatus.RolledBack, second.Status);
            int callsAfterSuccess = restorer.Calls;

            var third = await engine.RollbackAsync(id);
            Assert.Equal(TransactionStatus.RolledBack, third.Status);
            Assert.Equal(callsAfterSuccess, restorer.Calls);
        }

        [Fact]
        public async Task NonReversibleEntry_IsDocumentedOnly()
        {
            var restorer = new FakeRestorer();
            var engine = Engine(restorer);
            Guid id;
            await using (var scope = await engine.BeginAsync(Request()))
            {
                id = scope.TransactionId;
                await scope.RecordAsync(Entry("deleted-file",
                    new StateValue.Text("1234 bytes"), reversible: false));
                await scope.MarkAppliedAsync("test.value", "deleted-file",
                    new StateValue.Missing());
                await scope.CommitAsync();
            }
            var result = await engine.RollbackAsync(id);
            Assert.Equal(TransactionStatus.RolledBack, result.Status);
            Assert.Equal(1, result.SkippedCount);
            Assert.Equal(0, restorer.Calls);
        }

        [Fact]
        public async Task DuplicateEntry_InSameTransaction_IsRejected()
        {
            var engine = Engine(new FakeRestorer());
            await using var scope = await engine.BeginAsync(Request());
            await scope.RecordAsync(Entry("a", new StateValue.Text("x")));
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => scope.RecordAsync(Entry("a", new StateValue.Text("y"))));
        }

        [Fact]
        public async Task SingleActive_SecondBeginRejected()
        {
            var engine = Engine(new FakeRestorer());
            await using var scope = await engine.BeginAsync(Request());
            var other = Engine(new FakeRestorer());
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => other.BeginAsync(Request()));
        }

        [Fact]
        public async Task CrashRecovery_PendingFromDeadSessionBecomesInterrupted()
        {
            var engine = Engine(new FakeRestorer());
            Guid id;
            var scope = await engine.BeginAsync(Request());
            id = scope.TransactionId;
            await scope.RecordAsync(Entry("a", new StateValue.Text("before")));
            await scope.DisposeAsync();

            var restarted = Engine(new FakeRestorer());
            int recovered = await restarted.RecoverInterruptedAsync();
            Assert.Equal(1, recovered);
            var tx = await restarted.GetAsync(id);
            Assert.Equal(TransactionStatus.Interrupted, tx!.Status);

            // Gate is not locked forever: a new transaction can begin.
            await using var next = await restarted.BeginAsync(Request());
            Assert.Equal(TransactionStatus.Committed, await next.CommitAsync());
        }

        [Fact]
        public async Task CrashRecovery_AppliedEntriesBecomePartiallyApplied()
        {
            var engine = Engine(new FakeRestorer());
            Guid id;
            var scope = await engine.BeginAsync(Request());
            id = scope.TransactionId;
            await scope.RecordAsync(Entry("a", new StateValue.Text("before")));
            await scope.MarkAppliedAsync("test.value", "a", new StateValue.Text("after"));
            await scope.DisposeAsync();

            var restarted = Engine(new FakeRestorer());
            await restarted.RecoverInterruptedAsync();
            var tx = await restarted.GetAsync(id);
            Assert.Equal(TransactionStatus.PartiallyApplied, tx!.Status);
        }

        [Fact]
        public void AbandonedMutex_IsTreatedAsAcquired()
        {
            string name = "Local\\Tempo.TxTests.Abandon." + Guid.NewGuid().ToString("N");
            var acquired = new ManualResetEventSlim(false);
            var thread = new Thread(() =>
            {
                var mutex = new Mutex(initiallyOwned: false, name);
                mutex.WaitOne();
                acquired.Set();
                // Exit without releasing: mutex becomes abandoned.
            });
            thread.Start();
            acquired.Wait();
            thread.Join();

            using var gate = NamedMutexGate.TryAcquire(name, TimeSpan.FromSeconds(5));
            Assert.NotNull(gate);
            Assert.True(gate!.WasAbandoned);
        }

        [Fact]
        public async Task TamperedLedger_IsQuarantinedNotExecuted()
        {
            var engine = Engine(new FakeRestorer());
            Guid id;
            await using (var scope = await engine.BeginAsync(Request()))
            {
                id = scope.TransactionId;
                await scope.RecordAsync(Entry("a", new StateValue.Text("before")));
                await scope.CommitAsync();
            }
            string dir = Path.Combine(_root, "Tempo", "transactions");
            string file = Directory.GetFiles(dir, "tx-*.json").Single();
            string json = File.ReadAllText(file).Replace("before", "hacked");
            File.WriteAllText(file, json);

            var list = await engine.ListAsync();
            Assert.Single(list);
            Assert.Equal(TransactionStatus.Corrupt, list[0].Status);
            Assert.Empty(Directory.GetFiles(dir, "tx-*.json"));
            Assert.Single(Directory.GetFiles(dir, "*.corrupt-*"));
        }

        [Fact]
        public async Task AtomicStore_LeavesBackupAndIgnoresTmp()
        {
            var engine = Engine(new FakeRestorer());
            await using (var scope = await engine.BeginAsync(Request()))
            {
                await scope.RecordAsync(Entry("a", new StateValue.Text("before")));
                await scope.CommitAsync();
            }
            string dir = Path.Combine(_root, "Tempo", "transactions");
            Assert.Single(Directory.GetFiles(dir, "tx-*.json"));
            Assert.Single(Directory.GetFiles(dir, "tx-*.json.bak"));
            File.WriteAllText(Path.Combine(dir, "tx-dead.json.tmp-123"), "{broken");
            var list = await engine.ListAsync();
            Assert.Single(list);
        }

        [Theory]
        [InlineData(RestorePointStatus.CreatedOrRecent)]
        [InlineData(RestorePointStatus.SkippedNotElevated)]
        [InlineData(RestorePointStatus.SkippedDisabled)]
        [InlineData(RestorePointStatus.Failed)]
        public async Task RestorePointOutcome_IsRecordedAndNeverBlocks(
            RestorePointStatus status)
        {
            var engine = Engine(new FakeRestorer(), status);
            await using var scope = await engine.BeginAsync(Request());
            Assert.Equal(status, scope.RestorePoint.Status);
            Assert.Equal(TransactionStatus.Committed, await scope.CommitAsync());
            var tx = await engine.GetAsync(scope.TransactionId);
            Assert.Equal(status, tx!.RestorePoint.Status);
        }

        [Fact]
        public async Task Retention_PrunesOnlyClosedBeyondLimit()
        {
            var engine = Engine(new FakeRestorer());
            for (int i = 0; i < JsonTransactionStore.RetentionLimit + 3; i++)
            {
                await using var scope = await engine.BeginAsync(Request());
                await scope.CommitAsync();
            }
            var list = await engine.ListAsync();
            Assert.Equal(JsonTransactionStore.RetentionLimit, list.Count);
            Assert.All(list, t => Assert.Equal(TransactionStatus.Committed, t.Status));
        }

        [Fact]
        public async Task MissingRestorer_RollbackFailsHonestly()
        {
            var engine = Engine(restorer: null);
            Guid id;
            await using (var scope = await engine.BeginAsync(Request()))
            {
                id = scope.TransactionId;
                await scope.RecordAsync(Entry("a", new StateValue.Text("before")));
                await scope.MarkAppliedAsync("test.value", "a", new StateValue.Text("after"));
                await scope.CommitAsync();
            }
            var result = await engine.RollbackAsync(id);
            Assert.Equal(TransactionStatus.RollbackFailed, result.Status);
            Assert.Equal(1, result.FailedCount);
        }
    }
}
