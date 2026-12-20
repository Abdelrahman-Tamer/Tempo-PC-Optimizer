using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tempo.Services.Elevation;

namespace Tempo.Services.Safety
{
    /// <summary>
    /// Preview-as-Contract engine: builds immutable, red-list-filtered operation
    /// previews bound by a canonical SHA-256 PreviewContractToken and validates
    /// fail-closed before any mutation runs.
    /// </summary>
    public sealed class PreviewContractEngine
    {
        public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);
        public static readonly TimeSpan MaxTtl = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan ClockSkewTolerance = TimeSpan.FromMinutes(1);

        private readonly Func<DateTimeOffset> _clock;

        public PreviewContractEngine(Func<DateTimeOffset>? clock = null)
            => _clock = clock ?? (() => DateTimeOffset.UtcNow);

        public OperationPreview CreatePreview(
            string operationCategory,
            IEnumerable<PreviewItem> candidates,
            TimeSpan? ttl = null)
        {
            if (string.IsNullOrWhiteSpace(operationCategory))
                throw new ArgumentException("Operation category cannot be empty.", nameof(operationCategory));
            if (candidates == null)
                throw new ArgumentNullException(nameof(candidates));

            TimeSpan effectiveTtl = ttl ?? DefaultTtl;
            if (effectiveTtl <= TimeSpan.Zero || effectiveTtl > MaxTtl)
                throw new ArgumentOutOfRangeException(nameof(ttl), "Preview TTL must be between 0 and 30 minutes.");

            DateTimeOffset now = _clock();
            DateTimeOffset expires = now + effectiveTtl;
            Guid previewId = Guid.NewGuid();
            string category = operationCategory.Trim();

            var allowed = new List<PreviewItem>();
            var filtered = new List<FilteredPreviewTarget>();

            foreach (var candidate in candidates)
            {
                if (candidate == null)
                    continue;

                if (HardcodedRedList.IsRedListed(candidate.ActionId))
                {
                    filtered.Add(new FilteredPreviewTarget(
                        candidate.ActionId,
                        candidate.TargetId,
                        "Action matches red-listed operation."));
                    continue;
                }

                var redListCheck = HardcodedRedList.ValidateTarget(
                    candidate.TargetKind,
                    candidate.TargetId,
                    candidate.DisplayName);

                if (!redListCheck.IsAllowed)
                {
                    filtered.Add(new FilteredPreviewTarget(
                        candidate.ActionId,
                        candidate.TargetId,
                        redListCheck.Reason ?? "Target is red-listed."));
                    continue;
                }

                allowed.Add(candidate with
                {
                    ByteCount = Math.Max(0, candidate.ByteCount),
                    ItemCount = Math.Max(0, candidate.ItemCount)
                });
            }

            var canonicalItems = Canonicalize(allowed);
            long totalBytes = canonicalItems.Sum(i => i.ByteCount);
            int totalItemCount = canonicalItems.Sum(i => i.ItemCount);
            SafetyBadgeLevel highestBadge = canonicalItems.Count == 0
                ? SafetyBadgeLevel.Safe
                : canonicalItems.Max(i => i.SafetyBadge);

            string hash = ComputeCanonicalHash(previewId, category, now, expires, canonicalItems);
            var token = new PreviewContractToken(
                hash,
                now,
                expires,
                category,
                canonicalItems.Count,
                totalBytes);

            return new OperationPreview(
                previewId,
                category,
                now,
                expires,
                canonicalItems,
                filtered,
                totalBytes,
                totalItemCount,
                highestBadge,
                token);
        }

        public PreviewValidationResult ValidateForExecution(
            OperationPreview? preview,
            IReadOnlyList<PreviewItem>? actualExecutionTargets)
        {
            if (preview == null || preview.Token == null)
                return PreviewValidationResult.Invalid(
                    PreviewValidationFailureReason.MissingPreview,
                    "Operation preview is required before execution.");

            if (preview.Items == null || preview.Items.Count == 0)
                return PreviewValidationResult.Invalid(
                    PreviewValidationFailureReason.EmptyPreview,
                    "Preview contains no executable targets.");

            if (preview.Items.Any(i => i == null))
                return PreviewValidationResult.Invalid(
                    PreviewValidationFailureReason.TokenTampered,
                    "Preview contains a null target entry.");

            DateTimeOffset now = _clock();
            if (preview.ExpiresUtc <= preview.CreatedUtc
                || now >= preview.ExpiresUtc
                || preview.CreatedUtc > now + ClockSkewTolerance)
            {
                return PreviewValidationResult.Invalid(
                    PreviewValidationFailureReason.PreviewExpired,
                    "Operation preview has expired; rescan before executing.");
            }

            if (!VerifyTokenIntegrity(preview))
            {
                return PreviewValidationResult.Invalid(
                    PreviewValidationFailureReason.TokenTampered,
                    "Preview contract token does not match the preview payload.");
            }

            foreach (var item in preview.Items)
            {
                if (!IsAllowedTarget(item))
                {
                    return PreviewValidationResult.Invalid(
                        PreviewValidationFailureReason.RedListedTarget,
                        $"Preview target '{item.TargetId}' is red-listed.");
                }
            }

            if (actualExecutionTargets == null)
            {
                return PreviewValidationResult.Invalid(
                    PreviewValidationFailureReason.MissingExecutionTargets,
                    "Live execution targets must be provided for drift verification.");
            }

            foreach (var item in actualExecutionTargets)
            {
                if (item == null || !IsAllowedTarget(item))
                {
                    return PreviewValidationResult.Invalid(
                        PreviewValidationFailureReason.RedListedTarget,
                        $"Execution target '{item?.TargetId}' is red-listed.");
                }
            }

            var expectedCanonical = Canonicalize(preview.Items);
            var actualCanonical = Canonicalize(actualExecutionTargets);

            if (expectedCanonical.Count != actualCanonical.Count)
            {
                return PreviewValidationResult.Invalid(
                    PreviewValidationFailureReason.TargetsDrifted,
                    "Target count changed between preview and execution.");
            }

            for (int i = 0; i < expectedCanonical.Count; i++)
            {
                if (!ItemsMatch(expectedCanonical[i], actualCanonical[i]))
                {
                    return PreviewValidationResult.Invalid(
                        PreviewValidationFailureReason.TargetsDrifted,
                        $"Target '{expectedCanonical[i].TargetId}' drifted since preview.");
                }
            }

            return PreviewValidationResult.Valid();
        }

        private static bool VerifyTokenIntegrity(OperationPreview preview)
        {
            var token = preview.Token;
            if (!BatchPlanContract.IsSha256Hex(token.Sha256Hash))
                return false;

            long computedBytes = preview.Items.Sum(i => Math.Max(0, i.ByteCount));
            int computedCount = preview.Items.Sum(i => Math.Max(0, i.ItemCount));
            if (token.IssuedUtc != preview.CreatedUtc
                || token.ExpiresUtc != preview.ExpiresUtc
                || !string.Equals(token.OperationCategory, preview.OperationCategory, StringComparison.Ordinal)
                || token.CanonicalItemCount != preview.Items.Count
                || token.CanonicalTotalBytes != computedBytes
                || preview.TotalBytes != computedBytes
                || preview.TotalItemCount != computedCount)
            {
                return false;
            }

            string expectedHash = ComputeCanonicalHash(
                preview.PreviewId,
                preview.OperationCategory,
                preview.CreatedUtc,
                preview.ExpiresUtc,
                Canonicalize(preview.Items));

            return CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(expectedHash),
                Encoding.ASCII.GetBytes(token.Sha256Hash));
        }

        private static bool IsAllowedTarget(PreviewItem item)
            => !HardcodedRedList.IsRedListed(item.ActionId)
               && HardcodedRedList.ValidateTarget(item.TargetKind, item.TargetId, item.DisplayName).IsAllowed;

        private static bool ItemsMatch(PreviewItem expected, PreviewItem actual)
        {
            return string.Equals(expected.ActionId, actual.ActionId, StringComparison.Ordinal)
                   && string.Equals(expected.TargetId, actual.TargetId, StringComparison.Ordinal)
                   && expected.ByteCount == actual.ByteCount
                   && expected.ItemCount == actual.ItemCount
                   && expected.SafetyBadge == actual.SafetyBadge
                   && expected.IsReversible == actual.IsReversible
                   && expected.TargetModifiedUtc == actual.TargetModifiedUtc
                   && expected.TargetKind == actual.TargetKind
                   && BatchPlanContract.StateValuesEqual(expected.ExpectedBefore, actual.ExpectedBefore);
        }

        private static List<PreviewItem> Canonicalize(IEnumerable<PreviewItem> items)
            => items
                .OrderBy(i => i.ActionId, StringComparer.Ordinal)
                .ThenBy(i => i.TargetId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(i => i.TargetId, StringComparer.Ordinal)
                .ThenBy(i => i.DisplayName, StringComparer.Ordinal)
                .ToList();

        private static string ComputeCanonicalHash(
            Guid previewId,
            string operationCategory,
            DateTimeOffset createdUtc,
            DateTimeOffset expiresUtc,
            IReadOnlyList<PreviewItem> canonicalItems)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteString("previewId", previewId.ToString("N"));
                writer.WriteString("operationCategory", operationCategory);
                writer.WriteString("createdUtc", createdUtc.UtcDateTime.ToString("O"));
                writer.WriteString("expiresUtc", expiresUtc.UtcDateTime.ToString("O"));
                writer.WriteStartArray("items");
                foreach (var item in canonicalItems)
                {
                    writer.WriteStartObject();
                    writer.WriteString("actionId", item.ActionId);
                    writer.WriteString("targetId", item.TargetId);
                    writer.WriteString("displayName", item.DisplayName);
                    writer.WriteNumber("byteCount", item.ByteCount);
                    writer.WriteNumber("itemCount", item.ItemCount);
                    writer.WriteString("safetyBadge", item.SafetyBadge.ToString());
                    writer.WriteBoolean("isReversible", item.IsReversible);
                    writer.WriteString("targetKind", item.TargetKind.ToString());
                    if (item.TargetModifiedUtc.HasValue)
                        writer.WriteString("targetModifiedUtc", item.TargetModifiedUtc.Value.UtcDateTime.ToString("O"));
                    else
                        writer.WriteNull("targetModifiedUtc");

                    writer.WritePropertyName("expectedBefore");
                    if (item.ExpectedBefore != null)
                        BatchPlanContract.WriteStateValue(writer, item.ExpectedBefore);
                    else
                        writer.WriteNullValue();

                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            return BatchPlanContract.Sha256Hex(stream.ToArray());
        }
    }
}
