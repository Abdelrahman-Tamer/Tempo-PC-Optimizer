using System;
using System.Collections.Generic;
using Tempo.Services.Elevation;

namespace Tempo.Services.Safety
{
    public enum SafetyBadgeLevel
    {
        Safe = 0,
        CloseBrowserFirst = 1,
        RequiresConfirmation = 2,
        RequiresAdmin = 3,
        PermanentDelete = 4,
        ManualOnly = 5
    }

    public sealed record PreviewItem(
        string ActionId,
        string TargetId,
        string DisplayName,
        long ByteCount,
        int ItemCount,
        SafetyBadgeLevel SafetyBadge,
        bool IsReversible,
        StateValue? ExpectedBefore = null,
        DateTimeOffset? TargetModifiedUtc = null,
        RedListTargetKind TargetKind = RedListTargetKind.Generic,
        string? Notes = null);

    public sealed record FilteredPreviewTarget(
        string ActionId,
        string TargetId,
        string Reason);

    public sealed record PreviewContractToken(
        string Sha256Hash,
        DateTimeOffset IssuedUtc,
        DateTimeOffset ExpiresUtc,
        string OperationCategory,
        int CanonicalItemCount,
        long CanonicalTotalBytes);

    public sealed record OperationPreview(
        Guid PreviewId,
        string OperationCategory,
        DateTimeOffset CreatedUtc,
        DateTimeOffset ExpiresUtc,
        IReadOnlyList<PreviewItem> Items,
        IReadOnlyList<FilteredPreviewTarget> FilteredRedListedItems,
        long TotalBytes,
        int TotalItemCount,
        SafetyBadgeLevel HighestSafetyBadge,
        PreviewContractToken Token);

    public enum PreviewValidationFailureReason
    {
        None = 0,
        MissingPreview,
        EmptyPreview,
        PreviewExpired,
        TokenTampered,
        RedListedTarget,
        MissingExecutionTargets,
        TargetsDrifted
    }

    public sealed record PreviewValidationResult(
        bool IsValid,
        PreviewValidationFailureReason FailureReason,
        string? Error = null)
    {
        public static PreviewValidationResult Valid()
            => new(true, PreviewValidationFailureReason.None, null);

        public static PreviewValidationResult Invalid(PreviewValidationFailureReason reason, string error)
            => new(false, reason, error);
    }
}
