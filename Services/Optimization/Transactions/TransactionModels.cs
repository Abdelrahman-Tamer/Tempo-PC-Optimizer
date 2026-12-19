using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Tempo.Services.Optimization.Transactions
{
    public enum TransactionStatus
    {
        Pending,
        Committed,
        PartiallyApplied,
        RolledBack,
        RollbackFailed,
        Interrupted,
        Corrupt,
        Cancelled
    }

    public enum EntryStepStatus
    {
        Recorded,
        Applied,
        Failed,
        NotAttempted
    }

    public enum EntryRollbackStatus
    {
        Succeeded,
        Failed,
        SkippedNotReversible
    }

    public enum RestorePointStatus
    {
        NotRequested,
        CreatedOrRecent,
        SkippedNotElevated,
        SkippedDisabled,
        Failed,
        DeferredToElevatedHelper
    }

    public enum RestorePointMode
    {
        NotRequested,
        Immediate,
        DeferredToElevatedHelper
    }

    /// <summary>Typed state value. Missing means the value did not exist;
    /// restoring it deletes the value instead of writing a default.</summary>
    public abstract record StateValue
    {
        private StateValue() { }

        public sealed record Missing : StateValue;
        public sealed record Text(string Value) : StateValue;
        public sealed record DWord(uint Value) : StateValue;
        public sealed record Binary(string Base64) : StateValue;
        public sealed record MultiText(IReadOnlyList<string> Values) : StateValue;
    }

    public sealed record StateChangeEntry(
        string ActionId,
        string TargetId,
        StateValue BeforeState,
        StateValue? AfterState,
        bool IsReversible,
        DateTimeOffset RecordedUtc,
        EntryStepStatus StepStatus = EntryStepStatus.Recorded,
        string? Error = null,
        EntryRollbackStatus? RollbackStatus = null,
        DateTimeOffset? RolledBackUtc = null);

    public sealed record RestorePointOutcome(
        RestorePointStatus Status,
        long? SequenceNumber = null,
        string? Warning = null);

    public sealed record TransactionRequest(
        string TitleKey,
        IReadOnlyDictionary<string, string>? TitleArgs,
        string SourceSlice,
        bool RequestRestorePoint = true,
        RestorePointMode? RestorePointMode = null)
    {
        public RestorePointMode EffectiveRestorePointMode =>
            RestorePointMode ?? (RequestRestorePoint
                ? Transactions.RestorePointMode.Immediate
                : Transactions.RestorePointMode.NotRequested);
    }

    /// <summary>One externally-executed step outcome (Batch Elevated
    /// Helper) imported into a Pending transaction during orphan-result
    /// recovery.</summary>
    public sealed record ExternalStepUpdate(
        string ActionId,
        string TargetId,
        bool Applied,
        StateValue? AfterState,
        string? Error);

    public sealed record OptimizationTransaction(
        Guid TransactionId,
        Guid SessionId,
        DateTimeOffset CreatedUtc,
        DateTimeOffset? CommittedUtc,
        string TitleKey,
        IReadOnlyDictionary<string, string>? TitleArgs,
        string SourceSlice,
        TransactionStatus Status,
        string AppVersion,
        RestorePointOutcome RestorePoint,
        IReadOnlyList<StateChangeEntry> Entries);

    public sealed record TransactionSummary(
        Guid TransactionId,
        DateTimeOffset CreatedUtc,
        string TitleKey,
        TransactionStatus Status,
        int EntryCount,
        int ReversibleCount,
        RestorePointStatus RestorePointStatus)
    {
        public bool CanRollback =>
            Status == TransactionStatus.Committed
            || Status == TransactionStatus.PartiallyApplied
            || Status == TransactionStatus.RollbackFailed
            || Status == TransactionStatus.Interrupted;
    }

    public sealed record RestoreEntryResult(bool Succeeded, string? Error = null);

    public sealed record RollbackResult(
        Guid TransactionId,
        TransactionStatus Status,
        int RestoredCount,
        int FailedCount,
        int SkippedCount);

    /// <summary>Restores one entry's Before state. Implementations must be
    /// idempotent: writing Before over Before is a safe no-op.</summary>
    public interface IStateRestorer
    {
        string ActionId { get; }
        Task<RestoreEntryResult> RestoreAsync(StateChangeEntry entry, CancellationToken ct);
    }

    /// <summary>Restorer that must restore several entries in one
    /// external operation (e.g. one UAC prompt for all system-scope
    /// boot entries). The engine calls it once per transaction with
    /// every pending entry of the group, in reverse order.</summary>
    public interface IGroupedStateRestorer : IStateRestorer
    {
        string GroupKey { get; }
        Task<IReadOnlyDictionary<string, RestoreEntryResult>>
            RestoreGroupAsync(Guid transactionId,
                IReadOnlyList<StateChangeEntry> entries,
                CancellationToken ct);
    }

    public interface IRestorePointService
    {
        RestorePointOutcome TryBegin(string description);
        void TryEnd(long sequenceNumber);
    }

    public interface ITransactionScope : IAsyncDisposable
    {
        Guid TransactionId { get; }
        RestorePointOutcome RestorePoint { get; }

        /// <summary>Write-ahead: persists the entry before the caller
        /// performs the mutation.</summary>
        Task RecordAsync(StateChangeEntry entry, CancellationToken ct = default);
        Task MarkAppliedAsync(string actionId, string targetId, StateValue afterState,
            CancellationToken ct = default);
        Task MarkFailedAsync(string actionId, string targetId, string error,
            CancellationToken ct = default);

        /// <summary>Commits, or marks PartiallyApplied when any step failed
        /// (remaining Recorded steps become NotAttempted). No automatic
        /// rollback: the user explicitly chooses.</summary>
        Task<TransactionStatus> CommitAsync(CancellationToken ct = default);

        /// <summary>Record the deferred restore-point outcome returned
        /// by the Batch Elevated Helper, once, before Commit.</summary>
        Task RecordRestorePointResultAsync(RestorePointOutcome outcome,
            CancellationToken ct = default);

        /// <summary>Close as Cancelled (e.g. UAC refused): nothing was
        /// applied, the record is kept, retention applies normally.</summary>
        Task<TransactionStatus> CancelAsync(string reason,
            CancellationToken ct = default);
    }

    public interface IOptimizationTransactionEngine
    {
        Task<ITransactionScope> BeginAsync(TransactionRequest request, CancellationToken ct = default);
        Task<IReadOnlyList<TransactionSummary>> ListAsync(CancellationToken ct = default);
        Task<OptimizationTransaction?> GetAsync(Guid transactionId, CancellationToken ct = default);
        Task<RollbackResult> RollbackAsync(Guid transactionId, CancellationToken ct = default);

        /// <summary>Startup crash recovery: Pending transactions from a dead
        /// session become Interrupted (nothing applied) or PartiallyApplied
        /// (some entries applied). Never auto-rolls back.</summary>
        Task<int> RecoverInterruptedAsync(CancellationToken ct = default);

        /// <summary>Complete a Pending transaction from an external
        /// result (orphan batch result after a crash). Returns false
        /// when the transaction is not Pending.</summary>
        Task<bool> CompletePendingAsync(Guid transactionId,
            RestorePointOutcome? restorePoint,
            IReadOnlyList<ExternalStepUpdate> updates,
            CancellationToken ct = default);
    }
}
