using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services.Elevation;

namespace Tempo.Services.Optimization.Transactions
{
    /// <summary>
    /// Reverts startup changes (HKCU direct with zero UAC; HKLM/CommonFolder/ScheduledTask
    /// exclusively via BatchElevationClient with RuntimeModeDetector fail-closed enforcement).
    /// </summary>
    public sealed class StartupTransactionRollbackHandler : ITransactionRollbackHandler
    {
        private const string ApprovedStartupFolderSubKey =
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";

        private readonly Func<bool> _isPortableProvider;
        private readonly BatchElevationClient _elevationClient;

        public StartupTransactionRollbackHandler(
            string actionId,
            Func<bool> isPortableProvider,
            BatchElevationClient elevationClient)
        {
            ActionId = actionId ?? throw new ArgumentNullException(nameof(actionId));
            _isPortableProvider = isPortableProvider ?? throw new ArgumentNullException(nameof(isPortableProvider));
            _elevationClient = elevationClient ?? throw new ArgumentNullException(nameof(elevationClient));
        }

        public string ActionId { get; }

        public static IReadOnlyList<ITransactionRollbackHandler> CreateAll(
            Func<bool> isPortableProvider,
            BatchElevationClient elevationClient) => new ITransactionRollbackHandler[]
        {
            new StartupTransactionRollbackHandler(BatchActionAllowlist.BootRunApprovedActionId, isPortableProvider, elevationClient),
            new StartupTransactionRollbackHandler(BatchActionAllowlist.BootStartupFolderActionId, isPortableProvider, elevationClient),
            new StartupTransactionRollbackHandler(BatchActionAllowlist.BootScheduledTaskActionId, isPortableProvider, elevationClient)
        };

        public async Task<RollbackStepResult> RollbackAsync(TransactionRecord record, CancellationToken ct = default)
        {
            if (record == null)
                return new RollbackStepResult(false, "Missing transaction record.");

            if (!HardcodedRedList.ValidateTarget(RedListTargetKind.Startup, record.TargetId, record.DisplayTitleKey).IsAllowed)
                return new RollbackStepResult(false, "Protected by HardcodedRedList.");

            bool isUserScope = record.Metadata != null
                && record.Metadata.TryGetValue("scope", out string? scope)
                && string.Equals(scope, "user", StringComparison.OrdinalIgnoreCase);

            if (isUserScope)
            {
                return RollbackUserScope(record);
            }

            if (_isPortableProvider())
            {
                return new RollbackStepResult(false, "Machine-wide startup rollback is disabled in Portable mode.");
            }

            if (record.AfterState == null)
                return new RollbackStepResult(false, "Missing recorded after-state for optimistic concurrency.");

            BatchStep? step = BuildElevatedRollbackStep(record);
            if (step == null)
                return new RollbackStepResult(false, "Insufficient metadata to build rollback batch step.");

            var outcome = await _elevationClient.ExecuteAsync(
                Guid.NewGuid(),
                new[] { step },
                requestRestorePoint: false,
                restorePointDescriptionKey: "TxRollbackStartup",
                ct).ConfigureAwait(false);

            return outcome.Status == BatchLaunchStatus.Completed && outcome.ExitCode == BatchElevatedRunner.ExitOk
                ? new RollbackStepResult(true)
                : new RollbackStepResult(false, outcome.Error ?? "Elevated startup rollback did not complete.");
        }

        private static RollbackStepResult RollbackUserScope(TransactionRecord record)
        {
            string entryName = record.Metadata != null && record.Metadata.TryGetValue("entryName", out string? name)
                ? name
                : string.Empty;
            if (string.IsNullOrWhiteSpace(entryName))
                return new RollbackStepResult(false, "Missing startup entry name in metadata.");

            string subKey = record.ActionId == BatchActionAllowlist.BootStartupFolderActionId
                ? ApprovedStartupFolderSubKey
                : (record.Metadata != null && record.Metadata.TryGetValue("view", out string? view) && view == "registry32"
                    ? ElevatedHelperValidation.ApprovedRun32SubKey
                    : ElevatedHelperValidation.ApprovedRunSubKey);

            byte[]? beforeBytes = record.BeforeState switch
            {
                StateValue.Missing => null,
                StateValue.Binary bin => Convert.FromBase64String(bin.Base64),
                _ => null
            };

            if (record.BeforeState is not (StateValue.Missing or StateValue.Binary))
                return new RollbackStepResult(false, "Unsupported user startup before-state.");

            bool ok = HardwareMonitorService.SetHkcuStartupApproved(subKey, entryName, beforeBytes, out string? error);
            return ok ? new RollbackStepResult(true) : new RollbackStepResult(false, error ?? "Failed to restore HKCU startup state.");
        }

        private static BatchStep? BuildElevatedRollbackStep(TransactionRecord record)
        {
            var meta = record.Metadata;
            if (meta == null) return null;

            if (record.ActionId == BatchActionAllowlist.BootRunApprovedActionId)
            {
                if (!meta.TryGetValue("view", out string? view) || !meta.TryGetValue("entryName", out string? entryName))
                    return null;
                object? approvedObj = record.BeforeState switch
                {
                    StateValue.Binary b => b.Base64,
                    StateValue.Missing => null,
                    _ => null
                };
                if (record.BeforeState is not (StateValue.Binary or StateValue.Missing))
                    return null;

                return new BatchStep(
                    "rb1",
                    BatchActionAllowlist.BootRunApprovedActionId,
                    record.TargetId,
                    record.AfterState!,
                    BuildParams(("view", view), ("valueName", entryName), ("approvedBytes", approvedObj)));
            }

            if (record.ActionId == BatchActionAllowlist.BootStartupFolderActionId)
            {
                if (!meta.TryGetValue("entryName", out string? fileName))
                    return null;
                object? approvedObj = record.BeforeState switch
                {
                    StateValue.Binary b => b.Base64,
                    StateValue.Missing => null,
                    _ => null
                };
                if (record.BeforeState is not (StateValue.Binary or StateValue.Missing))
                    return null;

                return new BatchStep(
                    "rb1",
                    BatchActionAllowlist.BootStartupFolderActionId,
                    record.TargetId,
                    record.AfterState!,
                    BuildParams(("fileName", fileName), ("approvedBytes", approvedObj)));
            }

            if (record.ActionId == BatchActionAllowlist.BootScheduledTaskActionId)
            {
                if (!meta.TryGetValue("taskPath", out string? taskPath))
                    return null;
                if (record.BeforeState is not StateValue.DWord dw)
                    return null;

                return new BatchStep(
                    "rb1",
                    BatchActionAllowlist.BootScheduledTaskActionId,
                    record.TargetId,
                    record.AfterState!,
                    BuildParams(("taskPath", taskPath), ("enabled", dw.Value != 0)));
            }

            return null;
        }

        private static IReadOnlyDictionary<string, JsonElement> BuildParams(params (string Key, object? Value)[] entries)
        {
            var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var (key, value) in entries)
                dict[key] = JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement.Clone();
            return dict;
        }
    }
}
