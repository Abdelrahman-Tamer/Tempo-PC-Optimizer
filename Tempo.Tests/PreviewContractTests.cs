using System;
using System.Collections.Generic;
using System.Linq;
using Tempo.Services.Elevation;
using Tempo.Services.Safety;
using Xunit;

namespace Tempo.Tests
{
    public class PreviewContractTests
    {
        private static PreviewItem MakeItem(
            string targetId,
            string actionId = "clean.user-temp",
            long bytes = 1024,
            int count = 1,
            SafetyBadgeLevel badge = SafetyBadgeLevel.PermanentDelete,
            bool isReversible = false,
            StateValue? expectedBefore = null,
            DateTimeOffset? modifiedUtc = null,
            RedListTargetKind kind = RedListTargetKind.Generic)
            => new(
                actionId,
                targetId,
                targetId,
                bytes,
                count,
                badge,
                isReversible,
                expectedBefore,
                modifiedUtc,
                kind);

        [Fact]
        public void CreatePreview_ComputesDeterministicSha256TokenAndTotals()
        {
            var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var engine = new PreviewContractEngine(() => now);

            var items = new[]
            {
                MakeItem(@"C:\Temp\a.tmp", bytes: 400, count: 1, badge: SafetyBadgeLevel.Safe, isReversible: true),
                MakeItem(@"C:\Temp\b.tmp", bytes: 600, count: 2, badge: SafetyBadgeLevel.PermanentDelete, isReversible: false)
            };

            var preview1 = engine.CreatePreview("Cleaner", items);
            var preview2 = engine.CreatePreview("Cleaner", items.Reverse());

            Assert.Equal(2, preview1.Items.Count);
            Assert.Equal(1000, preview1.TotalBytes);
            Assert.Equal(3, preview1.TotalItemCount);
            Assert.Equal(SafetyBadgeLevel.PermanentDelete, preview1.HighestSafetyBadge);
            Assert.Equal(64, preview1.Token.Sha256Hash.Length);
            Assert.Equal(preview1.Token.CanonicalItemCount, preview2.Token.CanonicalItemCount);
            Assert.Equal(preview1.Token.CanonicalTotalBytes, preview2.Token.CanonicalTotalBytes);

            // ValidateForExecution succeeds for matching canonical targets even in different order
            var validation = engine.ValidateForExecution(preview1, items.Reverse().ToList());
            Assert.True(validation.IsValid, validation.Error);
            Assert.Equal(PreviewValidationFailureReason.None, validation.FailureReason);
        }

        [Fact]
        public void CreatePreview_FiltersOutRedListedTargetsAndRecordsExclusions()
        {
            var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var engine = new PreviewContractEngine(() => now);

            var candidates = new[]
            {
                MakeItem("DiagTrack", BatchActionAllowlist.ServiceStartupTypeActionId,
                    bytes: 0, count: 1, badge: SafetyBadgeLevel.RequiresAdmin,
                    isReversible: true, expectedBefore: new StateValue.Text("automatic"),
                    kind: RedListTargetKind.Service),
                MakeItem("WinDefend", BatchActionAllowlist.ServiceStartupTypeActionId,
                    bytes: 0, count: 1, badge: SafetyBadgeLevel.RequiresAdmin,
                    isReversible: true, expectedBefore: new StateValue.Text("automatic"),
                    kind: RedListTargetKind.Service),
                MakeItem(@"C:\Windows\System32\kernel32.dll", "clean.system-category.purge",
                    bytes: 5000, count: 1, badge: SafetyBadgeLevel.PermanentDelete,
                    kind: RedListTargetKind.CleanerPath)
            };

            var preview = engine.CreatePreview("Mixed", candidates);

            Assert.Single(preview.Items);
            Assert.Equal("DiagTrack", preview.Items[0].TargetId);
            Assert.Equal(2, preview.FilteredRedListedItems.Count);
            Assert.Contains(preview.FilteredRedListedItems, f => f.TargetId == "WinDefend");
            Assert.Contains(preview.FilteredRedListedItems, f => f.TargetId.Contains("System32", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void ValidateForExecution_RejectsNullOrEmptyPreview()
        {
            var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var engine = new PreviewContractEngine(() => now);

            var missing = engine.ValidateForExecution(null, new[] { MakeItem(@"C:\Temp\a.tmp") });
            Assert.False(missing.IsValid);
            Assert.Equal(PreviewValidationFailureReason.MissingPreview, missing.FailureReason);

            var emptyPreview = engine.CreatePreview("Cleaner", new[]
            {
                MakeItem("WinDefend", BatchActionAllowlist.ServiceStartupTypeActionId, kind: RedListTargetKind.Service)
            });
            Assert.Empty(emptyPreview.Items);

            var emptyResult = engine.ValidateForExecution(emptyPreview, Array.Empty<PreviewItem>());
            Assert.False(emptyResult.IsValid);
            Assert.Equal(PreviewValidationFailureReason.EmptyPreview, emptyResult.FailureReason);
        }

        [Fact]
        public void ValidateForExecution_RejectsExpiredPreview()
        {
            var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var engine = new PreviewContractEngine(() => now);
            var items = new[] { MakeItem(@"C:\Temp\a.tmp") };

            var preview = engine.CreatePreview("Cleaner", items, ttl: TimeSpan.FromMinutes(2));

            // Advance past expiration
            now = now.AddMinutes(3);
            var result = engine.ValidateForExecution(preview, items);

            Assert.False(result.IsValid);
            Assert.Equal(PreviewValidationFailureReason.PreviewExpired, result.FailureReason);
        }

        [Fact]
        public void ValidateForExecution_RejectsTamperedTokenOrItems()
        {
            var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var engine = new PreviewContractEngine(() => now);
            var items = new[] { MakeItem(@"C:\Temp\a.tmp") };

            var preview = engine.CreatePreview("Cleaner", items);
            var tampered = preview with
            {
                Items = new[] { MakeItem(@"C:\Temp\evil.tmp") }
            };

            var result = engine.ValidateForExecution(tampered, tampered.Items);
            Assert.False(result.IsValid);
            Assert.Equal(PreviewValidationFailureReason.TokenTampered, result.FailureReason);

            var tamperedTotals = preview with { TotalBytes = 999_999 };
            var totalsResult = engine.ValidateForExecution(tamperedTotals, items);
            Assert.False(totalsResult.IsValid);
            Assert.Equal(PreviewValidationFailureReason.TokenTampered, totalsResult.FailureReason);
        }

        [Fact]
        public void ValidateForExecution_RejectsDriftedTargets_BytesTimestampStateOrCount()
        {
            var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var modified = now.AddHours(-2);
            var engine = new PreviewContractEngine(() => now);

            var previewItems = new[]
            {
                MakeItem(@"C:\Temp\a.tmp", bytes: 1024, count: 1,
                    expectedBefore: new StateValue.Text("automatic"), modifiedUtc: modified)
            };
            var preview = engine.CreatePreview("Cleaner", previewItems);

            // Drifted byte count
            var driftedBytes = new[]
            {
                MakeItem(@"C:\Temp\a.tmp", bytes: 2048, count: 1,
                    expectedBefore: new StateValue.Text("automatic"), modifiedUtc: modified)
            };
            var resBytes = engine.ValidateForExecution(preview, driftedBytes);
            Assert.False(resBytes.IsValid);
            Assert.Equal(PreviewValidationFailureReason.TargetsDrifted, resBytes.FailureReason);

            // Drifted timestamp
            var driftedTime = new[]
            {
                MakeItem(@"C:\Temp\a.tmp", bytes: 1024, count: 1,
                    expectedBefore: new StateValue.Text("automatic"), modifiedUtc: modified.AddSeconds(5))
            };
            var resTime = engine.ValidateForExecution(preview, driftedTime);
            Assert.False(resTime.IsValid);
            Assert.Equal(PreviewValidationFailureReason.TargetsDrifted, resTime.FailureReason);

            // Drifted before-state
            var driftedState = new[]
            {
                MakeItem(@"C:\Temp\a.tmp", bytes: 1024, count: 1,
                    expectedBefore: new StateValue.Text("disabled"), modifiedUtc: modified)
            };
            var resState = engine.ValidateForExecution(preview, driftedState);
            Assert.False(resState.IsValid);
            Assert.Equal(PreviewValidationFailureReason.TargetsDrifted, resState.FailureReason);

            // Added extra target at execution time
            var addedTarget = new[]
            {
                previewItems[0],
                MakeItem(@"C:\Temp\extra.tmp")
            };
            var resExtra = engine.ValidateForExecution(preview, addedTarget);
            Assert.False(resExtra.IsValid);
            Assert.Equal(PreviewValidationFailureReason.TargetsDrifted, resExtra.FailureReason);
        }

        [Fact]
        public void SafetyBadgeLevel_ExposesAllSixContractLevels()
        {
            var values = Enum.GetValues<SafetyBadgeLevel>();
            Assert.Equal(6, values.Length);
            Assert.Contains(SafetyBadgeLevel.Safe, values);
            Assert.Contains(SafetyBadgeLevel.PermanentDelete, values);
            Assert.Contains(SafetyBadgeLevel.CloseBrowserFirst, values);
            Assert.Contains(SafetyBadgeLevel.RequiresConfirmation, values);
            Assert.Contains(SafetyBadgeLevel.ManualOnly, values);
            Assert.Contains(SafetyBadgeLevel.RequiresAdmin, values);
        }
    }
}
