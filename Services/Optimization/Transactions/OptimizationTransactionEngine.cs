using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace Tempo.Services.Optimization.Transactions
{
    /// <summary>
    /// Cross-process single-active-transaction gate on a named Mutex.
    /// The mutex is acquired and released on a dedicated owner thread
    /// because Mutex release must happen on the acquiring thread while
    /// async continuations move between threads. An abandoned mutex
    /// (previous owner crashed) is treated as acquired and flagged so
    /// crash recovery runs.
    /// </summary>
    internal sealed class NamedMutexGate : IDisposable
    {
        private readonly Thread _owner;
        private bool _disposed;

        internal bool WasAbandoned { get; private set; }

        private NamedMutexGate(Thread owner) => _owner = owner;

        internal static NamedMutexGate? TryAcquire(string name, TimeSpan timeout)
        {
            var acquired = new ManualResetEventSlim(false);
            bool got = false;
            bool abandoned = false;
            var release = new ManualResetEventSlim(false);

            var thread = new Thread(() =>
            {
                using var mutex = new Mutex(initiallyOwned: false, name);
                try
                {
                    got = mutex.WaitOne(timeout);
                }
                catch (AbandonedMutexException)
                {
                    got = true;
                    abandoned = true;
                }
                acquired.Set();
                if (!got)
                    return;
                release.Wait();
                try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
            })
            {
                IsBackground = true,
                Name = "Tempo.TransactionGate"
            };
            thread.Start();
            acquired.Wait();
            acquired.Dispose();
            if (!got)
            {
                thread.Join();
                release.Dispose();
                return null;
            }
            var gate = new NamedMutexGate(thread)
            {
                WasAbandoned = abandoned
            };
            gate._releaseSignal = release;
            return gate;
        }

        private ManualResetEventSlim? _releaseSignal;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _releaseSignal?.Set();
            _owner.Join(TimeSpan.FromSeconds(5));
            _releaseSignal?.Dispose();
        }
    }

    public sealed class OptimizationTransactionEngine : IOptimizationTransactionEngine
    {
        private readonly JsonTransactionStore _store;
        private readonly IRestorePointService _restorePoints;
        private readonly IReadOnlyDictionary<string, IStateRestorer> _restorers;
        private readonly string _mutexName;
        private readonly SemaphoreSlim _storeLock = new SemaphoreSlim(1, 1);
        private readonly Guid _sessionId = Guid.NewGuid();
        private NamedMutexGate? _activeGate;

        public OptimizationTransactionEngine(
            IEnumerable<IStateRestorer>? restorers = null,
            IRestorePointService? restorePoints = null,
            string? rootOverride = null,
            string? mutexNameOverride = null)
        {
            _store = new JsonTransactionStore(rootOverride);
            _restorePoints = restorePoints ?? new SystemRestorePointService();
            _restorers = (restorers ?? Enumerable.Empty<IStateRestorer>())
                .ToDictionary(r => r.ActionId, StringComparer.Ordinal);
            _mutexName = mutexNameOverride ?? DefaultMutexName();
        }

        private static string DefaultMutexName()
        {
            string sid = WindowsIdentity.GetCurrent().User?.Value ?? "unknown";
            return "Local\\Tempo.Transactions." + sid;
        }

        public async Task<ITransactionScope> BeginAsync(
            TransactionRequest request, CancellationToken ct = default)
        {
            var gate = NamedMutexGate.TryAcquire(_mutexName, TimeSpan.FromSeconds(2));
            if (gate == null)
                throw new InvalidOperationException(
                    "Another optimization transaction is already active.");
            _activeGate = gate;
            RestorePointOutcome? begunOutcome = null;
            try
            {
                if (gate.WasAbandoned)
                    await RecoverInterruptedCoreAsync(ct).ConfigureAwait(false);

                var outcome = begunOutcome = request.EffectiveRestorePointMode switch
                {
                    RestorePointMode.Immediate => _restorePoints.TryBegin(
                        "Tempo: " + request.TitleKey),
                    RestorePointMode.DeferredToElevatedHelper =>
                        new RestorePointOutcome(
                            RestorePointStatus.DeferredToElevatedHelper,
                            Warning: "Restore point deferred to the batch helper."),
                    _ => new RestorePointOutcome(RestorePointStatus.NotRequested)
                };

                var tx = new OptimizationTransaction(
                    Guid.NewGuid(), _sessionId, DateTimeOffset.UtcNow, null,
                    request.TitleKey, request.TitleArgs, request.SourceSlice,
                    TransactionStatus.Pending, AppVersion(), outcome,
                    Array.Empty<StateChangeEntry>());

                await WithStoreLockAsync(() =>
                {
                    _store.Save(tx);
                    _store.PruneRetention();
                }, ct).ConfigureAwait(false);

                return new TransactionScope(this, tx, gate,
                    request.EffectiveRestorePointMode
                        == RestorePointMode.Immediate);
            }
            catch
            {
                // Close a scope-owned (Immediate) restore point begun
                // above; a deferred point is the helper's to close.
                if (request.EffectiveRestorePointMode
                        == RestorePointMode.Immediate
                    && begunOutcome?.SequenceNumber is long begunSeq)
                    _restorePoints.TryEnd(begunSeq);
                _activeGate = null;
                gate.Dispose();
                throw;
            }
        }

        public async Task<IReadOnlyList<TransactionSummary>> ListAsync(
            CancellationToken ct = default)
        {
            return await WithStoreLockAsync(() =>
                (IReadOnlyList<TransactionSummary>)_store.LoadAll()
                    .Select(t => new TransactionSummary(
                        t.TransactionId, t.CreatedUtc, t.TitleKey, t.Status,
                        t.Entries.Count,
                        t.Entries.Count(e => e.IsReversible),
                        t.RestorePoint.Status))
                    .ToList(), ct).ConfigureAwait(false);
        }

        public async Task<OptimizationTransaction?> GetAsync(
            Guid transactionId, CancellationToken ct = default)
        {
            return await WithStoreLockAsync(
                () => _store.Load(transactionId), ct).ConfigureAwait(false);
        }

        public async Task<RollbackResult> RollbackAsync(
            Guid transactionId, CancellationToken ct = default)
        {
            // Rollback mutates the ledger and the system, so it holds
            // the same single-active gate as Begin: a concurrent Begin
            // (or second rollback) in any instance is rejected instead
            // of interleaving with the restore.
            var gate = NamedMutexGate.TryAcquire(
                _mutexName, TimeSpan.FromSeconds(2));
            if (gate == null)
                throw new InvalidOperationException(
                    "Another optimization transaction is already active.");
            try
            {
                return await RollbackCoreAsync(transactionId, ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                gate.Dispose();
            }
        }

        private async Task<RollbackResult> RollbackCoreAsync(
            Guid transactionId, CancellationToken ct)
        {
            var tx = await GetAsync(transactionId, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Transaction not found: " + transactionId);

            if (tx.Status == TransactionStatus.RolledBack)
            {
                // Idempotent: recorded result, no re-execution.
                return new RollbackResult(transactionId, tx.Status,
                    tx.Entries.Count(e => e.RollbackStatus == EntryRollbackStatus.Succeeded),
                    0,
                    tx.Entries.Count(e => e.RollbackStatus == EntryRollbackStatus.SkippedNotReversible));
            }
            if (tx.Status == TransactionStatus.Pending
                || tx.Status == TransactionStatus.Corrupt
                || tx.Status == TransactionStatus.Cancelled)
                throw new InvalidOperationException(
                    "Transaction cannot be rolled back in state " + tx.Status + ".");

            var entries = tx.Entries.ToList();
            int restored = 0, failed = 0, skipped = 0;
            var groupResults = new Dictionary<string, RestoreEntryResult>(
                StringComparer.Ordinal);
            var groupsDone = new HashSet<string>(StringComparer.Ordinal);
            // Reverse order: last applied, first restored. Resume skips
            // entries already restored.
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                ct.ThrowIfCancellationRequested();
                var entry = entries[i];
                if (entry.RollbackStatus == EntryRollbackStatus.Succeeded)
                {
                    restored++;
                    continue;
                }
                // Recorded entries are restored too: the mutation may
                // have happened after the write-ahead record but before
                // MarkApplied, and restorers are contractually
                // idempotent (Before over Before is a no-op).
                if (!entry.IsReversible
                    || entry.StepStatus == EntryStepStatus.NotAttempted
                    || entry.StepStatus == EntryStepStatus.Failed)
                {
                    entries[i] = entry with
                    {
                        RollbackStatus = EntryRollbackStatus.SkippedNotReversible,
                        RolledBackUtc = DateTimeOffset.UtcNow
                    };
                    skipped++;
                    continue;
                }
                if (!_restorers.TryGetValue(entry.ActionId, out var restorer))
                {
                    entries[i] = entry with
                    {
                        RollbackStatus = EntryRollbackStatus.Failed,
                        Error = "No restorer registered for action " + entry.ActionId,
                        RolledBackUtc = DateTimeOffset.UtcNow
                    };
                    failed++;
                    continue;
                }
                try
                {
                    RestoreEntryResult result;
                    if (restorer is IGroupedStateRestorer grouped)
                    {
                        string groupId = grouped.GroupKey;
                        if (groupsDone.Add(groupId))
                        {
                            var pending = entries
                                .Where(e => e.IsReversible
                                    && e.StepStatus != EntryStepStatus.NotAttempted
                                    && e.StepStatus != EntryStepStatus.Failed
                                    && e.RollbackStatus
                                        != EntryRollbackStatus.Succeeded
                                    && _restorers.TryGetValue(e.ActionId, out var r)
                                    && r is IGroupedStateRestorer g
                                    && g.GroupKey == groupId)
                                .Reverse()
                                .ToList();
                            var groupedResults = await grouped
                                .RestoreGroupAsync(transactionId, pending, ct)
                                .ConfigureAwait(false);
                            foreach (var pair in groupedResults)
                                groupResults[pair.Key] = pair.Value;
                        }
                        result = groupResults.TryGetValue(
                            entry.ActionId + "\n" + entry.TargetId,
                            out var groupedResult)
                            ? groupedResult
                            : new RestoreEntryResult(false,
                                "Grouped restorer returned no result.");
                    }
                    else
                    {
                        result = await restorer.RestoreAsync(entry, ct)
                            .ConfigureAwait(false);
                    }
                    if (result.Succeeded)
                    {
                        entries[i] = entry with
                        {
                            RollbackStatus = EntryRollbackStatus.Succeeded,
                            RolledBackUtc = DateTimeOffset.UtcNow
                        };
                        restored++;
                    }
                    else
                    {
                        entries[i] = entry with
                        {
                            RollbackStatus = EntryRollbackStatus.Failed,
                            Error = result.Error,
                            RolledBackUtc = DateTimeOffset.UtcNow
                        };
                        failed++;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    entries[i] = entry with
                    {
                        RollbackStatus = EntryRollbackStatus.Failed,
                        Error = ex.Message,
                        RolledBackUtc = DateTimeOffset.UtcNow
                    };
                    failed++;
                }
                // Persist progress per entry so a crash mid-rollback resumes.
                var progress = tx with { Entries = entries.ToList() };
                await WithStoreLockAsync(() => _store.Save(progress), ct)
                    .ConfigureAwait(false);
            }

            var finalStatus = failed == 0
                ? TransactionStatus.RolledBack
                : TransactionStatus.RollbackFailed;
            var final = tx with { Status = finalStatus, Entries = entries };
            await WithStoreLockAsync(() => _store.Save(final), ct).ConfigureAwait(false);
            return new RollbackResult(transactionId, finalStatus, restored, failed, skipped);
        }

        public async Task<int> RecoverInterruptedAsync(CancellationToken ct = default)
        {
            // Zero-timeout gate check: if any instance (including this
            // one) holds a live transaction, its Pending record is not
            // crash debris and must not be rewritten underneath it.
            if (_activeGate != null)
                return 0;
            var gate = NamedMutexGate.TryAcquire(_mutexName, TimeSpan.Zero);
            if (gate == null)
                return 0;
            try
            {
                return await RecoverInterruptedCoreAsync(ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                gate.Dispose();
            }
        }

        public async Task<bool> CompletePendingAsync(Guid transactionId,
            RestorePointOutcome? restorePoint,
            IReadOnlyList<ExternalStepUpdate> updates,
            CancellationToken ct = default)
        {
            // Same gate check as recovery: never complete a Pending
            // transaction another live instance still owns.
            if (_activeGate != null)
                return false;
            var gate = NamedMutexGate.TryAcquire(_mutexName, TimeSpan.Zero);
            if (gate == null)
                return false;
            try
            {
                return await CompletePendingCoreAsync(
                    transactionId, restorePoint, updates, ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                gate.Dispose();
            }
        }

        private async Task<bool> CompletePendingCoreAsync(
            Guid transactionId,
            RestorePointOutcome? restorePoint,
            IReadOnlyList<ExternalStepUpdate> updates,
            CancellationToken ct)
        {
            return await WithStoreLockAsync(() =>
            {
                var tx = _store.Load(transactionId);
                if (tx == null || tx.Status != TransactionStatus.Pending)
                    return false;
                var entries = tx.Entries.ToList();
                bool anyFailed = false;
                foreach (var update in updates)
                {
                    int index = entries.FindIndex(e =>
                        e.ActionId == update.ActionId
                        && e.TargetId == update.TargetId);
                    if (index < 0)
                        continue;
                    entries[index] = update.Applied
                        ? entries[index] with
                        {
                            StepStatus = EntryStepStatus.Applied,
                            AfterState = update.AfterState
                        }
                        : entries[index] with
                        {
                            StepStatus = EntryStepStatus.Failed,
                            Error = update.Error
                        };
                    anyFailed |= !update.Applied;
                }
                bool anyRecorded = entries.Any(
                    e => e.StepStatus == EntryStepStatus.Recorded);
                if (anyFailed || anyRecorded)
                {
                    entries = entries.Select(e =>
                        e.StepStatus == EntryStepStatus.Recorded
                            ? e with { StepStatus = EntryStepStatus.NotAttempted }
                            : e).ToList();
                }
                var completed = tx with
                {
                    Entries = entries,
                    Status = anyFailed || anyRecorded
                        ? TransactionStatus.PartiallyApplied
                        : TransactionStatus.Committed,
                    CommittedUtc = DateTimeOffset.UtcNow,
                    RestorePoint = restorePoint ?? tx.RestorePoint
                };
                _store.Save(completed);
                return true;
            }, ct).ConfigureAwait(false);
        }

        private async Task<int> RecoverInterruptedCoreAsync(CancellationToken ct)
        {
            return await WithStoreLockAsync(() =>
            {
                int recovered = 0;
                foreach (var tx in _store.LoadAll())
                {
                    if (tx.Status != TransactionStatus.Pending
                        || tx.SessionId == _sessionId)
                        continue;
                    bool anyApplied = tx.Entries.Any(
                        e => e.StepStatus == EntryStepStatus.Applied);
                    var updated = tx with
                    {
                        Status = anyApplied
                            ? TransactionStatus.PartiallyApplied
                            : TransactionStatus.Interrupted
                    };
                    _store.Save(updated);
                    recovered++;
                }
                return recovered;
            }, ct).ConfigureAwait(false);
        }

        private async Task WithStoreLockAsync(Action action, CancellationToken ct)
        {
            await _storeLock.WaitAsync(ct).ConfigureAwait(false);
            try { action(); }
            finally { _storeLock.Release(); }
        }

        private async Task<T> WithStoreLockAsync<T>(Func<T> func, CancellationToken ct)
        {
            await _storeLock.WaitAsync(ct).ConfigureAwait(false);
            try { return func(); }
            finally { _storeLock.Release(); }
        }

        private static string AppVersion()
            => Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";

        private sealed class TransactionScope : ITransactionScope
        {
            private readonly OptimizationTransactionEngine _engine;
            private readonly NamedMutexGate _gate;
            private OptimizationTransaction _tx;
            private bool _completed;
            private bool _committed;
            private bool _restorePointEnded;
            private readonly bool _restorePointOwnedByScope;

            internal TransactionScope(
                OptimizationTransactionEngine engine,
                OptimizationTransaction tx,
                NamedMutexGate gate,
                bool restorePointOwnedByScope)
            {
                _engine = engine;
                _tx = tx;
                _gate = gate;
                _restorePointOwnedByScope = restorePointOwnedByScope;
            }

            public Guid TransactionId => _tx.TransactionId;
            public RestorePointOutcome RestorePoint => _tx.RestorePoint;

            public async Task RecordAsync(StateChangeEntry entry, CancellationToken ct = default)
            {
                EnsureOpen();
                if (_tx.Entries.Any(e => e.ActionId == entry.ActionId
                                         && e.TargetId == entry.TargetId))
                    throw new InvalidOperationException(
                        "Duplicate entry in transaction: " + entry.ActionId + " / " + entry.TargetId);
                _tx = _tx with { Entries = _tx.Entries.Concat(new[] { entry }).ToList() };
                await PersistAsync(ct).ConfigureAwait(false);
            }

            public Task MarkAppliedAsync(string actionId, string targetId,
                StateValue afterState, CancellationToken ct = default)
                => UpdateEntryAsync(actionId, targetId,
                    e => e with { StepStatus = EntryStepStatus.Applied, AfterState = afterState }, ct);

            public Task MarkFailedAsync(string actionId, string targetId,
                string error, CancellationToken ct = default)
                => UpdateEntryAsync(actionId, targetId,
                    e => e with { StepStatus = EntryStepStatus.Failed, Error = error }, ct);

            public async Task<TransactionStatus> CommitAsync(CancellationToken ct = default)
            {
                EnsureOpen();
                bool anyFailed = _tx.Entries.Any(
                    e => e.StepStatus == EntryStepStatus.Failed);
                var entries = _tx.Entries.Select(e =>
                    anyFailed && e.StepStatus == EntryStepStatus.Recorded
                        ? e with { StepStatus = EntryStepStatus.NotAttempted }
                        : e).ToList();
                if (_tx.RestorePoint.Status
                    == RestorePointStatus.DeferredToElevatedHelper)
                {
                    // Deferred outcome never recorded: report honestly
                    // instead of leaving a dangling deferred state.
                    _tx = _tx with
                    {
                        RestorePoint = new RestorePointOutcome(
                            RestorePointStatus.Failed,
                            Warning: "Deferred restore point result was never recorded.")
                    };
                }
                _tx = _tx with
                {
                    Entries = entries,
                    Status = anyFailed
                        ? TransactionStatus.PartiallyApplied
                        : TransactionStatus.Committed,
                    CommittedUtc = DateTimeOffset.UtcNow
                };
                await PersistAsync(ct).ConfigureAwait(false);
                _committed = true;
                EndRestorePoint();
                _completed = true;
                ReleaseGate();
                return _tx.Status;
            }

            public async Task RecordRestorePointResultAsync(
                RestorePointOutcome outcome, CancellationToken ct = default)
            {
                EnsureOpen();
                if (_tx.RestorePoint.Status
                    != RestorePointStatus.DeferredToElevatedHelper)
                    throw new InvalidOperationException(
                        "Restore point was not deferred for this transaction.");
                _tx = _tx with { RestorePoint = outcome };
                await PersistAsync(ct).ConfigureAwait(false);
            }

            public async Task<TransactionStatus> CancelAsync(string reason,
                CancellationToken ct = default)
            {
                EnsureOpen();
                var entries = _tx.Entries.Select(e =>
                    e.StepStatus == EntryStepStatus.Recorded
                        ? e with
                        {
                            StepStatus = EntryStepStatus.NotAttempted,
                            Error = reason
                        }
                        : e).ToList();
                _tx = _tx with
                {
                    Entries = entries,
                    Status = TransactionStatus.Cancelled,
                    CommittedUtc = DateTimeOffset.UtcNow,
                    RestorePoint = _tx.RestorePoint.Status
                        == RestorePointStatus.DeferredToElevatedHelper
                        ? new RestorePointOutcome(
                            RestorePointStatus.NotRequested, Warning: reason)
                        : _tx.RestorePoint
                };
                await PersistAsync(ct).ConfigureAwait(false);
                _completed = true;
                ReleaseGate();
                return _tx.Status;
            }

            public ValueTask DisposeAsync()
            {
                // Dispose without commit leaves a Pending transaction for
                // crash recovery; it is never silently deleted. A
                // scope-owned (Immediate) restore point is still closed
                // so the system-change bracket never dangles.
                if (!_committed)
                    EndRestorePoint();
                ReleaseGate();
                return ValueTask.CompletedTask;
            }

            private void EndRestorePoint()
            {
                if (_restorePointEnded || !_restorePointOwnedByScope
                    || _tx.RestorePoint.SequenceNumber is not long seq)
                    return;
                _restorePointEnded = true;
                _engine._restorePoints.TryEnd(seq);
            }

            private async Task UpdateEntryAsync(string actionId, string targetId,
                Func<StateChangeEntry, StateChangeEntry> update, CancellationToken ct)
            {
                EnsureOpen();
                var entries = _tx.Entries.ToList();
                int index = entries.FindIndex(
                    e => e.ActionId == actionId && e.TargetId == targetId);
                if (index < 0)
                    throw new InvalidOperationException(
                        "Entry not recorded: " + actionId + " / " + targetId);
                entries[index] = update(entries[index]);
                _tx = _tx with { Entries = entries };
                await PersistAsync(ct).ConfigureAwait(false);
            }

            private Task PersistAsync(CancellationToken ct)
                => _engine.WithStoreLockAsync(() => _engine._store.Save(_tx), ct);

            private void EnsureOpen()
            {
                if (_completed)
                    throw new InvalidOperationException("Transaction scope already completed.");
            }

            private void ReleaseGate()
            {
                if (ReferenceEquals(_engine._activeGate, _gate))
                    _engine._activeGate = null;
                _gate.Dispose();
            }
        }
    }
}
