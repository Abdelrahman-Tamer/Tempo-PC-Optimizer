using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Tempo.Services
{
    /// <summary>
    /// Single-flight gate for periodic background work (telemetry).
    /// The running flag is reset in a finally block, so an exception
    /// in collection or in the UI update can never wedge the gate
    /// shut and freeze the counters until restart (P1 #11).
    /// </summary>
    internal sealed class SingleFlightGate
    {
        private int _running;

        public bool IsRunning => Volatile.Read(ref _running) != 0;

        /// <summary>
        /// Runs <paramref name="work"/> if no run is in flight.
        /// Returns false when a run was already in progress.
        /// Non-fatal exceptions are reported via
        /// <paramref name="onError"/> instead of escaping.
        /// </summary>
        public async Task<bool> TryRunAsync(Func<Task> work, Action<Exception>? onError = null)
        {
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
                return false;

            try
            {
                await work().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                onError?.Invoke(ex);
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }

            return true;
        }
    }

    /// <summary>
    /// Outcome of waiting on a child process. On timeout
    /// <see cref="ExitCode"/> is null: the exit code of a process
    /// that has not exited must never be read (it throws), and a
    /// timed-out process may still succeed later, so callers report
    /// the timeout honestly instead of claiming failure (P1 #13).
    /// </summary>
    internal sealed record ProcessRunResult(
        bool Exited,
        int? ExitCode,
        string StandardOutput,
        string StandardError)
    {
        public bool TimedOut => !Exited;
    }

    /// <summary>
    /// Child-process runner that drains redirected stdout/stderr
    /// asynchronously before waiting (no pipe-buffer deadlock) and
    /// checks the WaitForExit(timeout) result before touching
    /// ExitCode (P1 #13).
    /// </summary>
    internal static class ProcessRunner
    {
        public static ProcessRunResult Run(ProcessStartInfo startInfo, int timeoutMs, bool killOnTimeout)
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException($"Failed to start {startInfo.FileName}.");

            // Start draining both streams before waiting: a child
            // that fills a pipe buffer blocks until the parent reads.
            Task<string>? stdout = startInfo.RedirectStandardOutput
                ? process.StandardOutput.ReadToEndAsync()
                : null;
            Task<string>? stderr = startInfo.RedirectStandardError
                ? process.StandardError.ReadToEndAsync()
                : null;

            return WaitForExit(process, timeoutMs, killOnTimeout, stdout, stderr);
        }

        public static ProcessRunResult WaitForExit(
            Process process,
            int timeoutMs,
            bool killOnTimeout,
            Task<string>? stdout = null,
            Task<string>? stderr = null)
        {
            if (timeoutMs < 0)
                throw new ArgumentOutOfRangeException(nameof(timeoutMs));

            bool exited = process.WaitForExit(timeoutMs);
            if (exited)
            {
                return new ProcessRunResult(
                    Exited: true,
                    ExitCode: process.ExitCode,
                    StandardOutput: Drain(stdout),
                    StandardError: Drain(stderr));
            }

            // Timed out. Only kill when the caller owns the child at
            // the same integrity level; a non-elevated parent cannot
            // kill an elevated child, and pretending otherwise hides
            // that the work may still complete in the background.
            if (killOnTimeout)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
                try { process.WaitForExit(5000); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            }

            bool nowExited;
            try { nowExited = process.HasExited; }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { nowExited = false; }

            // Drain only once the pipes are closed; draining a live
            // child's streams would block. ExitCode stays null.
            return new ProcessRunResult(
                Exited: false,
                ExitCode: null,
                StandardOutput: nowExited ? Drain(stdout) : string.Empty,
                StandardError: nowExited ? Drain(stderr) : string.Empty);
        }

        private static string Drain(Task<string>? stream)
        {
            if (stream == null) return string.Empty;
            try { return stream.GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return string.Empty; }
        }
    }
}
