using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Tempo.Services;
using Xunit;

namespace Tempo.Tests
{
    // PR #4 (P1 #9-13): async stability. Seams under test are the
    // production SingleFlightGate (telemetry), ProcessRunner
    // (timeout/stream handling), and HardwareMonitorService lifecycle
    // state. No trait exclusions: all four run on windows-latest.
    public class AsyncStabilityTests
    {
        [Fact]
        public async Task TelemetryFetch_ExceptionInUpdate_ResetsIsFetchingFlag()
        {
            // An exception while applying a telemetry update must not
            // wedge the single-flight flag: the next tick has to run.
            var gate = new SingleFlightGate();
            Exception? captured = null;

            bool ran = await gate.TryRunAsync(
                () => throw new InvalidOperationException("update blew up"),
                ex => captured = ex);

            Assert.True(ran);
            Assert.IsType<InvalidOperationException>(captured);
            Assert.False(gate.IsRunning);

            bool secondRan = await gate.TryRunAsync(() => Task.CompletedTask);
            Assert.True(secondRan);
            Assert.False(gate.IsRunning);
        }

        [Fact]
        public async Task HardwareMonitorService_DisposeDuringInit_LeavesNoOpenHandles()
        {
            // Dispose immediately after construction, while the
            // background LibreHardwareMonitor/counter init is still in
            // flight. After init settles the service must report
            // disposed with the computer closed (init either skipped
            // opening or closed what it opened), and double-dispose
            // must be harmless.
            for (int i = 0; i < 5; i++)
            {
                var service = new HardwareMonitorService();
                service.Dispose();
                service.Dispose();

                Task init = service.InitializationTask;
                Task completed = await Task.WhenAny(init, Task.Delay(TimeSpan.FromSeconds(30)));
                Assert.Same(init, completed);
                await init; // must not throw

                Assert.True(service.IsDisposed);
                Assert.False(service.IsComputerOpen);
            }
        }

        [Fact]
        public void WaitForExitTimeout_DoesNotReadExitCode_ReportsTimeoutHonestly()
        {
            // A child that outlives the wait timeout: the runner must
            // report a timeout with no exit code instead of reading
            // ExitCode (which throws before exit) or claiming failure
            // of a process that may still succeed. killOnTimeout is
            // false, matching the elevated-child call sites where a
            // non-elevated parent cannot kill the child anyway.
            string cmdExe = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            var psi = new ProcessStartInfo
            {
                FileName = cmdExe,
                Arguments = "/c ping -n 6 127.0.0.1 >nul",
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            Assert.NotNull(proc);
            try
            {
                ProcessRunResult result = ProcessRunner.WaitForExit(
                    proc!, timeoutMs: 300, killOnTimeout: false);

                Assert.False(result.Exited);
                Assert.True(result.TimedOut);
                Assert.Null(result.ExitCode);
                // Still running: reading ExitCode here would throw,
                // which is exactly the bug this guards.
                Assert.False(proc!.HasExited);
            }
            finally
            {
                // The test owns this non-elevated child; clean it up.
                try { proc!.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                proc!.WaitForExit(5000);
            }
        }

        [Fact]
        public void DefragRunner_LargeOutput_DoesNotDeadlock()
        {
            // Child writes far more than the OS pipe buffer (~64 KB)
            // to BOTH stdout and stderr. If the parent waits for exit
            // before draining either stream, the child blocks on a
            // full pipe and this deadlocks until the timeout.
            string batchPath = Path.Combine(
                Path.GetTempPath(), $"tempo-large-output-{Guid.NewGuid():N}.cmd");
            File.WriteAllText(batchPath,
                "@echo off\r\n" +
                "for /L %%i in (1,1,4000) do (\r\n" +
                "echo 01234567890123456789012345678901234567890123456789\r\n" +
                "echo 01234567890123456789012345678901234567890123456789 1>&2\r\n" +
                ")\r\n" +
                "exit /b 7\r\n");
            try
            {
                string cmdExe = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
                var psi = new ProcessStartInfo
                {
                    FileName = cmdExe,
                    Arguments = $"/c \"{batchPath}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                ProcessRunResult result = ProcessRunner.Run(
                    psi, timeoutMs: 60000, killOnTimeout: true);

                Assert.True(result.Exited);
                Assert.Equal(7, result.ExitCode);
                Assert.True(result.StandardOutput.Length > 150_000,
                    $"stdout was {result.StandardOutput.Length} chars");
                Assert.True(result.StandardError.Length > 150_000,
                    $"stderr was {result.StandardError.Length} chars");
            }
            finally
            {
                try { File.Delete(batchPath); } catch (IOException) { }
            }
        }
    }
}
