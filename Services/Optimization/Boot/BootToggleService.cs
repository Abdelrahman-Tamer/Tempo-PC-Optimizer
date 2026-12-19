using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;

namespace Tempo.Services.Optimization.Boot
{
    /// <summary>
    /// Applies boot toggles through the transaction engine. User-scope
    /// changes execute directly inside a write-ahead transaction;
    /// system-scope changes go through the Batch Elevated Helper with
    /// one UAC prompt and a restore point as step 0. Protected and
    /// read-only entries are refused here as well as in the UI and in
    /// the elevated handlers (defense in depth).
    /// </summary>
    public sealed class BootToggleService
    {
        private readonly IOptimizationTransactionEngine _engine;
        private readonly BatchLauncher _batch;
        private readonly IBootRegistryStore _registry;
        private readonly IScheduledTaskBootProvider _tasks;

        public BootToggleService(
            IOptimizationTransactionEngine? engine = null,
            BatchLauncher? batch = null,
            IBootRegistryStore? registry = null,
            IScheduledTaskBootProvider? tasks = null)
        {
            _registry = registry ?? new WindowsBootRegistryStore();
            _tasks = tasks ?? new ComScheduledTaskBootProvider();
            _engine = engine ?? new OptimizationTransactionEngine(
                BootStateRestorers.CreateAll(_registry, _tasks));
            _batch = batch ?? new BatchLauncher();
        }

        public BootPreview Preview(IReadOnlyList<BootToggleChange> changes)
        {
            var effective = Effective(changes);
            return new BootPreview(effective,
                effective.Any(c => c.Entry.Scope == BootScope.System),
                effective.Count(c =>
                    c.Entry.Classification == BootClassification.Caution));
        }

        private static List<BootToggleChange> Effective(
            IReadOnlyList<BootToggleChange> changes)
            => changes.Where(c => c.DesiredEnabled != c.Entry.IsEnabled)
                .GroupBy(c => c.Entry.Id, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.Last())
                .ToList();

        public async Task<BootApplyResult> ApplyAsync(
            IReadOnlyList<BootToggleChange> changes,
            CancellationToken ct = default)
        {
            var effective = Effective(changes);
            if (effective.Count == 0)
                return new BootApplyResult(BootApplyStatus.Applied, null);
            foreach (var change in effective)
            {
                if (!change.Entry.CanToggle)
                {
                    return new BootApplyResult(BootApplyStatus.Rejected, null,
                        "Protected or read-only entry: " + change.Entry.Name);
                }
            }

            var system = effective
                .Where(c => c.Entry.Scope == BootScope.System).ToList();
            var user = effective
                .Where(c => c.Entry.Scope == BootScope.User).ToList();

            // System first: if UAC is refused nothing else has run.
            if (system.Count > 0)
            {
                var systemResult = await ApplySystemAsync(system, ct)
                    .ConfigureAwait(false);
                if (systemResult.Status != BootApplyStatus.Applied)
                    return systemResult;
                if (user.Count == 0)
                    return systemResult;
            }
            return await ApplyUserAsync(user, ct).ConfigureAwait(false);
        }

        private async Task<BootApplyResult> ApplySystemAsync(
            List<BootToggleChange> changes, CancellationToken ct)
        {
            await using var scope = await _engine.BeginAsync(
                new TransactionRequest("TxTitleBootToggle", null, "Slice3",
                    RestorePointMode: RestorePointMode.DeferredToElevatedHelper),
                ct).ConfigureAwait(false);
            var steps = new List<BatchStep>();
            int index = 0;
            foreach (var change in changes)
            {
                var (actionId, targetId, before, after) = Describe(change);
                await scope.RecordAsync(new StateChangeEntry(
                    actionId, targetId, before, AfterState: null,
                    IsReversible: true,
                    DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
                steps.Add(new BatchStep("s" + (++index), actionId, targetId,
                    before, ParametersFor(change, after)));
            }
            var outcome = await _batch.ExecuteAsync(scope, steps,
                requestRestorePoint: true, "TxRestorePointBatch", ct)
                .ConfigureAwait(false);
            return outcome.Status switch
            {
                BatchLaunchStatus.Completed => new BootApplyResult(
                    outcome.Result != null && outcome.Result.Steps.Any(s =>
                        s.Status != BatchStepStatus.Applied)
                        ? BootApplyStatus.PartiallyApplied
                        : BootApplyStatus.Applied,
                    scope.TransactionId, null, outcome.PortableWarning),
                BatchLaunchStatus.Cancelled => new BootApplyResult(
                    BootApplyStatus.Cancelled, scope.TransactionId, null,
                    outcome.PortableWarning),
                BatchLaunchStatus.Rejected => new BootApplyResult(
                    BootApplyStatus.Rejected, scope.TransactionId,
                    outcome.Error, outcome.PortableWarning),
                BatchLaunchStatus.FailedToLaunch => new BootApplyResult(
                    BootApplyStatus.Failed, scope.TransactionId,
                    outcome.Error, outcome.PortableWarning),
                _ => new BootApplyResult(BootApplyStatus.UnknownOutcome,
                    scope.TransactionId, outcome.Error,
                    outcome.PortableWarning)
            };
        }

        private async Task<BootApplyResult> ApplyUserAsync(
            List<BootToggleChange> changes, CancellationToken ct)
        {
            await using var scope = await _engine.BeginAsync(
                new TransactionRequest("TxTitleBootToggle", null, "Slice3",
                    RestorePointMode: RestorePointMode.NotRequested),
                ct).ConfigureAwait(false);
            foreach (var change in changes)
            {
                var (actionId, targetId, before, _) = Describe(change);
                await scope.RecordAsync(new StateChangeEntry(
                    actionId, targetId, before, AfterState: null,
                    IsReversible: true,
                    DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
            }
            bool anyFailed = false;
            foreach (var change in changes)
            {
                if (anyFailed)
                    break;
                var (actionId, targetId, _, after) = Describe(change);
                try
                {
                    ApplyUserChange(change, after);
                    await scope.MarkAppliedAsync(actionId, targetId, after, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    anyFailed = true;
                    await scope.MarkFailedAsync(actionId, targetId,
                        ex.Message, ct).ConfigureAwait(false);
                }
            }
            var status = await scope.CommitAsync(ct).ConfigureAwait(false);
            return new BootApplyResult(
                status == TransactionStatus.Committed
                    ? BootApplyStatus.Applied
                    : BootApplyStatus.PartiallyApplied,
                scope.TransactionId);
        }

        private void ApplyUserChange(BootToggleChange change, StateValue after)
        {
            var entry = change.Entry;
            switch (entry.Source)
            {
                case BootSourceKind.RegistryRun:
                    _registry.WriteApproved(RegistryHive.CurrentUser,
                        entry.View == "32"
                            ? BootApprovedKind.Run32 : BootApprovedKind.Run,
                        entry.Key, ApprovedBytesFrom(after));
                    break;
                case BootSourceKind.StartupFolder:
                    _registry.WriteApproved(RegistryHive.CurrentUser,
                        BootApprovedKind.StartupFolder, entry.Key,
                        ApprovedBytesFrom(after));
                    break;
                case BootSourceKind.ScheduledTask:
                    _tasks.SetEnabled(entry.Key, change.DesiredEnabled);
                    break;
                default:
                    throw new InvalidOperationException(
                        "Read-only boot source cannot be toggled.");
            }
        }

        internal static byte[]? ApprovedBytesFrom(StateValue value)
            => value is StateValue.Binary binary
                ? Convert.FromBase64String(binary.Base64) : null;

        internal static (string ActionId, string TargetId,
            StateValue Before, StateValue After) Describe(
            BootToggleChange change)
        {
            var entry = change.Entry;
            string actionId = entry.Source switch
            {
                BootSourceKind.RegistryRun =>
                    BatchActionAllowlist.BootRunApprovedActionId,
                BootSourceKind.StartupFolder =>
                    BatchActionAllowlist.BootStartupFolderActionId,
                BootSourceKind.ScheduledTask =>
                    BatchActionAllowlist.BootScheduledTaskActionId,
                _ => throw new InvalidOperationException(
                    "Read-only boot source has no action.")
            };
            if (entry.Source == BootSourceKind.ScheduledTask)
            {
                return (actionId, BootTargetId.ForEntry(entry),
                    new StateValue.DWord(entry.IsEnabled ? 1u : 0u),
                    new StateValue.DWord(change.DesiredEnabled ? 1u : 0u));
            }
            byte[] afterBytes = BootEntryFactory.BuildApprovedBytes(
                entry.ApprovedBytes, change.DesiredEnabled);
            return (actionId, BootTargetId.ForEntry(entry),
                BootBatchParameters.ApprovedState(entry.ApprovedBytes),
                BootBatchParameters.ApprovedState(afterBytes));
        }

        internal static IReadOnlyDictionary<string, JsonElement>
            ParametersFor(BootToggleChange change, StateValue after)
        {
            var entry = change.Entry;
            var parameters = new Dictionary<string, JsonElement>(
                StringComparer.Ordinal);
            JsonElement Element(string json)
                => JsonDocument.Parse(json).RootElement.Clone();
            string Quoted(string value)
                => JsonSerializer.Serialize(value);
            switch (entry.Source)
            {
                case BootSourceKind.RegistryRun:
                    parameters["view"] = Element(Quoted(
                        entry.View == "32" ? "registry32" : "registry64"));
                    parameters["valueName"] = Element(Quoted(entry.Key));
                    parameters["approvedBytes"] = ApprovedElement(after);
                    break;
                case BootSourceKind.StartupFolder:
                    parameters["fileName"] = Element(Quoted(entry.Key));
                    parameters["approvedBytes"] = ApprovedElement(after);
                    break;
                case BootSourceKind.ScheduledTask:
                    parameters["taskPath"] = Element(Quoted(entry.Key));
                    parameters["enabled"] = Element(
                        change.DesiredEnabled ? "true" : "false");
                    break;
            }
            return parameters;

            JsonElement ApprovedElement(StateValue value)
                => value is StateValue.Binary binary
                    ? Element(Quoted(binary.Base64))
                    : Element("null");
        }
    }

    /// <summary>
    /// Production restorers for the three boot actions. User-scope
    /// entries restore directly; system-scope entries restore through
    /// one grouped batch (one UAC) via IGroupedStateRestorer.
    /// Idempotent: writing Before over Before is a no-op.
    /// </summary>
    public static class BootStateRestorers
    {
        public static IReadOnlyList<IStateRestorer> CreateAll(
            IBootRegistryStore? registry = null,
            IScheduledTaskBootProvider? tasks = null,
            BatchLauncher? batch = null)
        {
            registry ??= new WindowsBootRegistryStore();
            tasks ??= new ComScheduledTaskBootProvider();
            batch ??= new BatchLauncher();
            return new IStateRestorer[]
            {
                new BootRestorer(
                    BatchActionAllowlist.BootRunApprovedActionId,
                    registry, tasks, batch),
                new BootRestorer(
                    BatchActionAllowlist.BootStartupFolderActionId,
                    registry, tasks, batch),
                new BootRestorer(
                    BatchActionAllowlist.BootScheduledTaskActionId,
                    registry, tasks, batch)
            };
        }

        private sealed class BootRestorer : IGroupedStateRestorer
        {
            private readonly IBootRegistryStore _registry;
            private readonly IScheduledTaskBootProvider _tasks;
            private readonly BatchLauncher _batch;

            internal BootRestorer(string actionId,
                IBootRegistryStore registry,
                IScheduledTaskBootProvider tasks, BatchLauncher batch)
            {
                ActionId = actionId;
                _registry = registry;
                _tasks = tasks;
                _batch = batch;
            }

            public string ActionId { get; }
            public string GroupKey => "boot-system";

            public async Task<RestoreEntryResult> RestoreAsync(
                StateChangeEntry entry, CancellationToken ct)
            {
                if (!BootTargetId.TryParse(entry.TargetId, out _,
                        out string scope, out _, out _))
                    return new RestoreEntryResult(false, "Bad boot target.");
                if (scope == "system")
                {
                    var results = await RestoreGroupAsync(
                        Guid.Empty, new[] { entry }, ct)
                        .ConfigureAwait(false);
                    return results.TryGetValue(
                        entry.ActionId + "\n" + entry.TargetId,
                        out var result)
                        ? result
                        : new RestoreEntryResult(false, "No result.");
                }
                try
                {
                    RestoreUser(entry);
                    return new RestoreEntryResult(true);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    return new RestoreEntryResult(false, ex.Message);
                }
            }

            public async Task<IReadOnlyDictionary<string, RestoreEntryResult>>
                RestoreGroupAsync(Guid transactionId,
                    IReadOnlyList<StateChangeEntry> entries,
                    CancellationToken ct)
            {
                var results = new Dictionary<string, RestoreEntryResult>(
                    StringComparer.Ordinal);
                var systemEntries = new List<StateChangeEntry>();
                foreach (var entry in entries)
                {
                    if (BootTargetId.TryParse(entry.TargetId, out _,
                            out string scope, out _, out _)
                        && scope == "user")
                    {
                        results[entry.ActionId + "\n" + entry.TargetId]
                            = await RestoreAsync(entry, ct)
                                .ConfigureAwait(false);
                    }
                    else
                    {
                        systemEntries.Add(entry);
                    }
                }
                if (systemEntries.Count == 0)
                    return results;

                var steps = new List<BatchStep>();
                int index = 0;
                foreach (var entry in systemEntries)
                {
                    steps.Add(new BatchStep("r" + (++index), entry.ActionId,
                        entry.TargetId, ExpectedBeforeForRestore(entry),
                        ParametersForRestore(entry)));
                }
                var outcome = await _batch.ExecuteStandaloneAsync(
                    transactionId, steps, requestRestorePoint: true,
                    "TxRestorePointBatch", ct).ConfigureAwait(false);
                if (outcome.Result == null)
                {
                    foreach (var entry in systemEntries)
                    {
                        results[entry.ActionId + "\n" + entry.TargetId]
                            = new RestoreEntryResult(false,
                                outcome.Error
                                ?? "Grouped rollback did not complete: "
                                   + outcome.Status);
                    }
                    return results;
                }
                foreach (var step in outcome.Result.Steps)
                {
                    results[step.ActionId + "\n" + step.TargetId]
                        = step.Status == BatchStepStatus.Applied
                            ? new RestoreEntryResult(true)
                            : new RestoreEntryResult(false,
                                step.Error ?? step.ErrorCode
                                ?? "Rollback step " + step.Status);
                }
                return results;
            }

            private void RestoreUser(StateChangeEntry entry)
            {
                if (!BootTargetId.TryParse(entry.TargetId, out string kind,
                        out _, out string view, out string key))
                    throw new InvalidOperationException("Bad boot target.");
                switch (kind)
                {
                    case "run":
                        _registry.WriteApproved(RegistryHive.CurrentUser,
                            view == "32"
                                ? BootApprovedKind.Run32
                                : BootApprovedKind.Run,
                            key,
                            BootToggleService.ApprovedBytesFrom(
                                entry.BeforeState));
                        break;
                    case "folder":
                        _registry.WriteApproved(RegistryHive.CurrentUser,
                            BootApprovedKind.StartupFolder, key,
                            BootToggleService.ApprovedBytesFrom(
                                entry.BeforeState));
                        break;
                    case "task":
                        bool enabled = entry.BeforeState
                            is StateValue.DWord dword && dword.Value != 0;
                        _tasks.SetEnabled(key, enabled);
                        break;
                    default:
                        throw new InvalidOperationException(
                            "Unknown boot target kind.");
                }
            }

            /// <summary>Recorded entries have no AfterState yet
            /// (write-ahead). A scheduled task handler requires a
            /// DWord expectedBefore, so read the task's current
            /// Enabled state; fall back to BeforeState, never
            /// Missing. Other kinds keep AfterState-or-Missing.</summary>
            private StateValue ExpectedBeforeForRestore(
                StateChangeEntry entry)
            {
                if (entry.AfterState != null)
                    return entry.AfterState;
                if (BootTargetId.TryParse(entry.TargetId,
                        out string kind, out _, out _, out string key)
                    && kind == "task")
                {
                    var task = _tasks.TryGetTask(key);
                    if (task != null)
                        return new StateValue.DWord(
                            task.Enabled ? 1u : 0u);
                    if (entry.BeforeState is StateValue.DWord before)
                        return before;
                    return new StateValue.DWord(0u);
                }
                return new StateValue.Missing();
            }

            private static IReadOnlyDictionary<string, JsonElement>
                ParametersForRestore(StateChangeEntry entry)
            {
                BootTargetId.TryParse(entry.TargetId, out string kind,
                    out _, out string view, out string key);
                var parameters = new Dictionary<string, JsonElement>(
                    StringComparer.Ordinal);
                JsonElement Element(string json)
                    => JsonDocument.Parse(json).RootElement.Clone();
                string Quoted(string value) => JsonSerializer.Serialize(value);
                JsonElement Approved()
                    => entry.BeforeState is StateValue.Binary binary
                        ? Element(Quoted(binary.Base64))
                        : Element("null");
                switch (kind)
                {
                    case "run":
                        parameters["view"] = Element(Quoted(
                            view == "32" ? "registry32" : "registry64"));
                        parameters["valueName"] = Element(Quoted(key));
                        parameters["approvedBytes"] = Approved();
                        break;
                    case "folder":
                        parameters["fileName"] = Element(Quoted(key));
                        parameters["approvedBytes"] = Approved();
                        break;
                    case "task":
                        bool enabled = entry.BeforeState
                            is StateValue.DWord dword && dword.Value != 0;
                        parameters["taskPath"] = Element(Quoted(key));
                        parameters["enabled"] = Element(
                            enabled ? "true" : "false");
                        break;
                }
                return parameters;
            }
        }
    }
}
