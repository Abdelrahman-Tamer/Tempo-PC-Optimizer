using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Tempo.Services.Elevation
{
    public sealed record BatchRunnerOptions(
        string? RootOverride = null,
        bool ApplyAcl = true,
        IReadOnlyDictionary<string, IBatchActionHandler>? Handlers = null,
        IRestorePointService? RestorePoints = null,
        Func<DateTimeOffset>? Clock = null);

    /// <summary>
    /// Elevated execution engine for Tempo.ElevatedHelper.
    /// Untrusted plan files are verified by constant-time SHA-256 against the
    /// launch argument, strictly parsed, checked against the locked 8-action
    /// allowlist + red-list, and guarded by optimistic concurrency before
    /// any mutation executes.
    /// </summary>
    public static class BatchElevatedRunner
    {
        public const int ExitOk = 0;
        public const int ExitPlanMissingOrExpired = 40;
        public const int ExitHashMismatch = 41;
        public const int ExitPlanRejected = 42;
        public const int ExitStepFailed = 43;
        public const int ExitResultWriteFailed = 44;
        public const int ExitChannelUnavailable = 45;

        private static readonly IReadOnlyDictionary<string, IBatchActionHandler> EmptyHandlers =
            new Dictionary<string, IBatchActionHandler>(StringComparer.Ordinal);

        public static int RunInitChannel(BatchRunnerOptions? options = null)
        {
            options ??= new BatchRunnerOptions();
            try
            {
                BatchPlanStore.EnsureBatchDirectoryElevated(options.RootOverride, options.ApplyAcl);
                return ExitOk;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return ExitChannelUnavailable;
            }
        }

        public static int Run(Guid planId, string expectedSha256, BatchRunnerOptions? options = null)
        {
            options ??= new BatchRunnerOptions();
            var clock = options.Clock ?? (() => DateTimeOffset.UtcNow);
            var handlers = options.Handlers ?? EmptyHandlers;
            bool allowTestHandlers = options.Handlers != null;
            DateTimeOffset started = clock();

            try
            {
                BatchPlanStore.EnsureBatchDirectoryElevated(options.RootOverride, options.ApplyAcl);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return ExitChannelUnavailable;
            }

            BatchPlanStore.CleanupStaleFiles(started, options.RootOverride);

            var readOutcome = BatchPlanStore.TryReadPlanBytes(planId, out byte[]? bytes, options.RootOverride);
            if (readOutcome == BatchPlanStore.PlanReadOutcome.Missing)
                return ExitPlanMissingOrExpired;
            if (readOutcome != BatchPlanStore.PlanReadOutcome.Ok || bytes == null)
            {
                BatchPlanStore.DeletePlan(planId, options.RootOverride);
                return ExitPlanRejected;
            }

            string actualSha = BatchPlanContract.Sha256Hex(bytes);
            bool hashMatches = BatchPlanContract.IsSha256Hex(expectedSha256)
                && CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(actualSha),
                    Encoding.ASCII.GetBytes(expectedSha256));
            if (!hashMatches)
            {
                BatchPlanStore.DeletePlan(planId, options.RootOverride);
                return ExitHashMismatch;
            }

            if (!BatchPlanContract.TryParsePlan(bytes, out var plan, out _)
                || plan == null || plan.PlanId != planId)
            {
                BatchPlanStore.DeletePlan(planId, options.RootOverride);
                return ExitPlanRejected;
            }

            if (started > plan.ExpiresUtc || plan.CreatedUtc > started + TimeSpan.FromMinutes(1))
            {
                BatchPlanStore.DeletePlan(planId, options.RootOverride);
                return ExitPlanMissingOrExpired;
            }

            if (!BatchActionAllowlist.ValidatePlan(plan, handlers, allowTestHandlers, out _))
            {
                BatchPlanStore.DeletePlan(planId, options.RootOverride);
                return ExitPlanRejected;
            }

            var outcome = new RestorePointOutcome(RestorePointStatus.NotRequested);
            if (plan.RequestRestorePoint)
            {
                if (options.RestorePoints != null)
                {
                    outcome = options.RestorePoints.TryBegin("Tempo: " + plan.RestorePointDescriptionKey);
                }
                else
                {
                    outcome = new RestorePointOutcome(RestorePointStatus.SkippedDisabled,
                        Warning: "Restore point handler not configured.");
                }
            }

            var results = new List<BatchStepResult>();
            bool stopped = false;
            foreach (var step in plan.Steps)
            {
                if (stopped)
                {
                    results.Add(new BatchStepResult(step.StepId, step.ActionId,
                        step.TargetId, BatchStepStatus.NotAttempted, null, null, null, null));
                    continue;
                }

                var handler = handlers[step.ActionId];
                StateValue before;
                try
                {
                    before = handler.CaptureBefore(step);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    results.Add(Failed(step, null, "capture-before-failed", ex.Message));
                    stopped = true;
                    continue;
                }

                if (!BatchPlanContract.StateValuesEqual(before, step.ExpectedBefore))
                {
                    results.Add(new BatchStepResult(step.StepId, step.ActionId,
                        step.TargetId, BatchStepStatus.Rejected, before, null,
                        "state-changed", "Current state differs from the recorded before-state."));
                    stopped = true;
                    continue;
                }

                try
                {
                    StateValue after = handler.Apply(step);
                    results.Add(new BatchStepResult(step.StepId, step.ActionId,
                        step.TargetId, BatchStepStatus.Applied, before, after, null, null));
                }
                catch (BatchStepException ex)
                {
                    results.Add(Failed(step, before, ex.ErrorCode, ex.Message));
                    stopped = true;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    results.Add(Failed(step, before, "action-failed", ex.Message));
                    stopped = true;
                }
            }

            if (outcome.SequenceNumber is long sequence && options.RestorePoints != null)
                options.RestorePoints.TryEnd(sequence);

            var result = new BatchResult(plan.PlanId, plan.TransactionId, outcome, results, started, clock());
            try
            {
                BatchPlanStore.WriteResult(result, options.RootOverride, options.ApplyAcl);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                BatchPlanStore.DeletePlan(planId, options.RootOverride);
                return ExitResultWriteFailed;
            }

            BatchPlanStore.DeletePlan(planId, options.RootOverride);
            return stopped ? ExitStepFailed : ExitOk;
        }

        private static BatchStepResult Failed(BatchStep step, StateValue? before, string errorCode, string message)
            => new(step.StepId, step.ActionId, step.TargetId,
                BatchStepStatus.Failed, before, null, errorCode,
                message.Length <= 512 ? message : message.Substring(0, 512));
    }
}
