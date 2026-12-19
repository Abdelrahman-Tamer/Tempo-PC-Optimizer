using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;

namespace Tempo.Services.Optimization.Cleaner
{
    /// <summary>
    /// Executes an approved dry-run preview through the transaction
    /// engine. Deletion entries are documentation-only
    /// (IsReversible=false, no restore point requested); only the
    /// privacy-registry category is reversible. System categories go
    /// through the Batch Helper in one UAC; DISM is an independent
    /// opt-in with its own long timeout and analyze-first flow.
    /// </summary>
    public sealed class CleanerExecutor
    {
        public static readonly TimeSpan DismTimeout =
            TimeSpan.FromMinutes(20);

        private readonly IOptimizationTransactionEngine _engine;
        private readonly BatchLauncher _batch;
        private readonly BatchLauncher _dismBatch;
        private readonly IBrowserProcessProbe _browserProbe;
        private readonly IDevToolProcessProbe _devProbe;
        private readonly IRecycleBinAdapter _recycleBin;
        private readonly PrivacyTraces _privacy;
        private readonly Func<DateTimeOffset> _clock;

        public CleanerExecutor(
            IOptimizationTransactionEngine? engine = null,
            BatchLauncher? batch = null,
            BatchLauncher? dismBatch = null,
            IBrowserProcessProbe? browserProbe = null,
            IRecycleBinAdapter? recycleBin = null,
            PrivacyTraces? privacy = null,
            Func<DateTimeOffset>? clock = null,
            IDevToolProcessProbe? devProbe = null)
        {
            _privacy = privacy ?? new PrivacyTraces();
            _engine = engine ?? new OptimizationTransactionEngine(
                new[] { _privacy.CreateRestorer() });
            _batch = batch ?? new BatchLauncher();
            _dismBatch = dismBatch ?? new BatchLauncher(
                timeout: DismTimeout, allowLongTimeout: true);
            _browserProbe = browserProbe
                ?? new WindowsBrowserProcessProbe();
            _recycleBin = recycleBin ?? new WindowsRecycleBinAdapter();
            _devProbe = devProbe ?? new WindowsDevToolProcessProbe();
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
        }

        public async Task<CleanerApplyResult> ExecuteAsync(
            CleanerPreview preview, CancellationToken ct = default)
        {
            var selected = preview.Categories
                .Where(c => c.CanExecute).ToList();
            if (selected.Count == 0)
            {
                return new CleanerApplyResult(CleanerApplyStatus.Applied,
                    null, Array.Empty<CleanerCategoryResult>());
            }
            foreach (var item in selected)
            {
                if (_devProbe.IsRunning(item.Category.Id))
                {
                    return new CleanerApplyResult(
                        CleanerApplyStatus.Rejected, null,
                        Array.Empty<CleanerCategoryResult>(),
                        "Dev tool is running: " + item.Category.Id);
                }
                if (item.Category.BrowserKey != null
                    && _browserProbe.IsRunning(item.Category.BrowserKey))
                {
                    return new CleanerApplyResult(
                        CleanerApplyStatus.Rejected, null,
                        Array.Empty<CleanerCategoryResult>(),
                        "Browser is running: " + item.Category.BrowserKey);
                }
            }

            var system = selected.Where(c =>
                c.Category.Scope == CleanerScope.System
                && c.Category.Id != CleanerCategoryId.DismComponentCleanup)
                .ToList();
            var dism = selected.Where(c =>
                c.Category.Id == CleanerCategoryId.DismComponentCleanup)
                .ToList();
            var user = selected.Where(c =>
                c.Category.Scope == CleanerScope.User).ToList();

            var results = new List<CleanerCategoryResult>();
            Guid? transactionId = null;

            // System first: a refused UAC stops everything else.
            if (system.Count > 0)
            {
                var outcome = await ExecuteSystemAsync(preview, system,
                    results, ct).ConfigureAwait(false);
                transactionId = outcome.TransactionId;
                if (outcome.Status != CleanerApplyStatus.Applied
                    && outcome.Status != CleanerApplyStatus.PartiallyApplied)
                    return outcome with { Categories = results };
            }
            if (user.Count > 0)
            {
                var outcome = await ExecuteUserAsync(preview, user,
                    results, ct).ConfigureAwait(false);
                transactionId ??= outcome.TransactionId;
                if (outcome.Status != CleanerApplyStatus.Applied)
                    return outcome with
                    {
                        Categories = results,
                        TransactionId = transactionId
                    };
            }
            if (dism.Count > 0)
            {
                var outcome = await ExecuteDismAsync(results, ct)
                    .ConfigureAwait(false);
                transactionId ??= outcome.TransactionId;
                if (outcome.Status != CleanerApplyStatus.Applied)
                    return outcome with
                    {
                        Categories = results,
                        TransactionId = transactionId
                    };
            }
            bool partial = results.Any(r => r.Error != null);
            return new CleanerApplyResult(
                partial ? CleanerApplyStatus.PartiallyApplied
                    : CleanerApplyStatus.Applied,
                transactionId, results);
        }

        private async Task<CleanerApplyResult> ExecuteSystemAsync(
            CleanerPreview preview,
            List<CleanerCategoryPreview> system,
            List<CleanerCategoryResult> results, CancellationToken ct)
        {
            await using var scope = await _engine.BeginAsync(
                new TransactionRequest("TxTitleSmartCleaner", null,
                    "Slice4",
                    RestorePointMode: RestorePointMode.NotRequested),
                ct).ConfigureAwait(false);
            var (entries, steps) = BuildSystemSteps(preview, system, 0);
            foreach (var entry in entries)
                await scope.RecordAsync(entry, ct)
                    .ConfigureAwait(false);
            var outcome = await _batch.ExecuteAsync(scope, steps,
                requestRestorePoint: false, "TxRestorePointBatch", ct)
                .ConfigureAwait(false);
            CollectBatchResults(outcome, system, results);
            return MapOutcome(outcome, scope.TransactionId);
        }

        /// <summary>Step provider for Smart Care: same entries and
        /// batch steps the standalone executor records, so one UAC
        /// can carry cleaner + profile system work together.</summary>
        internal (List<StateChangeEntry> Entries, List<BatchStep> Steps)
            BuildSystemSteps(CleanerPreview preview,
                IReadOnlyList<CleanerCategoryPreview> system,
                int startIndex)
        {
            var entries = new List<StateChangeEntry>();
            var steps = new List<BatchStep>();
            int index = startIndex;
            foreach (var item in system)
            {
                string wire = CleanerCatalog.SystemCategoryWireName(
                    item.Category.Id);
                string before = item.FileCount + ":" + item.LogicalBytes;
                entries.Add(new StateChangeEntry(
                    CleanerBatchHandlers.SystemPurgeActionId,
                    "clean:" + wire, new StateValue.Text(before),
                    AfterState: null, IsReversible: false,
                    DateTimeOffset.UtcNow));
                steps.Add(new BatchStep("s" + (++index),
                    CleanerBatchHandlers.SystemPurgeActionId,
                    "clean:" + wire, new StateValue.Text(before),
                    new Dictionary<string, JsonElement>
                    {
                        ["category"] = JsonSerializer
                            .SerializeToElement(wire),
                        ["cutoffHours"] = JsonSerializer
                            .SerializeToElement(item.Category.CutoffHours),
                        ["scannedAtUtc"] = JsonSerializer
                            .SerializeToElement(preview.ScannedAtUtc
                                .ToString("o",
                                    CultureInfo.InvariantCulture))
                    }));
            }
            return (entries, steps);
        }

        internal bool IsDevToolRunning(CleanerCategoryId id)
            => _devProbe.IsRunning(id);

        internal bool IsBrowserRunning(string browserKey)
            => _browserProbe.IsRunning(browserKey);

        internal static void CollectSystemResults(
            BatchLaunchOutcome outcome,
            IReadOnlyList<CleanerCategoryPreview> system,
            List<CleanerCategoryResult> results)
            => CollectBatchResults(outcome,
                system.ToList(), results);

        private async Task<CleanerApplyResult> ExecuteDismAsync(
            List<CleanerCategoryResult> results, CancellationToken ct)
        {
            // One batch, one UAC: analyze is step 1 and cleanup
            // step 2, and the batch runner stops at the first failed
            // step, so cleanup can never run after a failed analyze.
            // This avoids the old analyze-UAC then cleanup-UAC flow
            // where the user approved the second prompt without ever
            // seeing the analyze result; both step outcomes land in
            // the ledger and the apply result.
            await using var scope = await _engine.BeginAsync(
                new TransactionRequest("TxTitleSmartCleaner", null,
                    "Slice4",
                    RestorePointMode: RestorePointMode.NotRequested),
                ct).ConfigureAwait(false);
            var steps = new List<BatchStep>();
            int index = 0;
            foreach (string mode in new[] { "analyze", "cleanup" })
            {
                await scope.RecordAsync(new StateChangeEntry(
                    CleanerBatchHandlers.DismActionId,
                    "clean:dism-" + mode, new StateValue.Missing(),
                    AfterState: null, IsReversible: false,
                    DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
                steps.Add(new BatchStep("s" + (++index),
                    CleanerBatchHandlers.DismActionId,
                    "clean:dism-" + mode, new StateValue.Missing(),
                    new Dictionary<string, JsonElement>
                    {
                        ["mode"] = JsonSerializer.SerializeToElement(mode)
                    }));
            }
            var outcome = await _dismBatch.ExecuteAsync(scope, steps,
                requestRestorePoint: false, "TxRestorePointBatch", ct)
                .ConfigureAwait(false);
            string? error = outcome.Error;
            if (outcome.Result != null)
            {
                var failed = outcome.Result.Steps.FirstOrDefault(
                    step => step.Status != BatchStepStatus.Applied);
                error ??= failed?.Error;
            }
            results.Add(new CleanerCategoryResult(
                CleanerCategoryId.DismComponentCleanup, 0, 0, 0, error));
            return MapOutcome(outcome, scope.TransactionId);
        }

        private async Task<CleanerApplyResult> ExecuteUserAsync(
            CleanerPreview preview,
            List<CleanerCategoryPreview> user,
            List<CleanerCategoryResult> results, CancellationToken ct)
        {
            await using var scope = await _engine.BeginAsync(
                new TransactionRequest("TxTitleSmartCleaner", null,
                    "Slice4",
                    RestorePointMode: RestorePointMode.NotRequested),
                ct).ConfigureAwait(false);
            bool failed = await ExecuteUserIntoScopeAsync(scope,
                preview, user, results, ct).ConfigureAwait(false);
            var status = await scope.CommitAsync(ct)
                .ConfigureAwait(false);
            return new CleanerApplyResult(
                !failed && status == TransactionStatus.Committed
                    ? CleanerApplyStatus.Applied
                    : CleanerApplyStatus.PartiallyApplied,
                scope.TransactionId, results);
        }

        internal async Task<bool> ExecuteUserIntoScopeAsync(
            ITransactionScope scope, CleanerPreview preview,
            IReadOnlyList<CleanerCategoryPreview> user,
            List<CleanerCategoryResult> results, CancellationToken ct)
        {
            foreach (var item in user)
            {
                bool reversible = item.Category.Id
                    == CleanerCategoryId.PrivacyRegistry;
                StateValue before = reversible
                    ? PrivacyTraces.SnapshotToState(_privacy.Capture())
                    : new StateValue.Text(
                        item.FileCount + ":" + item.LogicalBytes);
                await scope.RecordAsync(new StateChangeEntry(
                    ActionIdFor(item.Category.Id),
                    "clean:" + item.Category.Id, before,
                    AfterState: null, IsReversible: reversible,
                    DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
            }
            bool anyFailed = false;
            foreach (var item in user)
            {
                if (anyFailed) break;
                string actionId = ActionIdFor(item.Category.Id);
                string targetId = "clean:" + item.Category.Id;
                try
                {
                    var result = ExecuteUserCategory(preview, item, ct);
                    results.Add(result);
                    await scope.MarkAppliedAsync(actionId, targetId,
                        new StateValue.Text(result.DeletedFiles + ":"
                            + result.DeletedLogicalBytes + ":"
                            + result.SkippedFiles), ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException
                    and not OperationCanceledException)
                {
                    anyFailed = true;
                    results.Add(new CleanerCategoryResult(
                        item.Category.Id, 0, 0, 0, ex.Message));
                    await scope.MarkFailedAsync(actionId, targetId,
                        ex.Message, ct).ConfigureAwait(false);
                }
            }
            return anyFailed;
        }

        internal static string ActionIdFor(CleanerCategoryId id)
            => id == CleanerCategoryId.PrivacyRegistry
                ? PrivacyTraces.ActionId
                : "clean.user-category.purge";

        private CleanerCategoryResult ExecuteUserCategory(
            CleanerPreview preview, CleanerCategoryPreview item,
            CancellationToken ct)
        {
            if (item.Category.Id == CleanerCategoryId.RecycleBin)
            {
                var (items, binBytes) = _recycleBin.Empty();
                return new CleanerCategoryResult(item.Category.Id,
                    items, binBytes, 0);
            }
            if (item.Category.Id == CleanerCategoryId.PrivacyRegistry)
            {
                long before = _privacy.Capture().Values
                    .Count(v => v != null);
                _privacy.Clear();
                return new CleanerCategoryResult(item.Category.Id,
                    before, 0, 0);
            }
            long deleted = 0, bytes = 0, skipped = 0;
            var files = CleanerFileRules.Enumerate(item.Category.Roots,
                item.Category.CutoffHours, preview.ScannedAtUtc,
                _clock(), ct).ToList();
            foreach (var (file, root) in files)
            {
                ct.ThrowIfCancellationRequested();
                var fresh = new FileInfo(file.FullName);
                // Only a root that IS the file (Cookies/History/...)
                // gets the single-file rule; files under the Sessions
                // directory keep full eligibility checks.
                bool singleFileRoot = string.Equals(root, fresh.FullName,
                    StringComparison.OrdinalIgnoreCase);
                if (!fresh.Exists
                    || (singleFileRoot
                        ? !CleanerFileRules.IsEligibleSingleFile(fresh,
                            item.Category.CutoffHours,
                            preview.ScannedAtUtc, _clock())
                        : !CleanerFileRules.IsEligible(fresh, root,
                            item.Category.CutoffHours,
                            preview.ScannedAtUtc, _clock())))
                {
                    skipped++;
                    continue;
                }
                try
                {
                    long length = fresh.Length;
                    fresh.Delete();
                    deleted++;
                    bytes += length;
                }
                catch (Exception ex) when (ex is IOException
                    or UnauthorizedAccessException)
                {
                    skipped++; // locked (e.g. Explorer thumbnails)
                }
            }
            return new CleanerCategoryResult(item.Category.Id,
                deleted, bytes, skipped);
        }

        private static void CollectBatchResults(
            BatchLaunchOutcome outcome,
            List<CleanerCategoryPreview> system,
            List<CleanerCategoryResult> results)
        {
            if (outcome.Result == null) return;
            foreach (var step in outcome.Result.Steps)
            {
                string wire = step.TargetId.StartsWith("clean:",
                    StringComparison.Ordinal)
                    ? step.TargetId.Substring(6) : step.TargetId;
                if (!CleanerCatalog.TryParseSystemCategory(wire,
                        out var id))
                    continue;
                long deleted = 0, bytes = 0, skipped = 0;
                if (step.After is StateValue.Text text)
                {
                    var parts = text.Value.Split(':');
                    if (parts.Length == 3)
                    {
                        long.TryParse(parts[0], out deleted);
                        long.TryParse(parts[1], out bytes);
                        long.TryParse(parts[2], out skipped);
                    }
                }
                results.Add(new CleanerCategoryResult(id, deleted, bytes,
                    skipped,
                    step.Status == BatchStepStatus.Applied
                        ? null : step.Error));
            }
        }

        private static CleanerApplyResult MapOutcome(
            BatchLaunchOutcome outcome, Guid transactionId)
            => outcome.Status switch
            {
                BatchLaunchStatus.Completed => new CleanerApplyResult(
                    outcome.Result != null && outcome.Result.Steps.Any(s =>
                        s.Status != BatchStepStatus.Applied)
                        ? CleanerApplyStatus.PartiallyApplied
                        : CleanerApplyStatus.Applied,
                    transactionId, Array.Empty<CleanerCategoryResult>(),
                    null, outcome.PortableWarning),
                BatchLaunchStatus.Cancelled => new CleanerApplyResult(
                    CleanerApplyStatus.Cancelled, transactionId,
                    Array.Empty<CleanerCategoryResult>(), null,
                    outcome.PortableWarning),
                BatchLaunchStatus.Rejected => new CleanerApplyResult(
                    CleanerApplyStatus.Rejected, transactionId,
                    Array.Empty<CleanerCategoryResult>(), outcome.Error,
                    outcome.PortableWarning),
                BatchLaunchStatus.FailedToLaunch => new CleanerApplyResult(
                    CleanerApplyStatus.Failed, transactionId,
                    Array.Empty<CleanerCategoryResult>(), outcome.Error,
                    outcome.PortableWarning),
                _ => new CleanerApplyResult(
                    CleanerApplyStatus.UnknownOutcome, transactionId,
                    Array.Empty<CleanerCategoryResult>(), outcome.Error,
                    outcome.PortableWarning)
            };
    }
}
