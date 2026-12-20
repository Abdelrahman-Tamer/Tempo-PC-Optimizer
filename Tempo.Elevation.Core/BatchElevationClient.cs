using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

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
        bool IsPortableMode);

    public sealed record BatchProcessResult(
        bool CancelledByUser,
        bool TimedOut,
        int? ExitCode,
        string? Error);

    public interface IBatchProcessLauncher
    {
        Task<BatchProcessResult> LaunchAsync(
            IReadOnlyList<string> args,
            TimeSpan timeout,
            CancellationToken ct);
    }

    /// <summary>
    /// Enforces RuntimeModeDetector + HelperTrust fail-closed BEFORE any
    /// ShellExecute "runas" UAC prompt is ever triggered.
    /// </summary>
    public sealed class SystemBatchProcessLauncher : IBatchProcessLauncher
    {
        private readonly string? _appExePathOverride;

        public SystemBatchProcessLauncher(string? appExePathOverride = null)
            => _appExePathOverride = appExePathOverride;

        public async Task<BatchProcessResult> LaunchAsync(
            IReadOnlyList<string> args,
            TimeSpan timeout,
            CancellationToken ct)
        {
            var verdict = RuntimeModeDetector.EnsureElevationAllowed(_appExePathOverride);
            if (!verdict.Allowed || string.IsNullOrEmpty(verdict.HelperPath))
            {
                return new BatchProcessResult(false, false, null,
                    verdict.Reason ?? "Elevated helper is unavailable or untrusted.");
            }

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
                return new BatchProcessResult(true, false, null, null);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                return new BatchProcessResult(false, false, null, ex.Message);
            }

            if (process == null)
                return new BatchProcessResult(false, false, null, "Elevated helper did not start.");

            using (process)
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(timeout);
                try
                {
                    await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                    return new BatchProcessResult(false, false, process.ExitCode, null);
                }
                catch (OperationCanceledException)
                {
                    return new BatchProcessResult(false, true, null,
                        "Timed out waiting for the elevated helper; it may still complete.");
                }
            }
        }
    }

    /// <summary>
    /// Interactive client that validates RuntimeModeDetector + allowlist + plan
    /// before launching the verified elevated helper via a single UAC prompt.
    /// </summary>
    public sealed class BatchElevationClient
    {
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(3);
        public static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(20);

        private readonly string? _rootOverride;
        private readonly IBatchProcessLauncher _processLauncher;
        private readonly Func<DateTimeOffset> _clock;
        private readonly string? _exePathOverride;
        private readonly TimeSpan _timeout;

        public BatchElevationClient(
            string? rootOverride = null,
            IBatchProcessLauncher? processLauncher = null,
            Func<DateTimeOffset>? clock = null,
            string? exePathOverride = null,
            TimeSpan? timeout = null)
        {
            _rootOverride = rootOverride;
            _exePathOverride = exePathOverride;
            _processLauncher = processLauncher ?? new SystemBatchProcessLauncher(exePathOverride);
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            TimeSpan requested = timeout ?? DefaultTimeout;
            _timeout = requested > MaxTimeout ? MaxTimeout
                : requested < TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30)
                : requested;
        }

        public async Task<BatchLaunchOutcome> ExecuteAsync(
            Guid transactionId,
            IReadOnlyList<BatchStep> steps,
            bool requestRestorePoint,
            string restorePointDescriptionKey,
            CancellationToken ct = default)
        {
            var runtime = RuntimeModeDetector.Detect(_exePathOverride);
            if (!runtime.CanElevate)
            {
                return new BatchLaunchOutcome(
                    BatchLaunchStatus.FailedToLaunch,
                    null,
                    runtime.BlockReason ?? "Elevation is blocked in the current runtime mode.",
                    null,
                    runtime.IsPortable);
            }

            DateTimeOffset now = _clock();
            var plan = new BatchPlan(
                Guid.NewGuid(), transactionId,
                now, now + BatchPlanContract.MaxPlanLifetime,
                requestRestorePoint, restorePointDescriptionKey, steps);

            if (!BatchActionAllowlist.ValidatePlan(plan, out string planError))
            {
                return new BatchLaunchOutcome(
                    BatchLaunchStatus.Rejected, null, planError, null, runtime.IsPortable);
            }

            string sha256;
            try
            {
                sha256 = BatchPlanStore.WritePlan(plan, _rootOverride);
            }
            catch (UnauthorizedAccessException)
            {
                var init = await _processLauncher.LaunchAsync(
                    new[] { "--init-batch-channel" }, _timeout, ct).ConfigureAwait(false);
                if (init.CancelledByUser)
                {
                    return new BatchLaunchOutcome(BatchLaunchStatus.Cancelled, null, null, null, runtime.IsPortable);
                }
                if (init.ExitCode != BatchElevatedRunner.ExitOk)
                {
                    return new BatchLaunchOutcome(
                        BatchLaunchStatus.FailedToLaunch, init.ExitCode,
                        init.Error ?? "Batch channel setup failed.", null, runtime.IsPortable);
                }
                try
                {
                    sha256 = BatchPlanStore.WritePlan(plan, _rootOverride);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    return new BatchLaunchOutcome(
                        BatchLaunchStatus.FailedToLaunch, null, ex.Message, null, runtime.IsPortable);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                return new BatchLaunchOutcome(
                    BatchLaunchStatus.FailedToLaunch, null, ex.Message, null, runtime.IsPortable);
            }

            var launch = await _processLauncher.LaunchAsync(
                new[] { "--run-batch", plan.PlanId.ToString("N"), sha256 },
                _timeout, ct).ConfigureAwait(false);

            if (launch.CancelledByUser)
            {
                BatchPlanStore.DeletePlan(plan.PlanId, _rootOverride);
                return new BatchLaunchOutcome(BatchLaunchStatus.Cancelled, null, null, null, runtime.IsPortable);
            }
            if (launch.TimedOut)
            {
                return new BatchLaunchOutcome(BatchLaunchStatus.UnknownOutcome, null, launch.Error, null, runtime.IsPortable);
            }
            if (launch.ExitCode == BatchElevatedRunner.ExitPlanMissingOrExpired
                || launch.ExitCode == BatchElevatedRunner.ExitHashMismatch
                || launch.ExitCode == BatchElevatedRunner.ExitPlanRejected
                || launch.ExitCode == BatchElevatedRunner.ExitChannelUnavailable)
            {
                BatchPlanStore.DeletePlan(plan.PlanId, _rootOverride);
                return new BatchLaunchOutcome(BatchLaunchStatus.Rejected, launch.ExitCode, launch.Error, null, runtime.IsPortable);
            }
            if (launch.ExitCode == null && launch.Error != null)
            {
                BatchPlanStore.DeletePlan(plan.PlanId, _rootOverride);
                return new BatchLaunchOutcome(BatchLaunchStatus.FailedToLaunch, null, launch.Error, null, runtime.IsPortable);
            }
            if (launch.ExitCode != BatchElevatedRunner.ExitOk && launch.ExitCode != BatchElevatedRunner.ExitStepFailed)
            {
                return new BatchLaunchOutcome(
                    BatchLaunchStatus.UnknownOutcome, launch.ExitCode,
                    launch.Error ?? "Elevated helper exited without a readable result.",
                    null, runtime.IsPortable);
            }
            if (!BatchPlanStore.TryReadResult(plan.PlanId, out var result, _rootOverride)
                || result == null || result.TransactionId != transactionId)
            {
                return new BatchLaunchOutcome(
                    BatchLaunchStatus.UnknownOutcome, launch.ExitCode,
                    "Elevated helper result is missing or mismatched.",
                    null, runtime.IsPortable);
            }

            BatchPlanStore.DeleteResult(plan.PlanId, _rootOverride);
            return new BatchLaunchOutcome(BatchLaunchStatus.Completed, launch.ExitCode, null, result, runtime.IsPortable);
        }
    }
}
