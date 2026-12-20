using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services.Elevation;

namespace Tempo.Services.Optimization.Transactions
{
    public enum TransactionRecordStatus
    {
        Applied,
        Restored,
        RestoreFailed
    }

    public sealed record TransactionRecord(
        Guid TransactionId,
        Guid BatchGroupId,
        DateTimeOffset TimestampUtc,
        string Category,
        string TargetId,
        string ActionId,
        string DisplayTitleKey,
        StateValue BeforeState,
        StateValue? AfterState,
        bool IsReversible,
        TransactionRecordStatus Status,
        DateTimeOffset? RestoredAtUtc = null,
        string? ErrorMessage = null,
        IReadOnlyDictionary<string, string>? Metadata = null);

    public sealed record RollbackStepResult(bool Succeeded, string? Error = null);

    public interface ITransactionRollbackHandler
    {
        string ActionId { get; }
        Task<RollbackStepResult> RollbackAsync(TransactionRecord record, CancellationToken ct = default);
    }

    public enum RollbackOperationStatus
    {
        Succeeded,
        PartiallySucceeded,
        Failed,
        NotFound,
        AlreadyRestored,
        NotReversible,
        NothingToRollback
    }

    public sealed record RollbackExecutionResult(
        RollbackOperationStatus Status,
        int RestoredCount,
        int FailedCount,
        int SkippedNotReversibleCount,
        int SkippedAlreadyRestoredCount,
        IReadOnlyList<Guid> RestoredTransactionIds,
        IReadOnlyList<Guid> FailedTransactionIds,
        string? Error = null);

    public sealed record LedgerLoadDiagnostics(
        bool WasCorruptQuarantined,
        string? QuarantinedFilePath = null,
        string? Error = null);
}
