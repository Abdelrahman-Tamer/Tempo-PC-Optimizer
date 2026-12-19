using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;

namespace Tempo.Services.Optimization.Privacy
{
    public enum TweakApplyStatus
    {
        Applied,
        PartiallyApplied,
        Cancelled,
        Rejected,
        Failed,
        UnknownOutcome
    }

    public sealed record TweakPreviewLine(
        PrivacyTweak Tweak,
        TweakSnapshot Before,
        IReadOnlyList<string> DiffLines);

    /// <summary>Preview is a contract for the exact selection and
    /// exact before-state scanned; applying a stale preview (state
    /// changed since) is rejected, never silently re-based.</summary>
    public sealed record TweakPreview(
        IReadOnlyList<TweakPreviewLine> Lines,
        bool HasSystem,
        bool HasUser,
        bool RequiresSignOut)
    {
        public bool IsEmpty => Lines.Count == 0;
    }

    public sealed record TweakApplyResult(
        TweakApplyStatus Status,
        Guid? TransactionId = null,
        string? Error = null,
        bool PortableWarning = false);

    /// <summary>
    /// Reads tweak states from the device, builds diff previews, and
    /// applies through the transaction engine. User-scope tweaks run
    /// directly in one write-ahead transaction; system-scope tweaks
    /// go through the Batch Elevated Helper (one UAC, restore point
    /// deferred to the helper). Mixed selection = two transactions,
    /// system first; a refused UAC stops everything. External policy
    /// is read-only (ManagedByPolicy) — Tempo only ever writes over
    /// Missing/Custom user values and Missing system values, and its
    /// own applied system values roll back from Restore History.
    /// </summary>
    public sealed class TweakExecutor
    {
        public const string UserActionId = "privacy.user-tweak.set";

        private readonly IOptimizationTransactionEngine _engine;
        private readonly BatchLauncher _batch;
        private readonly ITweakRegistryStore _store;
        private readonly Action _notifyVisualEffects;

        public TweakExecutor(
            IOptimizationTransactionEngine? engine = null,
            BatchLauncher? batch = null,
            ITweakRegistryStore? store = null,
            Action? notifyVisualEffects = null)
        {
            _store = store ?? new WindowsTweakRegistryStore();
            _batch = batch ?? new BatchLauncher();
            _notifyVisualEffects = notifyVisualEffects
                ?? WindowsVisualEffectsNotifier.Notify;
            _engine = engine ?? new OptimizationTransactionEngine(
                PrivacyStateRestorers.CreateAll(_store, _batch,
                    _notifyVisualEffects));
        }

        public TweakSnapshot ReadSnapshot(PrivacyTweak tweak)
        {
            var values = new Dictionary<string, string?>(
                StringComparer.Ordinal);
            foreach (var spec in tweak.Values)
            {
                values[spec.Name] = _store.Read(spec.Hive, spec.SubKey,
                    spec.Name);
            }
            return new TweakSnapshot(tweak, values);
        }

        public async Task<IReadOnlyList<TweakState>> ReadStatesAsync(
            CancellationToken ct = default)
        {
            var states = new List<TweakState>();
            HashSet<string>? tempoOwned = null;
            foreach (var tweak in TweakCatalog.All)
            {
                TweakSnapshot snapshot;
                try
                {
                    snapshot = ReadSnapshot(tweak);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    var empty = new TweakSnapshot(tweak,
                        tweak.Values.ToDictionary(v => v.Name,
                            _ => (string?)null, StringComparer.Ordinal));
                    states.Add(new TweakState(tweak,
                        TweakStateKind.Unknown, empty));
                    continue;
                }
                TweakStateKind kind;
                if (tweak.Scope == TweakScope.System)
                {
                    if (snapshot.AllMissing)
                    {
                        kind = TweakStateKind.NotApplied;
                    }
                    else if (snapshot.IsApplied)
                    {
                        tempoOwned ??= await TempoOwnedSystemTweaksAsync(ct)
                            .ConfigureAwait(false);
                        kind = tempoOwned.Contains(tweak.Id)
                            ? TweakStateKind.Applied
                            : TweakStateKind.ManagedByPolicy;
                    }
                    else
                    {
                        // A policy value Tempo did not write (or no
                        // longer matches what Tempo wrote): external
                        // policy wins, read-only.
                        kind = TweakStateKind.ManagedByPolicy;
                    }
                }
                else if (IsPolicyManaged(tweak))
                {
                    kind = TweakStateKind.ManagedByPolicy;
                }
                else if (snapshot.IsApplied)
                {
                    kind = TweakStateKind.Applied;
                }
                else if (snapshot.AllMissing)
                {
                    kind = TweakStateKind.NotApplied;
                }
                else
                {
                    kind = TweakStateKind.Custom;
                }
                states.Add(new TweakState(tweak, kind, snapshot));
            }
            return states;
        }

        /// <summary>System tweaks whose current applied values Tempo
        /// itself wrote, per the ledger: a non-rolled-back entry for
        /// the tweak whose AfterState is the applied snapshot.</summary>
        private async Task<HashSet<string>> TempoOwnedSystemTweaksAsync(
            CancellationToken ct)
        {
            var owned = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var summaries = await _engine.ListAsync(ct)
                    .ConfigureAwait(false);
                foreach (var summary in summaries)
                {
                    if (summary.Status != TransactionStatus.Committed
                        && summary.Status
                            != TransactionStatus.PartiallyApplied)
                        continue;
                    var tx = await _engine.GetAsync(
                        summary.TransactionId, ct).ConfigureAwait(false);
                    if (tx == null)
                        continue;
                    foreach (var entry in tx.Entries)
                    {
                        if (entry.ActionId
                                != BatchActionAllowlist
                                    .PrivacySystemTweakActionId
                            || entry.StepStatus
                                != EntryStepStatus.Applied
                            || entry.RollbackStatus
                                == EntryRollbackStatus.Succeeded)
                            continue;
                        var tweak = TweakCatalog.FindSystem(
                            entry.TargetId);
                        if (tweak != null && entry.AfterState != null
                            && SnapshotEquals(tweak, entry.AfterState,
                                TweakSnapshotCodec.AppliedValues(tweak)))
                        {
                            owned.Add(tweak.Id);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException
                and not OperationCanceledException)
            {
                // Ledger unreadable: applied system values classify
                // as ManagedByPolicy (read-only) rather than claiming
                // ownership we cannot prove.
            }
            return owned;
        }

        private static bool SnapshotEquals(PrivacyTweak tweak,
            StateValue state,
            IReadOnlyDictionary<string, string?> expected)
        {
            try
            {
                var actual = TweakSnapshotCodec.FromState(tweak, state);
                return tweak.Values.All(spec =>
                    string.Equals(
                        actual.TryGetValue(spec.Name, out var value)
                            ? value : null,
                        expected.TryGetValue(spec.Name, out var want)
                            ? want : null,
                        StringComparison.Ordinal));
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private bool IsPolicyManaged(PrivacyTweak tweak)
        {
            var policy = tweak.PolicyOverride;
            if (policy == null)
                return false;
            foreach (var hive in new[]
                     {
                         RegistryHive.LocalMachine,
                         RegistryHive.CurrentUser
                     })
            {
                string? value;
                try
                {
                    value = _store.Read(hive, policy.SubKey, policy.Name);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    continue;
                }
                if (value == null)
                    continue;
                if (policy.ManagingValues == null)
                    return true;
                if (TweakSnapshotCodec.TryParseDWord(value, out uint n)
                    && policy.ManagingValues.Contains(n))
                    return true;
            }
            return false;
        }

        public TweakPreview Preview(IReadOnlyList<TweakState> states,
            IReadOnlyList<string> selectedIds)
        {
            var lines = new List<TweakPreviewLine>();
            foreach (string id in selectedIds.Distinct(
                         StringComparer.Ordinal))
            {
                var state = states.FirstOrDefault(s => s.Tweak.Id == id);
                if (state == null || !state.CanApply)
                    continue;
                var diff = new List<string>();
                foreach (var spec in state.Tweak.Values)
                {
                    string? before = state.Snapshot.Values
                        .TryGetValue(spec.Name, out var value)
                        ? value : null;
                    diff.Add(spec.Name + ": " + Display(before)
                        + " -> " + Display(spec.AppliedEncoded));
                }
                lines.Add(new TweakPreviewLine(state.Tweak,
                    state.Snapshot, diff));
            }
            return new TweakPreview(lines,
                lines.Any(l => l.Tweak.Scope == TweakScope.System),
                lines.Any(l => l.Tweak.Scope == TweakScope.User),
                lines.Any(l => l.Tweak.RequiresSignOut));
        }

        private static string Display(string? encoded)
            => encoded == null
                ? "(missing)"
                : encoded.Length >= 2 && encoded[1] == ':'
                    ? encoded.Substring(2)
                    : encoded;

        public async Task<TweakApplyResult> ApplyAsync(
            TweakPreview preview, CancellationToken ct = default)
        {
            if (preview.IsEmpty)
                return new TweakApplyResult(TweakApplyStatus.Applied);
            // Re-read: a stale preview or a policy that appeared
            // since scanning rejects instead of overwriting.
            var current = await ReadStatesAsync(ct).ConfigureAwait(false);
            foreach (var line in preview.Lines)
            {
                var state = current.First(s => s.Tweak.Id == line.Tweak.Id);
                if (!state.CanApply)
                {
                    return new TweakApplyResult(
                        TweakApplyStatus.Rejected, null,
                        "Tweak is no longer applicable: " + line.Tweak.Id
                        + " (" + state.Kind + ").");
                }
                if (!SnapshotsEqual(line.Before, state.Snapshot))
                {
                    return new TweakApplyResult(
                        TweakApplyStatus.Rejected, null,
                        "State changed since preview: " + line.Tweak.Id
                        + ". Scan again.");
                }
            }

            var system = preview.Lines
                .Where(l => l.Tweak.Scope == TweakScope.System).ToList();
            var user = preview.Lines
                .Where(l => l.Tweak.Scope == TweakScope.User).ToList();

            // System first: if UAC is refused nothing else has run.
            if (system.Count > 0)
            {
                var systemResult = await ApplySystemAsync(system, ct)
                    .ConfigureAwait(false);
                if (systemResult.Status != TweakApplyStatus.Applied)
                    return systemResult;
                if (user.Count == 0)
                    return systemResult;
            }
            return await ApplyUserAsync(user, ct).ConfigureAwait(false);
        }

        private static bool SnapshotsEqual(TweakSnapshot left,
            TweakSnapshot right)
            => left.Tweak.Values.All(spec => string.Equals(
                left.Values.TryGetValue(spec.Name, out var a) ? a : null,
                right.Values.TryGetValue(spec.Name, out var b) ? b : null,
                StringComparison.Ordinal));

        private async Task<TweakApplyResult> ApplySystemAsync(
            List<TweakPreviewLine> lines, CancellationToken ct)
        {
            await using var scope = await _engine.BeginAsync(
                new TransactionRequest("TxTitlePrivacyTweaks", null,
                    "Slice5",
                    RestorePointMode:
                        RestorePointMode.DeferredToElevatedHelper),
                ct).ConfigureAwait(false);
            var steps = new List<BatchStep>();
            int index = 0;
            foreach (var line in lines)
            {
                await scope.RecordAsync(new StateChangeEntry(
                    BatchActionAllowlist.PrivacySystemTweakActionId,
                    line.Tweak.Id, line.Before.ToStateValue(),
                    AfterState: null, IsReversible: true,
                    DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
                steps.Add(new BatchStep("s" + (++index),
                    BatchActionAllowlist.PrivacySystemTweakActionId,
                    line.Tweak.Id, line.Before.ToStateValue(),
                    PrivacyBatchParameters.For(line.Tweak, "apply",
                        TweakSnapshotCodec.AppliedValues(line.Tweak))));
            }
            var outcome = await _batch.ExecuteAsync(scope, steps,
                requestRestorePoint: true, "TxRestorePointBatch", ct)
                .ConfigureAwait(false);
            return outcome.Status switch
            {
                BatchLaunchStatus.Completed => new TweakApplyResult(
                    outcome.Result != null && outcome.Result.Steps.Any(s =>
                        s.Status != BatchStepStatus.Applied)
                        ? TweakApplyStatus.PartiallyApplied
                        : TweakApplyStatus.Applied,
                    scope.TransactionId, null, outcome.PortableWarning),
                BatchLaunchStatus.Cancelled => new TweakApplyResult(
                    TweakApplyStatus.Cancelled, scope.TransactionId, null,
                    outcome.PortableWarning),
                BatchLaunchStatus.Rejected => new TweakApplyResult(
                    TweakApplyStatus.Rejected, scope.TransactionId,
                    outcome.Error, outcome.PortableWarning),
                BatchLaunchStatus.FailedToLaunch => new TweakApplyResult(
                    TweakApplyStatus.Failed, scope.TransactionId,
                    outcome.Error, outcome.PortableWarning),
                _ => new TweakApplyResult(TweakApplyStatus.UnknownOutcome,
                    scope.TransactionId, outcome.Error,
                    outcome.PortableWarning)
            };
        }

        private async Task<TweakApplyResult> ApplyUserAsync(
            List<TweakPreviewLine> lines, CancellationToken ct)
        {
            await using var scope = await _engine.BeginAsync(
                new TransactionRequest("TxTitlePrivacyTweaks", null,
                    "Slice5",
                    RestorePointMode: RestorePointMode.NotRequested),
                ct).ConfigureAwait(false);
            foreach (var line in lines)
            {
                await scope.RecordAsync(new StateChangeEntry(
                    UserActionId, line.Tweak.Id,
                    line.Before.ToStateValue(), AfterState: null,
                    IsReversible: true, DateTimeOffset.UtcNow), ct)
                    .ConfigureAwait(false);
            }
            bool anyFailed = false;
            foreach (var line in lines)
            {
                if (anyFailed)
                    break;
                try
                {
                    foreach (var spec in line.Tweak.Values)
                    {
                        _store.Write(spec.Hive, spec.SubKey, spec.Name,
                            spec.AppliedEncoded);
                    }
                    var after = new TweakSnapshot(line.Tweak,
                        TweakSnapshotCodec.AppliedValues(line.Tweak));
                    await scope.MarkAppliedAsync(UserActionId,
                        line.Tweak.Id, after.ToStateValue(), ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    anyFailed = true;
                    await scope.MarkFailedAsync(UserActionId, line.Tweak.Id,
                        ex.Message, ct).ConfigureAwait(false);
                }
            }
            var status = await scope.CommitAsync(ct)
                .ConfigureAwait(false);
            if (lines.Any(l => l.Tweak.Id == TweakCatalog.VisualEffectsId))
                _notifyVisualEffects();
            return new TweakApplyResult(
                status == TransactionStatus.Committed
                    ? TweakApplyStatus.Applied
                    : TweakApplyStatus.PartiallyApplied,
                scope.TransactionId);
        }
    }

    internal static class PrivacyBatchParameters
    {
        internal static IReadOnlyDictionary<string, JsonElement> For(
            PrivacyTweak tweak, string mode,
            IReadOnlyDictionary<string, string?> desired)
        {
            JsonElement Element(string json)
                => JsonDocument.Parse(json).RootElement.Clone();
            return new Dictionary<string, JsonElement>(
                StringComparer.Ordinal)
            {
                ["tweakId"] = Element(JsonSerializer.Serialize(tweak.Id)),
                ["mode"] = Element(JsonSerializer.Serialize(mode)),
                ["desiredState"] = Element(JsonSerializer.Serialize(
                    TweakSnapshotCodec.Encode(desired)))
            };
        }
    }

    /// <summary>Best-effort WM_SETTINGCHANGE broadcast so Explorer
    /// picks up transparency/animation changes without being killed.
    /// The UI still honestly says sign-out/Explorer restart may be
    /// needed for the full effect.</summary>
    internal static class WindowsVisualEffectsNotifier
    {
        private const int HwndBroadcast = 0xffff;
        private const uint WmSettingChange = 0x001A;
        private const uint SmtoAbortIfHung = 0x0002;

        [DllImport("user32.dll", CharSet = CharSet.Unicode,
            SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd,
            uint msg, IntPtr wParam, string lParam, uint flags,
            uint timeout, out IntPtr result);

        internal static void Notify()
        {
            try
            {
                SendMessageTimeout((IntPtr)HwndBroadcast,
                    WmSettingChange, IntPtr.Zero, "ImmersiveColorSet",
                    SmtoAbortIfHung, 1000, out _);
                SendMessageTimeout((IntPtr)HwndBroadcast,
                    WmSettingChange, IntPtr.Zero, "WindowMetrics",
                    SmtoAbortIfHung, 1000, out _);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Notification is best-effort; the registry values
                // are already written and rollback stays available.
            }
        }
    }

    /// <summary>Production restorers: user tweaks restore directly
    /// (byte/kind exact, Missing deletes); system tweaks restore
    /// through one grouped batch (one UAC).</summary>
    public static class PrivacyStateRestorers
    {
        public static IReadOnlyList<IStateRestorer> CreateAll(
            ITweakRegistryStore? store = null,
            BatchLauncher? batch = null,
            Action? notifyVisualEffects = null)
        {
            store ??= new WindowsTweakRegistryStore();
            batch ??= new BatchLauncher();
            notifyVisualEffects ??= WindowsVisualEffectsNotifier.Notify;
            return new IStateRestorer[]
            {
                new UserTweakRestorer(store, notifyVisualEffects),
                new SystemTweakRestorer(store, batch)
            };
        }

        private sealed class UserTweakRestorer : IStateRestorer
        {
            private readonly ITweakRegistryStore _store;
            private readonly Action _notifyVisualEffects;

            internal UserTweakRestorer(ITweakRegistryStore store,
                Action notifyVisualEffects)
            {
                _store = store;
                _notifyVisualEffects = notifyVisualEffects;
            }

            public string ActionId => TweakExecutor.UserActionId;

            public Task<RestoreEntryResult> RestoreAsync(
                StateChangeEntry entry, CancellationToken ct)
            {
                try
                {
                    var tweak = TweakCatalog.Find(entry.TargetId);
                    if (tweak == null
                        || tweak.Scope != TweakScope.User)
                    {
                        return Task.FromResult(new RestoreEntryResult(
                            false, "Unknown user tweak: "
                            + entry.TargetId));
                    }
                    var before = TweakSnapshotCodec.FromState(tweak,
                        entry.BeforeState);
                    foreach (var spec in tweak.Values)
                    {
                        _store.Write(spec.Hive, spec.SubKey, spec.Name,
                            before.TryGetValue(spec.Name, out var value)
                                ? value : null);
                    }
                    if (tweak.Id == TweakCatalog.VisualEffectsId)
                        _notifyVisualEffects();
                    return Task.FromResult(new RestoreEntryResult(true));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    return Task.FromResult(
                        new RestoreEntryResult(false, ex.Message));
                }
            }
        }

        private sealed class SystemTweakRestorer : IGroupedStateRestorer
        {
            private readonly ITweakRegistryStore _store;
            private readonly BatchLauncher _batch;

            internal SystemTweakRestorer(ITweakRegistryStore store,
                BatchLauncher batch)
            {
                _store = store;
                _batch = batch;
            }

            public string ActionId =>
                BatchActionAllowlist.PrivacySystemTweakActionId;

            public string GroupKey => "privacy-system";

            public async Task<RestoreEntryResult> RestoreAsync(
                StateChangeEntry entry, CancellationToken ct)
            {
                var results = await RestoreGroupAsync(Guid.Empty,
                    new[] { entry }, ct).ConfigureAwait(false);
                return results.TryGetValue(
                    entry.ActionId + "\n" + entry.TargetId,
                    out var result)
                    ? result
                    : new RestoreEntryResult(false, "No result.");
            }

            public async Task<IReadOnlyDictionary<string,
                    RestoreEntryResult>> RestoreGroupAsync(
                Guid transactionId,
                IReadOnlyList<StateChangeEntry> entries,
                CancellationToken ct)
            {
                var results = new Dictionary<string, RestoreEntryResult>(
                    StringComparer.Ordinal);
                var steps = new List<BatchStep>();
                int index = 0;
                foreach (var entry in entries)
                {
                    var tweak = TweakCatalog.FindSystem(entry.TargetId);
                    if (tweak == null)
                    {
                        results[entry.ActionId + "\n" + entry.TargetId]
                            = new RestoreEntryResult(false,
                                "Unknown system tweak: " + entry.TargetId);
                        continue;
                    }
                    var desired = TweakSnapshotCodec.FromState(tweak,
                        entry.BeforeState);
                    // Recorded entries have no AfterState yet
                    // (write-ahead): expectedBefore is the live
                    // snapshot so the handler's optimistic check
                    // compares against reality, not a guess.
                    StateValue expectedBefore = entry.AfterState
                        ?? ReadSnapshot(tweak).ToStateValue();
                    steps.Add(new BatchStep("r" + (++index),
                        entry.ActionId, entry.TargetId, expectedBefore,
                        PrivacyBatchParameters.For(tweak, "restore",
                            desired)));
                }
                if (steps.Count == 0)
                    return results;
                var outcome = await _batch.ExecuteStandaloneAsync(
                    transactionId, steps, requestRestorePoint: true,
                    "TxRestorePointBatch", ct).ConfigureAwait(false);
                if (outcome.Result == null)
                {
                    foreach (var step in steps)
                    {
                        results[step.ActionId + "\n" + step.TargetId]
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

            private TweakSnapshot ReadSnapshot(PrivacyTweak tweak)
            {
                var values = new Dictionary<string, string?>(
                    StringComparer.Ordinal);
                foreach (var spec in tweak.Values)
                {
                    values[spec.Name] = _store.Read(spec.Hive,
                        spec.SubKey, spec.Name);
                }
                return new TweakSnapshot(tweak, values);
            }
        }
    }
}
