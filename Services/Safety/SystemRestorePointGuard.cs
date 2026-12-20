using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;

namespace Tempo.Services.Safety
{
    public enum RestorePointGuardStatus
    {
        Ready,
        SkippedPortable,
        Blocked
    }

    public sealed record RestorePointGuardPlanResult(
        RestorePointGuardStatus Status,
        BatchPlan? Plan,
        string? BlockReason,
        RuntimeModeInfo RuntimeMode);

    public sealed record RestorePointRecordResult(
        bool Recorded,
        TransactionRecord? Record,
        string? Reason = null);

    public sealed record RestorePointGuardExecutionResult(
        RestorePointGuardStatus GuardStatus,
        BatchLaunchOutcome? LaunchOutcome,
        RestorePointRecordResult? LedgerRecord,
        string? BlockReason);

    /// <summary>
    /// Pre-mutation guard that prepares a BatchPlan for the locked
    /// system.restore-point.create action, enforces RuntimeModeDetector's
    /// Portable gate fail-closed without triggering UAC, and records created
    /// restore point metadata into the rollback ledger for Restore History.
    /// </summary>
    public sealed class SystemRestorePointGuard
    {
        public const string DefaultDescriptionKey = "TxRestorePointBeforeOptimization";
        public const string RestorePointCategory = "Safety";

        private readonly Func<RuntimeModeInfo> _runtimeModeProbe;
        private readonly Func<DateTimeOffset> _clock;

        public SystemRestorePointGuard(
            string? appExePathOverride = null,
            Func<DateTimeOffset>? clock = null)
            : this(() => RuntimeModeDetector.Detect(appExePathOverride), clock)
        {
        }

        public SystemRestorePointGuard(
            Func<RuntimeModeInfo>? runtimeModeProbe,
            Func<DateTimeOffset>? clock = null)
        {
            _runtimeModeProbe = runtimeModeProbe ?? (() => RuntimeModeDetector.Detect());
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
        }

        public RestorePointGuardPlanResult PrepareRestorePointPlan(
            Guid transactionId,
            string descriptionKey = DefaultDescriptionKey)
        {
            var runtime = _runtimeModeProbe();
            if (runtime.IsPortable)
            {
                return new RestorePointGuardPlanResult(
                    RestorePointGuardStatus.SkippedPortable,
                    null,
                    runtime.BlockReason ?? "Elevated restore point creation is disabled in Portable mode.",
                    runtime);
            }

            if (!runtime.CanElevate)
            {
                return new RestorePointGuardPlanResult(
                    RestorePointGuardStatus.Blocked,
                    null,
                    runtime.BlockReason ?? "Elevation is blocked by helper trust verification.",
                    runtime);
            }

            if (transactionId == Guid.Empty)
            {
                return new RestorePointGuardPlanResult(
                    RestorePointGuardStatus.Blocked,
                    null,
                    "TransactionId cannot be empty.",
                    runtime);
            }

            if (!BatchActionAllowlist.IsValidDescriptionKey(descriptionKey))
            {
                return new RestorePointGuardPlanResult(
                    RestorePointGuardStatus.Blocked,
                    null,
                    "Invalid restore point description key.",
                    runtime);
            }

            DateTimeOffset now = _clock();
            var step = new BatchStep(
                "s1",
                BatchActionAllowlist.RestorePointActionId,
                BatchActionAllowlist.RestorePointTargetId,
                new StateValue.Missing(),
                new Dictionary<string, JsonElement>(StringComparer.Ordinal));

            var plan = new BatchPlan(
                Guid.NewGuid(),
                transactionId,
                now,
                now + BatchPlanContract.MaxPlanLifetime,
                RequestRestorePoint: false,
                RestorePointDescriptionKey: descriptionKey,
                Steps: new[] { step });

            if (!BatchActionAllowlist.ValidatePlan(plan, out string planError))
            {
                return new RestorePointGuardPlanResult(
                    RestorePointGuardStatus.Blocked,
                    null,
                    planError,
                    runtime);
            }

            return new RestorePointGuardPlanResult(
                RestorePointGuardStatus.Ready,
                plan,
                null,
                runtime);
        }

        public async Task<RestorePointGuardExecutionResult> ExecuteAndRecordAsync(
            BatchElevationClient elevationClient,
            OptimizationTransactionEngine ledger,
            Guid batchGroupId,
            string descriptionKey = DefaultDescriptionKey,
            CancellationToken ct = default)
        {
            if (elevationClient == null) throw new ArgumentNullException(nameof(elevationClient));
            if (ledger == null) throw new ArgumentNullException(nameof(ledger));

            Guid transactionId = Guid.NewGuid();
            var prepared = PrepareRestorePointPlan(transactionId, descriptionKey);
            if (prepared.Status != RestorePointGuardStatus.Ready || prepared.Plan == null)
            {
                return new RestorePointGuardExecutionResult(
                    prepared.Status,
                    null,
                    null,
                    prepared.BlockReason);
            }

            var plan = prepared.Plan;
            var launchOutcome = await elevationClient.ExecuteAsync(
                plan.TransactionId,
                plan.Steps,
                plan.RequestRestorePoint,
                plan.RestorePointDescriptionKey,
                ct).ConfigureAwait(false);

            RestorePointRecordResult? recorded = null;
            if (launchOutcome.Status == BatchLaunchStatus.Completed && launchOutcome.Result != null)
            {
                var rpOutcome = ResolveRestorePointOutcome(launchOutcome.Result);
                recorded = await RecordOutcomeAsync(
                    ledger,
                    plan.TransactionId,
                    batchGroupId,
                    descriptionKey,
                    rpOutcome,
                    ct).ConfigureAwait(false);
            }

            return new RestorePointGuardExecutionResult(
                RestorePointGuardStatus.Ready,
                launchOutcome,
                recorded,
                launchOutcome.Error);
        }

        public async Task<RestorePointRecordResult> RecordOutcomeAsync(
            OptimizationTransactionEngine ledger,
            Guid transactionId,
            Guid batchGroupId,
            string descriptionKey,
            RestorePointOutcome outcome,
            CancellationToken ct = default)
        {
            if (ledger == null) throw new ArgumentNullException(nameof(ledger));
            if (outcome == null) throw new ArgumentNullException(nameof(outcome));

            if (outcome.Status != RestorePointStatus.CreatedOrRecent)
            {
                return new RestorePointRecordResult(
                    false,
                    null,
                    outcome.Warning ?? $"Restore point was not created ({outcome.Status}).");
            }

            var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["restorePointStatus"] = outcome.Status.ToString(),
                ["descriptionKey"] = descriptionKey
            };
            if (outcome.SequenceNumber.HasValue)
                metadata["sequenceNumber"] = outcome.SequenceNumber.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(outcome.Warning))
                metadata["warning"] = outcome.Warning;

            StateValue afterState = outcome.SequenceNumber.HasValue
                ? new StateValue.Text($"sequence:{outcome.SequenceNumber.Value}")
                : new StateValue.Text(outcome.Status.ToString());

            var record = new TransactionRecord(
                transactionId == Guid.Empty ? Guid.NewGuid() : transactionId,
                batchGroupId == Guid.Empty ? Guid.NewGuid() : batchGroupId,
                _clock(),
                RestorePointCategory,
                BatchActionAllowlist.RestorePointTargetId,
                BatchActionAllowlist.RestorePointActionId,
                string.IsNullOrWhiteSpace(descriptionKey) ? DefaultDescriptionKey : descriptionKey,
                new StateValue.Missing(),
                afterState,
                IsReversible: false,
                TransactionRecordStatus.Applied,
                Metadata: metadata);

            await ledger.RecordAsync(record, ct).ConfigureAwait(false);
            return new RestorePointRecordResult(true, record, null);
        }

        private static RestorePointOutcome ResolveRestorePointOutcome(BatchResult result)
        {
            if (result.RestorePoint.Status != RestorePointStatus.NotRequested)
                return result.RestorePoint;

            foreach (var step in result.Steps)
            {
                if (string.Equals(step.ActionId, BatchActionAllowlist.RestorePointActionId, StringComparison.Ordinal)
                    && step.Status == BatchStepStatus.Applied)
                {
                    long? seq = null;
                    if (step.After is StateValue.DWord dw)
                        seq = dw.Value;
                    else if (step.After is StateValue.Text txt
                             && txt.Value.StartsWith("sequence:", StringComparison.Ordinal)
                             && long.TryParse(txt.Value.Substring("sequence:".Length), out long parsed))
                        seq = parsed;

                    return new RestorePointOutcome(RestorePointStatus.CreatedOrRecent, seq);
                }
            }

            return result.RestorePoint;
        }
    }
}
