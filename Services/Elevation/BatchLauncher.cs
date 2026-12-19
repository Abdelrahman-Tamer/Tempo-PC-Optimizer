using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services.Optimization.Transactions;

namespace Tempo.Services.Elevation
{
    public enum BatchLaunchStatus
    {
        Completed,
        Cancelled,
        Rejected,
        UnknownOutcome,
        FailedToLaunch
    }

    public sealed record BatchLaunchOutcome(
        BatchLaunchStatus Status,
        int? ExitCode,
        string? Error,
        BatchResult? Result,
        bool PortableWarning);

    public sealed record BatchProcessResult(
        bool CancelledByUser,
        bool TimedOut,
        int? ExitCode,
        string? Error);

    /// <summary>Seam for the single UAC launch so tests can count
    /// launches and simulate consent/refusal without elevation.</summary>
    public interface IBatchProcessLauncher
    {
        Task<BatchProcessResult> LaunchAsync(IReadOnlyList<string> args,
            TimeSpan timeout, CancellationToken ct);
    }

    public sealed class SystemBatchProcessLauncher : IBatchProcessLauncher
    {
        public async Task<BatchProcessResult> LaunchAsync(
            IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
        {
            // Slice 12: never self-elevate. Only the verified
            // Program Files helper may run elevated; portable
            // copies are refused before any UAC prompt.
            var verdict = HelperTrust.Verify();
            if (!verdict.Allowed || verdict.HelperPath == null)
                return new BatchProcessResult(false, false, null,
                    verdict.Reason ?? "Elevated helper is unavailable.");
            var startInfo = new ProcessStartInfo
            {
                FileName = verdict.HelperPath,
                WorkingDirectory = Environment.SystemDirectory,
                UseShellExecute = true,
                Verb = "runas"
            };
            foreach (string arg in args)
                startInfo.ArgumentList.Add(arg);
            Process? process;
            try
            {
                process = Process.Start(startInfo);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                // ERROR_CANCELLED: user refused the UAC prompt.
                return new BatchProcessResult(true, false, null, null);
            }
            catch (Exception ex) when (ex is Win32Exception
                or InvalidOperationException)
            {
                return new BatchProcessResult(false, false, null, ex.Message);
            }
            if (process == null)
                return new BatchProcessResult(false, false, null,
                    "Elevated helper did not start.");
            using (process)
            using (var timeoutCts = CancellationTokenSource
                       .CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(timeout);
                try
                {
                    await process.WaitForExitAsync(timeoutCts.Token)
                        .ConfigureAwait(false);
                    return new BatchProcessResult(false, false,
                        process.ExitCode, null);
                }
                catch (OperationCanceledException)
                {
                    // The unelevated parent cannot (and must not) kill
                    // the elevated child; it may still finish and leave
                    // a result for orphan import. Never claim success.
                    return new BatchProcessResult(false, true, null,
                        "Timed out waiting for the elevated helper; it may still complete.");
                }
            }
        }
    }

    /// <summary>
    /// Interactive side of the batch: write-ahead entries are already
    /// recorded by the caller in the transaction scope; this writes the
    /// hash-bound plan, launches exactly one UAC prompt, then records
    /// the per-step result into the ledger. The ledger is written only
    /// here, in %LocalAppData%; the helper never touches it.
    /// </summary>
    public sealed class BatchLauncher
    {
        public const string PortableWarningKey = "BatchPortableWarning";
        public static readonly TimeSpan DefaultTimeout =
            TimeSpan.FromMinutes(3);
        public static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(3);
        /// <summary>DISM-only ceiling (Slice 4): component cleanup on
        /// HDD legitimately takes far longer. Every other batch keeps
        /// the 3-minute cap; the timeout only stops waiting, it never
        /// kills the elevated child.</summary>
        public static readonly TimeSpan LongMaxTimeout =
            TimeSpan.FromMinutes(20);

        private readonly string? _rootOverride;
        private readonly IBatchProcessLauncher _processLauncher;
        private readonly Func<DateTimeOffset> _clock;
        private readonly string? _exePathOverride;
        private readonly TimeSpan _timeout;

        public BatchLauncher(string? rootOverride = null,
            IBatchProcessLauncher? processLauncher = null,
            Func<DateTimeOffset>? clock = null,
            string? exePathOverride = null,
            TimeSpan? timeout = null,
            bool allowLongTimeout = false)
        {
            _rootOverride = rootOverride;
            _processLauncher = processLauncher
                ?? new SystemBatchProcessLauncher();
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            _exePathOverride = exePathOverride;
            TimeSpan requested = timeout ?? DefaultTimeout;
            TimeSpan cap = allowLongTimeout ? LongMaxTimeout : MaxTimeout;
            _timeout = requested > cap ? cap
                : requested < TimeSpan.FromSeconds(30)
                    ? TimeSpan.FromSeconds(30)
                    : requested;
        }

        /// <summary>True outside Program Files: since Slice 12 the
        /// portable copy has no elevated helper, so system actions
        /// are refused (HelperTrust) while user-scope features work.
        /// Kept as the outcome flag callers already surface.</summary>
        public bool NeedsPortableWarning()
        {
            string exe = _exePathOverride ?? Environment.ProcessPath
                ?? string.Empty;
            return NeedsPortableWarning(exe,
                Environment.GetFolderPath(
                    Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(
                    Environment.SpecialFolder.ProgramFilesX86));
        }

        internal static bool NeedsPortableWarning(string exePath,
            params string[] programFilesRoots)
        {
            if (string.IsNullOrWhiteSpace(exePath))
                return true;
            string full = Path.GetFullPath(exePath);
            foreach (string root in programFilesRoots)
            {
                if (string.IsNullOrWhiteSpace(root))
                    continue;
                string rootFull = Path.GetFullPath(root)
                    .TrimEnd(Path.DirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                if (full.StartsWith(rootFull,
                        StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        public Task<BatchLaunchOutcome> ExecuteAsync(
            ITransactionScope scope,
            IReadOnlyList<BatchStep> steps,
            bool requestRestorePoint,
            string restorePointDescriptionKey,
            CancellationToken ct = default)
            => ExecuteCoreAsync(scope, scope.TransactionId, steps,
                requestRestorePoint, restorePointDescriptionKey, ct);

        /// <summary>Grouped rollback path: the transaction already
        /// exists and its rollback progress is persisted by the engine,
        /// so no new scope is opened (the rollback holds the gate).
        /// Still exactly one UAC prompt for every step.</summary>
        public Task<BatchLaunchOutcome> ExecuteStandaloneAsync(
            Guid transactionId,
            IReadOnlyList<BatchStep> steps,
            bool requestRestorePoint,
            string restorePointDescriptionKey,
            CancellationToken ct = default)
            => ExecuteCoreAsync(null, transactionId, steps,
                requestRestorePoint, restorePointDescriptionKey, ct);

        private async Task<BatchLaunchOutcome> ExecuteCoreAsync(
            ITransactionScope? scope,
            Guid transactionId,
            IReadOnlyList<BatchStep> steps,
            bool requestRestorePoint,
            string restorePointDescriptionKey,
            CancellationToken ct)
        {
            bool portableWarning = NeedsPortableWarning();
            DateTimeOffset now = _clock();
            var plan = new BatchPlan(Guid.NewGuid(), transactionId,
                now, now + BatchPlanContract.MaxPlanLifetime,
                requestRestorePoint, restorePointDescriptionKey, steps);

            string sha256;
            try
            {
                sha256 = BatchPlanStore.WritePlan(plan, _rootOverride);
            }
            catch (UnauthorizedAccessException)
            {
                // Rare fallback: the legacy channel ACL blocks creating
                // the batch directory. One init UAC, then retry once.
                var init = await _processLauncher.LaunchAsync(
                    new[] { "--init-batch-channel" }, _timeout, ct)
                    .ConfigureAwait(false);
                if (init.CancelledByUser)
                {
                    await CancelScopeAsync(scope, 
                        "UAC cancelled during batch channel setup.", ct)
                        .ConfigureAwait(false);
                    return new BatchLaunchOutcome(BatchLaunchStatus.Cancelled,
                        null, null, null, portableWarning);
                }
                if (init.ExitCode != BatchElevatedRunner.ExitOk)
                {
                    await CancelScopeAsync(scope, 
                        "Batch channel setup failed before launch.", ct)
                        .ConfigureAwait(false);
                    return new BatchLaunchOutcome(
                        BatchLaunchStatus.FailedToLaunch, init.ExitCode,
                        init.Error ?? "Batch channel setup failed.", null,
                        portableWarning);
                }
                try
                {
                    sha256 = BatchPlanStore.WritePlan(plan, _rootOverride);
                }
                catch (Exception ex) when (ex is IOException
                    or UnauthorizedAccessException
                    or InvalidOperationException)
                {
                    await CancelScopeAsync(scope, 
                        "Batch plan could not be written: " + ex.Message,
                        ct).ConfigureAwait(false);
                    return new BatchLaunchOutcome(
                        BatchLaunchStatus.FailedToLaunch, null, ex.Message,
                        null, portableWarning);
                }
            }
            catch (Exception ex) when (ex is IOException
                or InvalidOperationException)
            {
                await CancelScopeAsync(scope, 
                    "Batch plan could not be written: " + ex.Message, ct)
                    .ConfigureAwait(false);
                return new BatchLaunchOutcome(BatchLaunchStatus.FailedToLaunch,
                    null, ex.Message, null, portableWarning);
            }

            // Local marker so orphan recovery can find the result by
            // plan GUID: the batch directory ACL deliberately denies
            // listing, so scanning it is not an option in production.
            // Standalone rollback (scope null) writes no marker:
            // the original transaction's marker/recovery owns it,
            // and deleting it here would orphan that recovery.
            if (scope != null)
                WritePendingMarker(plan.PlanId, transactionId);

            var launch = await _processLauncher.LaunchAsync(
                new[]
                {
                    "--run-batch", plan.PlanId.ToString("N"), sha256
                }, _timeout, ct).ConfigureAwait(false);

            if (launch.CancelledByUser)
            {
                BatchPlanStore.DeletePlan(plan.PlanId, _rootOverride);
                if (scope != null) DeletePendingMarker();
                await CancelScopeAsync(scope, "UAC cancelled by the user.", ct)
                    .ConfigureAwait(false);
                return new BatchLaunchOutcome(BatchLaunchStatus.Cancelled,
                    null, null, null, portableWarning);
            }
            if (launch.TimedOut)
            {
                // Leave the transaction Pending: orphan-result import or
                // crash recovery will settle it honestly.
                return new BatchLaunchOutcome(
                    BatchLaunchStatus.UnknownOutcome, null, launch.Error,
                    null, portableWarning);
            }
            if (launch.ExitCode == BatchElevatedRunner.ExitPlanMissingOrExpired
                || launch.ExitCode == BatchElevatedRunner.ExitHashMismatch
                || launch.ExitCode == BatchElevatedRunner.ExitPlanRejected
                || launch.ExitCode == BatchElevatedRunner.ExitChannelUnavailable)
            {
                BatchPlanStore.DeletePlan(plan.PlanId, _rootOverride);
                if (scope != null) DeletePendingMarker();
                await CancelScopeAsync(scope, 
                    "Batch rejected before execution (exit "
                    + launch.ExitCode + ").", ct).ConfigureAwait(false);
                return new BatchLaunchOutcome(BatchLaunchStatus.Rejected,
                    launch.ExitCode, launch.Error, null, portableWarning);
            }
            if (launch.ExitCode == null && launch.Error != null)
            {
                // Helper trust refusal / launch failure: nothing ran.
                BatchPlanStore.DeletePlan(plan.PlanId, _rootOverride);
                if (scope != null) DeletePendingMarker();
                await CancelScopeAsync(scope, launch.Error, ct)
                    .ConfigureAwait(false);
                return new BatchLaunchOutcome(
                    BatchLaunchStatus.FailedToLaunch, null, launch.Error,
                    null, portableWarning);
            }
            if (launch.ExitCode != BatchElevatedRunner.ExitOk
                && launch.ExitCode != BatchElevatedRunner.ExitStepFailed)
            {
                return new BatchLaunchOutcome(
                    BatchLaunchStatus.UnknownOutcome, launch.ExitCode,
                    launch.Error
                    ?? "Elevated helper exited without a readable result.",
                    null, portableWarning);
            }
            if (!BatchPlanStore.TryReadResult(plan.PlanId, out var result,
                    _rootOverride)
                || result == null
                || result.TransactionId != transactionId)
            {
                return new BatchLaunchOutcome(
                    BatchLaunchStatus.UnknownOutcome, launch.ExitCode,
                    "Elevated helper result is missing or mismatched.",
                    null, portableWarning);
            }

            try
            {
                if (scope != null && scope.RestorePoint.Status
                    == RestorePointStatus.DeferredToElevatedHelper)
                {
                    await scope.RecordRestorePointResultAsync(
                        result.RestorePoint, ct).ConfigureAwait(false);
                }
                foreach (var step in scope == null
                    ? Array.Empty<BatchStepResult>() : result.Steps)
                {
                    switch (step.Status)
                    {
                        case BatchStepStatus.Applied:
                            await scope!.MarkAppliedAsync(step.ActionId,
                                step.TargetId,
                                step.After ?? new StateValue.Missing(), ct)
                                .ConfigureAwait(false);
                            break;
                        case BatchStepStatus.Failed:
                        case BatchStepStatus.Rejected:
                            await scope!.MarkFailedAsync(step.ActionId,
                                step.TargetId,
                                step.Error ?? step.ErrorCode
                                ?? "Batch step failed.", ct)
                                .ConfigureAwait(false);
                            break;
                        case BatchStepStatus.NotAttempted:
                            // Commit converts remaining Recorded entries
                            // to NotAttempted when a step failed.
                            break;
                    }
                }
                if (scope != null)
                    await scope.CommitAsync(ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                return new BatchLaunchOutcome(
                    BatchLaunchStatus.UnknownOutcome, launch.ExitCode,
                    ex.Message, result, portableWarning);
            }
            BatchPlanStore.DeleteResult(plan.PlanId, _rootOverride);
            if (scope != null) DeletePendingMarker();
            return new BatchLaunchOutcome(BatchLaunchStatus.Completed,
                launch.ExitCode, null, result, portableWarning);
        }

        private static async Task CancelScopeAsync(
            ITransactionScope? scope, string reason, CancellationToken ct)
        {
            if (scope != null)
                await scope.CancelAsync(reason, ct).ConfigureAwait(false);
        }

        private string PendingMarkerPath()
        {
            string root = _rootOverride
                ?? Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(root, "Tempo", "batch-pending.json");
        }

        private void WritePendingMarker(Guid planId, Guid transactionId)
        {
            try
            {
                string path = PendingMarkerPath();
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string json = "{\"planId\":\"" + planId.ToString("N")
                    + "\",\"transactionId\":\""
                    + transactionId.ToString("N") + "\"}";
                File.WriteAllText(path, json, Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException)
            {
                // Marker is recovery aid only; the batch still runs and
                // crash recovery settles the transaction honestly.
            }
        }

        private void DeletePendingMarker()
        {
            try
            {
                string path = PendingMarkerPath();
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException)
            {
            }
        }

        private static bool TryReadPendingMarker(string? rootOverride,
            out Guid planId, out Guid transactionId)
        {
            planId = Guid.Empty;
            transactionId = Guid.Empty;
            string root = rootOverride
                ?? Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData);
            string path = Path.Combine(root, "Tempo", "batch-pending.json");
            try
            {
                if (!File.Exists(path))
                    return false;
                using var document = JsonDocument.Parse(
                    File.ReadAllText(path, Encoding.UTF8));
                var element = document.RootElement;
                return Guid.TryParseExact(
                           element.GetProperty("planId").GetString(), "N",
                           out planId)
                       && Guid.TryParseExact(
                           element.GetProperty("transactionId").GetString(),
                           "N", out transactionId);
            }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException or JsonException
                or InvalidOperationException or KeyNotFoundException)
            {
                return false;
            }
        }

        /// <summary>
        /// Startup recovery: import an orphan batch result (helper
        /// finished, interactive app died before reading) into its
        /// Pending transaction by GUID, before crash recovery marks
        /// the rest Interrupted. The plan GUID comes from the local
        /// pending marker because the batch directory ACL denies
        /// listing. Importing never executes anything.
        /// </summary>
        public static async Task<int> RecoverOrphanResultsAsync(
            IOptimizationTransactionEngine engine,
            string? rootOverride = null,
            CancellationToken ct = default)
        {
            var candidates = new List<BatchResult>();
            if (TryReadPendingMarker(rootOverride, out var markerPlanId,
                    out var markerTxId)
                && BatchPlanStore.TryReadResult(markerPlanId, out var marked,
                    rootOverride)
                && marked != null
                && marked.TransactionId == markerTxId)
            {
                candidates.Add(marked);
            }
            else
            {
                // Fallback for channels where listing is permitted
                // (tests, pre-ACL directories).
                try
                {
                    candidates.AddRange(
                        BatchPlanStore.ListResults(rootOverride));
                }
                catch (Exception ex) when (ex is IOException
                    or UnauthorizedAccessException)
                {
                }
            }
            int imported = 0;
            foreach (var result in candidates)
            {
                var tx = await engine.GetAsync(result.TransactionId, ct)
                    .ConfigureAwait(false);
                if (tx == null || tx.Status != TransactionStatus.Pending)
                    continue;
                var updates = result.Steps
                    .Where(s => s.Status == BatchStepStatus.Applied
                                || s.Status == BatchStepStatus.Failed
                                || s.Status == BatchStepStatus.Rejected)
                    .Select(s => new ExternalStepUpdate(
                        s.ActionId, s.TargetId,
                        s.Status == BatchStepStatus.Applied, s.After,
                        s.Error ?? s.ErrorCode))
                    .ToList();
                bool done = await engine.CompletePendingAsync(
                    result.TransactionId, result.RestorePoint, updates, ct)
                    .ConfigureAwait(false);
                if (done)
                {
                    imported++;
                    BatchPlanStore.DeleteResult(result.PlanId, rootOverride);
                    string root = rootOverride
                        ?? Environment.GetFolderPath(
                            Environment.SpecialFolder.LocalApplicationData);
                    try
                    {
                        string marker = Path.Combine(root, "Tempo",
                            "batch-pending.json");
                        if (File.Exists(marker))
                            File.Delete(marker);
                    }
                    catch (Exception ex) when (ex is IOException
                        or UnauthorizedAccessException)
                    {
                    }
                }
            }
            return imported;
        }
    }
}
