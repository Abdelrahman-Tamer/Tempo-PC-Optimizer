using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Tempo.Services;
using Tempo.Services.Elevation;
using Xunit;

namespace Tempo.Tests
{
    public class ElevatedHelperTests : IDisposable
    {
        private readonly string _root;

        public ElevatedHelperTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "tempo-helper-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        private sealed class FakeHandler : IBatchActionHandler
        {
            public string ActionId { get; }
            public int ApplyCalls { get; private set; }
            public bool FailOnApply { get; init; }
            public StateValue CurrentState { get; set; } = new StateValue.Missing();

            public FakeHandler(string actionId = BatchActionAllowlist.CleanDismActionId)
                => ActionId = actionId;

            public bool ValidateParameters(BatchStep step, out string error)
            {
                error = string.Empty;
                return true;
            }

            public StateValue CaptureBefore(BatchStep step) => CurrentState;

            public StateValue Apply(BatchStep step)
            {
                ApplyCalls++;
                if (FailOnApply)
                    throw new BatchStepException("fake-fail", "failed on purpose");
                CurrentState = new StateValue.Text("0:ok");
                return CurrentState;
            }
        }

        private static BatchPlan CreateDismPlan(DateTimeOffset? created = null, DateTimeOffset? expires = null, string actionId = BatchActionAllowlist.CleanDismActionId)
        {
            var now = created ?? DateTimeOffset.UtcNow;
            var step = new BatchStep(
                "s1",
                actionId,
                "clean:dism-analyze",
                new StateValue.Missing(),
                new Dictionary<string, JsonElement>
                {
                    ["mode"] = JsonDocument.Parse("\"analyze\"").RootElement.Clone()
                });
            return new BatchPlan(
                Guid.NewGuid(),
                Guid.NewGuid(),
                now,
                expires ?? now + TimeSpan.FromMinutes(3),
                false,
                "TxRestorePointBatch",
                new[] { step });
        }

        [Fact]
        public void BatchHelperValidation_AcceptsOnlyRunBatchAndInitChannel()
        {
            string guid = Guid.NewGuid().ToString("N");
            string sha = new('a', 64);

            Assert.True(BatchHelperValidation.HasValidArgumentCount(new[] { "--run-batch", guid, sha }));
            Assert.True(BatchHelperValidation.HasValidArgumentCount(new[] { "--init-batch-channel" }));

            foreach (string[] bad in new[]
            {
                Array.Empty<string>(),
                new[] { "--init-batch-channel", "extra" },
                new[] { "--run-batch", guid },
                new[] { "--run-batch", guid, sha, "extra" },
                new[] { "--run-batch", Guid.Empty.ToString("N"), sha },
                new[] { "--run-batch", "not-a-guid", sha },
                new[] { "--run-batch", @"..\evil", sha },
                new[] { "--run-batch", guid, new string('A', 64) }, // uppercase rejected
                new[] { "--run-batch", guid, "xyz" },
                new[] { "--trim", "C", "SSD" },
                new[] { "--set-approved", "a", "b", "c" },
                new[] { "--measure-boot" },
                new[] { "--clean-system-temp", guid },
                new[] { "cmd.exe", "/c", "whoami" }
            })
            {
                Assert.False(BatchHelperValidation.HasValidArgumentCount(bad), string.Join(" ", bad));
            }
        }

        [Fact]
        public void Runner_RejectsTamperedHashBeforeAnyStepRuns()
        {
            var handler = new FakeHandler();
            var plan = CreateDismPlan();
            string sha = BatchPlanStore.WritePlan(plan, _root);

            string planPath = BatchPlanStore.PlanPath(plan.PlanId, _root);
            byte[] tampered = File.ReadAllBytes(planPath);
            tampered[tampered.Length / 2] ^= 0x01;
            File.WriteAllBytes(planPath, tampered);

            int exit = BatchElevatedRunner.Run(plan.PlanId, sha, new BatchRunnerOptions(
                _root, ApplyAcl: false,
                Handlers: new Dictionary<string, IBatchActionHandler> { [handler.ActionId] = handler }));

            Assert.Equal(BatchElevatedRunner.ExitHashMismatch, exit);
            Assert.Equal(0, handler.ApplyCalls);
            Assert.False(File.Exists(planPath));
        }

        [Fact]
        public void Runner_RejectsTestActionEvenInDefaultRegistry()
        {
            var plan = CreateDismPlan(actionId: "batch.test.record-state");
            string sha = BatchPlanStore.WritePlan(plan, _root);

            int exit = BatchElevatedRunner.Run(plan.PlanId, sha, new BatchRunnerOptions(_root, ApplyAcl: false));

            Assert.Equal(BatchElevatedRunner.ExitPlanRejected, exit);
            Assert.False(BatchPlanStore.TryReadResult(plan.PlanId, out _, _root));
        }

        [Fact]
        public void Runner_RejectsExpiredPlan()
        {
            var handler = new FakeHandler();
            var past = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10);
            var plan = CreateDismPlan(created: past, expires: past + TimeSpan.FromMinutes(3));
            string sha = BatchPlanStore.WritePlan(plan, _root);

            int exit = BatchElevatedRunner.Run(plan.PlanId, sha, new BatchRunnerOptions(
                _root, ApplyAcl: false,
                Handlers: new Dictionary<string, IBatchActionHandler> { [handler.ActionId] = handler }));

            Assert.Equal(BatchElevatedRunner.ExitPlanMissingOrExpired, exit);
            Assert.Equal(0, handler.ApplyCalls);
        }

        [Fact]
        public void Runner_RejectsStateMismatchOptimisticConcurrency()
        {
            var handler = new FakeHandler { CurrentState = new StateValue.Text("drifted") };
            var plan = CreateDismPlan();
            string sha = BatchPlanStore.WritePlan(plan, _root);

            int exit = BatchElevatedRunner.Run(plan.PlanId, sha, new BatchRunnerOptions(
                _root, ApplyAcl: false,
                Handlers: new Dictionary<string, IBatchActionHandler> { [handler.ActionId] = handler }));

            Assert.Equal(BatchElevatedRunner.ExitStepFailed, exit);
            Assert.Equal(0, handler.ApplyCalls);
            Assert.True(BatchPlanStore.TryReadResult(plan.PlanId, out var result, _root));
            Assert.Equal(BatchStepStatus.Rejected, result!.Steps[0].Status);
        }

        [Fact]
        public void Projects_EnforceSeparationNoUiAndNoTrimOrSingleFile()
        {
            string repoRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", ".."));
            string coreCsproj = File.ReadAllText(Path.Combine(repoRoot, "Tempo.Elevation.Core", "Tempo.Elevation.Core.csproj"));
            string helperCsproj = File.ReadAllText(Path.Combine(repoRoot, "Tempo.ElevatedHelper", "Tempo.ElevatedHelper.csproj"));
            string helperProgram = File.ReadAllText(Path.Combine(repoRoot, "Tempo.ElevatedHelper", "Program.cs"));

            foreach (string csproj in new[] { coreCsproj, helperCsproj })
            {
                Assert.DoesNotContain("UseWPF", csproj, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("UseWindowsForms", csproj, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("PublishTrimmed", csproj, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("PublishSingleFile", csproj, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("LibreHardwareMonitor", csproj, StringComparison.OrdinalIgnoreCase);
            }

            Assert.Contains("Tempo.Elevation.Core", helperCsproj, StringComparison.Ordinal);
            Assert.Contains("BatchElevatedRunner", helperProgram, StringComparison.Ordinal);
            Assert.Contains("BatchHelperValidation", helperProgram, StringComparison.Ordinal);

            string appCode = File.ReadAllText(Path.Combine(repoRoot, "App.xaml.cs"));
            string cleanupCode = File.ReadAllText(Path.Combine(repoRoot, "Services", "CleanupService.cs"));
            Assert.DoesNotContain("\"--trim\"", appCode, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ExecuteTrimElevated", cleanupCode, StringComparison.Ordinal);
        }

        [Fact]
        public void ElevatedHelperBinary_ExitsNonZeroWhenLaunchedUnelevated()
        {
            string repoRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", ".."));
            string? helperExe = Directory.EnumerateFiles(
                Path.Combine(repoRoot, "Tempo.ElevatedHelper", "bin"),
                "Tempo.ElevatedHelper.exe",
                SearchOption.AllDirectories)
                .FirstOrDefault();

            Assert.NotNull(helperExe);
            var psi = new ProcessStartInfo
            {
                FileName = helperExe!,
                Arguments = "--trim C SSD",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            Assert.NotNull(proc);
            Assert.True(proc!.WaitForExit(10000));
            // Exits 10 (not administrator) or 11 (invalid arguments) — never 0.
            Assert.True(proc.ExitCode == 10 || proc.ExitCode == 11,
                $"Unexpected helper exit code: {proc.ExitCode}");
        }

        [Fact]
        public void BatchPlanStore_CleanupStaleFiles_RemovesOnlyExpiredGuidFiles()
        {
            string batchDir = BatchPlanStore.EnsureBatchDirectoryInteractive(_root);
            Guid staleId = Guid.NewGuid();
            Guid freshId = Guid.NewGuid();
            string stalePlan = BatchPlanStore.PlanPath(staleId, _root);
            string freshResult = BatchPlanStore.ResultPath(freshId, _root);
            string unrelated = Path.Combine(batchDir, "notes.txt");

            File.WriteAllText(stalePlan, "{}");
            File.WriteAllText(freshResult, "{}");
            File.WriteAllText(unrelated, "keep");
            File.SetLastWriteTimeUtc(stalePlan, DateTime.UtcNow.AddHours(-2));
            File.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow.AddHours(-2));

            BatchPlanStore.CleanupStaleFiles(DateTimeOffset.UtcNow, _root);

            Assert.False(File.Exists(stalePlan));
            Assert.True(File.Exists(freshResult));
            Assert.True(File.Exists(unrelated));
        }

        [Fact]
        public void Runner_RunInitChannel_RefusesReparseBatchDirectory()
        {
            string outside = Path.Combine(_root, "outside");
            Directory.CreateDirectory(outside);
            Directory.CreateDirectory(ElevatedIpcChannel.GetChannelDirectory(_root));
            string junction = BatchPlanStore.GetBatchDirectory(_root);

            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{junction}\" \"{outside}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            Assert.NotNull(proc);
            Assert.True(proc!.WaitForExit(15000));
            Assert.Equal(0, proc.ExitCode);

            try
            {
                int exit = BatchElevatedRunner.RunInitChannel(new BatchRunnerOptions(_root, ApplyAcl: false));
                Assert.Equal(BatchElevatedRunner.ExitChannelUnavailable, exit);
            }
            finally
            {
                try { Directory.Delete(junction, recursive: false); } catch { }
            }
        }

        [Fact]
        public void ProductionBatchHandlers_CoverCleanBootAndRestoreActions_AndRejectResetBase()
        {
            var handlers = ProductionBatchHandlers.CreateRegistry(new NoOpRestorePointService());
            Assert.True(handlers.ContainsKey(BatchActionAllowlist.RestorePointActionId));
            Assert.True(handlers.ContainsKey(BatchActionAllowlist.CleanSystemPurgeActionId));
            Assert.True(handlers.ContainsKey(BatchActionAllowlist.CleanDismActionId));
            Assert.True(handlers.ContainsKey(BatchActionAllowlist.BootRunApprovedActionId));
            Assert.True(handlers.ContainsKey(BatchActionAllowlist.BootStartupFolderActionId));
            Assert.True(handlers.ContainsKey(BatchActionAllowlist.BootScheduledTaskActionId));

            var resetBasePlan = new BatchPlan(
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddMinutes(2),
                false,
                "TxDismTest",
                new[]
                {
                    new BatchStep(
                        "s1",
                        BatchActionAllowlist.CleanDismActionId,
                        "clean:dism-resetbase",
                        new StateValue.Missing(),
                        new Dictionary<string, JsonElement>
                        {
                            ["mode"] = JsonDocument.Parse("\"/ResetBase\"").RootElement.Clone()
                        })
                });
            string sha = BatchPlanStore.WritePlan(resetBasePlan, _root);
            int exit = BatchElevatedRunner.Run(resetBasePlan.PlanId, sha, new BatchRunnerOptions(
                _root, ApplyAcl: false, Handlers: handlers));
            Assert.Equal(BatchElevatedRunner.ExitPlanRejected, exit);
        }

        private sealed class NoOpRestorePointService : IRestorePointService
        {
            public RestorePointOutcome TryBegin(string description)
                => new(RestorePointStatus.CreatedOrRecent, 1);

            public void TryEnd(long sequenceNumber) { }
        }
    }
}
