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
            Assert.Equal(8, handlers.Count);
            Assert.True(handlers.ContainsKey(BatchActionAllowlist.RestorePointActionId));
            Assert.True(handlers.ContainsKey(BatchActionAllowlist.CleanSystemPurgeActionId));
            Assert.True(handlers.ContainsKey(BatchActionAllowlist.CleanDismActionId));
            Assert.True(handlers.ContainsKey(BatchActionAllowlist.BootRunApprovedActionId));
            Assert.True(handlers.ContainsKey(BatchActionAllowlist.BootStartupFolderActionId));
            Assert.True(handlers.ContainsKey(BatchActionAllowlist.BootScheduledTaskActionId));
            Assert.True(handlers.ContainsKey(BatchActionAllowlist.PrivacySystemTweakActionId));
            Assert.True(handlers.ContainsKey(BatchActionAllowlist.ServiceStartupTypeActionId));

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

        [Fact]
        public void PrivacySystemTweakHandler_AppliesAndRestoresExactMissingAndPriorState()
        {
            var reg = new FakePrivacyRegistryStore();
            reg.Data[@"SOFTWARE\Policies\Microsoft\Windows\DataCollection\AllowTelemetry"] = 3u;
            var handlers = ProductionBatchHandlers.CreateRegistry(
                new NoOpRestorePointService(),
                privacyStore: reg,
                serviceStore: new FakeServiceStartupStore());

            // 1. Apply telemetry-required-only (prior value 3 -> 1)
            var applyTelemetry = new BatchPlan(
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddMinutes(3),
                false,
                "TxPrivacyApply",
                new[]
                {
                    new BatchStep(
                        "s1",
                        BatchActionAllowlist.PrivacySystemTweakActionId,
                        "telemetry-required-only",
                        new StateValue.Text("{\"AllowTelemetry\":\"D:3\"}"),
                        Params(
                            ("tweakId", "telemetry-required-only"),
                            ("mode", "apply"),
                            ("desiredState", "{\"AllowTelemetry\":\"D:1\"}")))
                });
            string sha1 = BatchPlanStore.WritePlan(applyTelemetry, _root);
            Assert.Equal(BatchElevatedRunner.ExitOk, BatchElevatedRunner.Run(
                applyTelemetry.PlanId, sha1, new BatchRunnerOptions(_root, ApplyAcl: false, Handlers: handlers)));
            Assert.Equal(1u, reg.Data[@"SOFTWARE\Policies\Microsoft\Windows\DataCollection\AllowTelemetry"]);

            // 2. Apply activity-history-off when originally Missing -> creates 3 values
            var applyActivity = new BatchPlan(
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddMinutes(3),
                false,
                "TxPrivacyApply",
                new[]
                {
                    new BatchStep(
                        "s1",
                        BatchActionAllowlist.PrivacySystemTweakActionId,
                        "activity-history-off",
                        new StateValue.Missing(),
                        Params(
                            ("tweakId", "activity-history-off"),
                            ("mode", "apply"),
                            ("desiredState", "{\"EnableActivityFeed\":\"D:0\",\"PublishUserActivities\":\"D:0\",\"UploadUserActivities\":\"D:0\"}")))
                });
            string sha2 = BatchPlanStore.WritePlan(applyActivity, _root);
            Assert.Equal(BatchElevatedRunner.ExitOk, BatchElevatedRunner.Run(
                applyActivity.PlanId, sha2, new BatchRunnerOptions(_root, ApplyAcl: false, Handlers: handlers)));
            Assert.True(BatchPlanStore.TryReadResult(applyActivity.PlanId, out var res2, _root));
            Assert.IsType<StateValue.Missing>(res2!.Steps[0].Before);
            Assert.Equal(0u, reg.Data[@"SOFTWARE\Policies\Microsoft\Windows\System\EnableActivityFeed"]);

            // 3. Restore activity-history-off back to Missing -> deletes values
            var restoreActivity = new BatchPlan(
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddMinutes(3),
                false,
                "TxPrivacyRestore",
                new[]
                {
                    new BatchStep(
                        "s1",
                        BatchActionAllowlist.PrivacySystemTweakActionId,
                        "activity-history-off",
                        res2.Steps[0].After!,
                        Params(
                            ("tweakId", "activity-history-off"),
                            ("mode", "restore"),
                            ("desiredState", "__missing__")))
                });
            string sha3 = BatchPlanStore.WritePlan(restoreActivity, _root);
            Assert.Equal(BatchElevatedRunner.ExitOk, BatchElevatedRunner.Run(
                restoreActivity.PlanId, sha3, new BatchRunnerOptions(_root, ApplyAcl: false, Handlers: handlers)));
            Assert.False(reg.Data.ContainsKey(@"SOFTWARE\Policies\Microsoft\Windows\System\EnableActivityFeed"));
            Assert.False(reg.Data.ContainsKey(@"SOFTWARE\Policies\Microsoft\Windows\System\PublishUserActivities"));
            Assert.False(reg.Data.ContainsKey(@"SOFTWARE\Policies\Microsoft\Windows\System\UploadUserActivities"));
        }

        [Fact]
        public void ServiceStartupTypeHandler_RejectsAll27RedListedServicesUnknownServicesAndDisabledOnApply()
        {
            var svcStore = new FakeServiceStartupStore();
            svcStore.States["DiagTrack"] = "automatic";
            foreach (string critical in HardcodedRedList.CriticalServices)
                svcStore.States[critical] = "automatic";

            var handlers = ProductionBatchHandlers.CreateRegistry(
                new NoOpRestorePointService(),
                privacyStore: new FakePrivacyRegistryStore(),
                serviceStore: svcStore);
            var svcHandler = handlers[BatchActionAllowlist.ServiceStartupTypeActionId];

            // All 27 critical services must be rejected fail-closed both by runner and directly by handler
            foreach (string critical in HardcodedRedList.CriticalServices)
            {
                var step = new BatchStep(
                    "s1",
                    BatchActionAllowlist.ServiceStartupTypeActionId,
                    critical,
                    new StateValue.Text("automatic"),
                    Params(("serviceName", critical), ("mode", "apply"), ("desiredState", "manual")));

                Assert.False(svcHandler.ValidateParameters(step, out _), critical);
                Assert.Throws<BatchStepException>(() => svcHandler.Apply(step));
            }

            // Unknown/non-catalog service rejected fail-closed
            var unknownStep = new BatchStep(
                "s1",
                BatchActionAllowlist.ServiceStartupTypeActionId,
                "UnknownEvilService",
                new StateValue.Text("automatic"),
                Params(("serviceName", "UnknownEvilService"), ("mode", "apply"), ("desiredState", "manual")));
            Assert.False(svcHandler.ValidateParameters(unknownStep, out _));
            Assert.Throws<BatchStepException>(() => svcHandler.Apply(unknownStep));

            // Disabled rejected fail-closed on apply
            var disableStep = new BatchStep(
                "s1",
                BatchActionAllowlist.ServiceStartupTypeActionId,
                "DiagTrack",
                new StateValue.Text("automatic"),
                Params(("serviceName", "DiagTrack"), ("mode", "apply"), ("desiredState", "disabled")));
            Assert.False(svcHandler.ValidateParameters(disableStep, out _));
            Assert.Throws<BatchStepException>(() => svcHandler.Apply(disableStep));

            // Manual succeeds on apply, and restore brings back original "automatic"
            var applyPlan = new BatchPlan(
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddMinutes(3),
                false,
                "TxServiceApply",
                new[]
                {
                    new BatchStep(
                        "s1",
                        BatchActionAllowlist.ServiceStartupTypeActionId,
                        "DiagTrack",
                        new StateValue.Text("automatic"),
                        Params(("serviceName", "DiagTrack"), ("mode", "apply"), ("desiredState", "manual")))
                });
            string shaApply = BatchPlanStore.WritePlan(applyPlan, _root);
            Assert.Equal(BatchElevatedRunner.ExitOk, BatchElevatedRunner.Run(
                applyPlan.PlanId, shaApply, new BatchRunnerOptions(_root, ApplyAcl: false, Handlers: handlers)));
            Assert.Equal("manual", svcStore.States["DiagTrack"]);

            var restorePlan = new BatchPlan(
                Guid.NewGuid(),
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddMinutes(3),
                false,
                "TxServiceRestore",
                new[]
                {
                    new BatchStep(
                        "s1",
                        BatchActionAllowlist.ServiceStartupTypeActionId,
                        "DiagTrack",
                        new StateValue.Text("manual"),
                        Params(("serviceName", "DiagTrack"), ("mode", "restore"), ("desiredState", "automatic")))
                });
            string shaRestore = BatchPlanStore.WritePlan(restorePlan, _root);
            Assert.Equal(BatchElevatedRunner.ExitOk, BatchElevatedRunner.Run(
                restorePlan.PlanId, shaRestore, new BatchRunnerOptions(_root, ApplyAcl: false, Handlers: handlers)));
            Assert.Equal("automatic", svcStore.States["DiagTrack"]);
        }

        private static IReadOnlyDictionary<string, JsonElement> Params(
            params (string Key, object? Value)[] entries)
        {
            var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var (key, value) in entries)
                dict[key] = JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement.Clone();
            return dict;
        }

        private sealed class FakePrivacyRegistryStore : IPrivacyTweakRegistryStore
        {
            public Dictionary<string, uint> Data { get; } = new(StringComparer.OrdinalIgnoreCase);

            public uint? ReadHklmDword(string subKey, string valueName)
                => Data.TryGetValue($"{subKey}\\{valueName}", out uint val) ? val : null;

            public void WriteHklmDword(string subKey, string valueName, uint value)
                => Data[$"{subKey}\\{valueName}"] = value;

            public void DeleteHklmValue(string subKey, string valueName)
                => Data.Remove($"{subKey}\\{valueName}");
        }

        private sealed class FakeServiceStartupStore : IServiceStartupStore
        {
            public Dictionary<string, string> States { get; } = new(StringComparer.OrdinalIgnoreCase);

            public string? ReadStartupState(string serviceName)
                => States.TryGetValue(serviceName, out string? state) ? state : null;

            public void SetStartupState(string serviceName, string desiredState)
                => States[serviceName] = desiredState;
        }

        private sealed class NoOpRestorePointService : IRestorePointService
        {
            public RestorePointOutcome TryBegin(string description)
                => new(RestorePointStatus.CreatedOrRecent, 1);

            public void TryEnd(long sequenceNumber) { }
        }
    }
}
