using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;
using Xunit;

namespace Tempo.Tests
{
    // Slice 2: Batch Elevated Helper. Test actions exist only as fake
    // handlers injected here — the production registry must reject
    // batch.test.* like any unknown action (Gemini Phase B amendment).
    public class BatchElevatedHelperTests : IDisposable
    {
        private readonly string _root;
        private readonly string _mutexName;

        public BatchElevatedHelperTests()
        {
            _root = Path.Combine(Path.GetTempPath(),
                "tempo-batch-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _mutexName = "Local\\Tempo.BatchTests." + Guid.NewGuid().ToString("N");
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        private sealed class FakeRestorePoints : IRestorePointService
        {
            private readonly RestorePointStatus _status;
            internal int BeginCalls;
            internal int EndCalls;
            internal FakeRestorePoints(
                RestorePointStatus status = RestorePointStatus.CreatedOrRecent)
                => _status = status;
            public RestorePointOutcome TryBegin(string description)
            {
                BeginCalls++;
                return new RestorePointOutcome(_status,
                    _status == RestorePointStatus.CreatedOrRecent ? 7 : null);
            }
            public void TryEnd(long sequenceNumber) => EndCalls++;
        }

        private sealed class FakeHandler : IBatchActionHandler
        {
            internal Dictionary<string, StateValue> State { get; }
                = new Dictionary<string, StateValue>();
            internal int ApplyCalls;
            internal bool FailOnApply;

            public string ActionId => "batch.test.record-state";

            public bool ValidateParameters(BatchStep step, out string error)
            {
                error = string.Empty;
                return step.Parameters.Count == 0;
            }

            public StateValue CaptureBefore(BatchStep step)
                => State.TryGetValue(step.TargetId, out var value)
                    ? value
                    : new StateValue.Missing();

            public StateValue Apply(BatchStep step)
            {
                ApplyCalls++;
                if (FailOnApply)
                    throw new BatchStepException("test-fail", "deterministic");
                var after = new StateValue.Text("applied:" + step.TargetId);
                State[step.TargetId] = after;
                return after;
            }
        }

        private sealed class FakeProcessLauncher : IBatchProcessLauncher
        {
            internal List<string[]> Calls { get; } = new List<string[]>();
            internal Func<string[], BatchProcessResult> Respond { get; set; }
                = _ => new BatchProcessResult(false, false, 0, null);

            public Task<BatchProcessResult> LaunchAsync(
                IReadOnlyList<string> args, TimeSpan timeout,
                CancellationToken ct)
            {
                Calls.Add(args.ToArray());
                return Task.FromResult(Respond(args.ToArray()));
            }
        }

        private static BatchStep Step(string id, string target,
            StateValue? expected = null, string action = "batch.test.record-state")
            => new BatchStep(id, action, target,
                expected ?? new StateValue.Missing(),
                new Dictionary<string, JsonElement>());

        private BatchPlan Plan(params BatchStep[] steps)
            => Plan(requestRestorePoint: false, steps);

        private BatchPlan Plan(bool requestRestorePoint, params BatchStep[] steps)
        {
            var now = DateTimeOffset.UtcNow;
            return new BatchPlan(Guid.NewGuid(), Guid.NewGuid(), now,
                now + TimeSpan.FromMinutes(5), requestRestorePoint,
                "TxRestorePointBatch", steps);
        }

        private BatchRunnerOptions Options(
            IReadOnlyDictionary<string, IBatchActionHandler> handlers,
            FakeRestorePoints? restorePoints = null)
            => new BatchRunnerOptions(_root, ApplyAcl: false, handlers,
                restorePoints ?? new FakeRestorePoints());

        private static Dictionary<string, IBatchActionHandler> Handlers(
            params IBatchActionHandler[] handlers)
            => handlers.ToDictionary(h => h.ActionId, StringComparer.Ordinal);

        [Fact]
        public void Runner_ThreeStepsOneBatch_AllAppliedWithResultPerStep()
        {
            var handler = new FakeHandler();
            var restorePoints = new FakeRestorePoints();
            var plan = Plan(requestRestorePoint: true,
                Step("s1", "a"), Step("s2", "b"), Step("s3", "c"));
            string sha = BatchPlanStore.WritePlan(plan, _root);

            int exit = BatchElevatedRunner.Run(plan.PlanId, sha,
                Options(Handlers(handler), restorePoints));

            Assert.Equal(BatchElevatedRunner.ExitOk, exit);
            Assert.Equal(3, handler.ApplyCalls);
            Assert.Equal(1, restorePoints.BeginCalls);
            Assert.Equal(1, restorePoints.EndCalls);
            Assert.False(File.Exists(BatchPlanStore.PlanPath(plan.PlanId, _root)));
            Assert.True(BatchPlanStore.TryReadResult(plan.PlanId,
                out var result, _root));
            Assert.Equal(3, result!.Steps.Count);
            Assert.All(result.Steps,
                s => Assert.Equal(BatchStepStatus.Applied, s.Status));
            Assert.Equal(RestorePointStatus.CreatedOrRecent,
                result.RestorePoint.Status);
        }

        [Fact]
        public void Runner_ProductionRegistry_RejectsTestActions()
        {
            // batch.test.* must not exist in the Release binary's
            // registry: default handlers reject it before execution.
            var plan = Plan(Step("s1", "a"));
            string sha = BatchPlanStore.WritePlan(plan, _root);
            int exit = BatchElevatedRunner.Run(plan.PlanId, sha,
                new BatchRunnerOptions(_root, ApplyAcl: false,
                    RestorePoints: new FakeRestorePoints()));
            Assert.Equal(BatchElevatedRunner.ExitPlanRejected, exit);
            Assert.False(BatchPlanStore.TryReadResult(plan.PlanId,
                out _, _root));
            // Slice 3/4/5/6 added exactly the user-approved boot,
            // cleaner, privacy, and services actions (2026-12-19);
            // else may appear.
            Assert.Equal(
                new[]
                {
                    BatchActionAllowlist.RestorePointActionId,
                    BatchActionAllowlist.BootRunApprovedActionId,
                    BatchActionAllowlist.BootStartupFolderActionId,
                    BatchActionAllowlist.BootScheduledTaskActionId,
                    BatchActionAllowlist.CleanSystemPurgeActionId,
                    BatchActionAllowlist.CleanDismActionId,
                    BatchActionAllowlist.PrivacySystemTweakActionId,
                    BatchActionAllowlist.ServiceStartupTypeActionId
                },
                BatchActionAllowlist.ProductionActionIds.ToArray());
        }

        [Fact]
        public void Runner_RestorePointStep_ProductionActionApplies()
        {
            var restorePoints = new FakeRestorePoints();
            var plan = Plan(Step("s1",
                BatchActionAllowlist.RestorePointTargetId,
                action: BatchActionAllowlist.RestorePointActionId));
            string sha = BatchPlanStore.WritePlan(plan, _root);
            int exit = BatchElevatedRunner.Run(plan.PlanId, sha,
                new BatchRunnerOptions(_root, ApplyAcl: false,
                    RestorePoints: restorePoints));
            Assert.Equal(BatchElevatedRunner.ExitOk, exit);
            Assert.Equal(1, restorePoints.BeginCalls);
            Assert.True(BatchPlanStore.TryReadResult(plan.PlanId,
                out var result, _root));
            Assert.Equal(RestorePointStatus.CreatedOrRecent,
                result!.RestorePoint.Status);
        }

        [Theory]
        [InlineData("WinDefend")]
        [InlineData("wuauserv")]
        [InlineData("mpssvc")]
        [InlineData("AudioSrv")]
        [InlineData("service:TrustedInstaller")]
        [InlineData(@"SYSTEM\CurrentControlSet\Services\Dhcp")]
        [InlineData("disable-defender")]
        public void Runner_RedListedTarget_RejectedBeforeExecution(string target)
        {
            var handler = new FakeHandler();
            var plan = Plan(Step("s1", target));
            string sha = BatchPlanStore.WritePlan(plan, _root);
            int exit = BatchElevatedRunner.Run(plan.PlanId, sha,
                Options(Handlers(handler)));
            Assert.Equal(BatchElevatedRunner.ExitPlanRejected, exit);
            Assert.Equal(0, handler.ApplyCalls);
        }

        [Fact]
        public void Runner_HashMismatch_RefusesBeforeAnyStep()
        {
            var handler = new FakeHandler();
            var plan = Plan(Step("s1", "a"));
            BatchPlanStore.WritePlan(plan, _root);
            // Tamper after the hash was taken for launch.
            string path = BatchPlanStore.PlanPath(plan.PlanId, _root);
            byte[] bytes = File.ReadAllBytes(path);
            bytes[bytes.Length / 2] ^= 0x01;
            File.WriteAllBytes(path, bytes);
            string originalSha = BatchPlanContract.Sha256Hex(
                BatchPlanContract.SerializePlan(plan));

            int exit = BatchElevatedRunner.Run(plan.PlanId, originalSha,
                Options(Handlers(handler)));

            Assert.Equal(BatchElevatedRunner.ExitHashMismatch, exit);
            Assert.Equal(0, handler.ApplyCalls);
            Assert.False(File.Exists(path));
        }

        [Fact]
        public void Runner_ExpiredPlan_Refused()
        {
            var handler = new FakeHandler();
            var now = DateTimeOffset.UtcNow;
            var plan = new BatchPlan(Guid.NewGuid(), Guid.NewGuid(),
                now - TimeSpan.FromMinutes(10), now - TimeSpan.FromMinutes(5),
                false, "TxRestorePointBatch", new[] { Step("s1", "a") });
            string sha = BatchPlanStore.WritePlan(plan, _root);
            int exit = BatchElevatedRunner.Run(plan.PlanId, sha,
                Options(Handlers(handler)));
            Assert.Equal(BatchElevatedRunner.ExitPlanMissingOrExpired, exit);
            Assert.Equal(0, handler.ApplyCalls);
        }

        [Fact]
        public void Contract_UnknownFieldAndDuplicateStep_Rejected()
        {
            var plan = Plan(Step("s1", "a"), Step("s1", "b"));
            var handler = new FakeHandler();
            Assert.False(BatchActionAllowlist.ValidatePlan(plan,
                Handlers(handler), out _));

            byte[] bytes = BatchPlanContract.SerializePlan(Plan(Step("s1", "a")));
            string json = System.Text.Encoding.UTF8.GetString(bytes);
            json = json.Replace("\"steps\"",
                "\"surprise\":true,\"steps\"", StringComparison.Ordinal);
            Assert.False(BatchPlanContract.TryParsePlan(
                System.Text.Encoding.UTF8.GetBytes(json), out _, out _));
        }

        [Fact]
        public void Runner_StateChanged_RejectedAndRestNotAttempted()
        {
            var handler = new FakeHandler();
            handler.State["a"] = new StateValue.Text("changed-elsewhere");
            var plan = Plan(
                Step("s1", "a", new StateValue.Text("previewed")),
                Step("s2", "b"));
            string sha = BatchPlanStore.WritePlan(plan, _root);

            int exit = BatchElevatedRunner.Run(plan.PlanId, sha,
                Options(Handlers(handler)));

            Assert.Equal(BatchElevatedRunner.ExitStepFailed, exit);
            Assert.Equal(0, handler.ApplyCalls);
            Assert.True(BatchPlanStore.TryReadResult(plan.PlanId,
                out var result, _root));
            Assert.Equal(BatchStepStatus.Rejected, result!.Steps[0].Status);
            Assert.Equal(BatchStepStatus.NotAttempted, result.Steps[1].Status);
        }

        [Fact]
        public void Runner_PartialFailure_StopsAtFirstFailure()
        {
            var handler = new FakeHandler { FailOnApply = true };
            var plan = Plan(Step("s1", "a"), Step("s2", "b"));
            string sha = BatchPlanStore.WritePlan(plan, _root);
            int exit = BatchElevatedRunner.Run(plan.PlanId, sha,
                Options(Handlers(handler)));
            Assert.Equal(BatchElevatedRunner.ExitStepFailed, exit);
            Assert.True(BatchPlanStore.TryReadResult(plan.PlanId,
                out var result, _root));
            Assert.Equal(BatchStepStatus.Failed, result!.Steps[0].Status);
            Assert.Equal("test-fail", result.Steps[0].ErrorCode);
            Assert.Equal(BatchStepStatus.NotAttempted, result.Steps[1].Status);
        }

        [Theory]
        [InlineData(RestorePointStatus.CreatedOrRecent)]
        [InlineData(RestorePointStatus.SkippedDisabled)]
        [InlineData(RestorePointStatus.Failed)]
        public void Runner_RestorePointOutcome_ReportedHonestlyStepsStillRun(
            RestorePointStatus status)
        {
            var handler = new FakeHandler();
            var plan = Plan(requestRestorePoint: true, Step("s1", "a"));
            string sha = BatchPlanStore.WritePlan(plan, _root);
            int exit = BatchElevatedRunner.Run(plan.PlanId, sha,
                Options(Handlers(handler), new FakeRestorePoints(status)));
            Assert.Equal(BatchElevatedRunner.ExitOk, exit);
            Assert.True(BatchPlanStore.TryReadResult(plan.PlanId,
                out var result, _root));
            Assert.Equal(status, result!.RestorePoint.Status);
            Assert.Equal(BatchStepStatus.Applied, result.Steps[0].Status);
        }

        [Fact]
        public void Runner_ReparseBatchDirectory_Refused()
        {
            string outside = Path.Combine(_root, "outside");
            Directory.CreateDirectory(outside);
            string channel = ElevatedIpcChannel.GetChannelDirectory(_root);
            Directory.CreateDirectory(channel);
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
                int exit = BatchElevatedRunner.Run(Guid.NewGuid(),
                    new string('a', 64),
                    Options(Handlers(new FakeHandler())));
                Assert.Equal(BatchElevatedRunner.ExitChannelUnavailable, exit);
                Assert.Empty(Directory.GetFiles(outside));
            }
            finally
            {
                try { Directory.Delete(junction, recursive: false); }
                catch { }
            }
        }

        [Fact]
        public void Validation_RunBatchAndInitCounts_LegacyRetired()
        {
            string guid = Guid.NewGuid().ToString("N");
            string sha = new string('a', 64);
            Assert.True(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--run-batch", guid, sha }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--run-batch", guid }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--run-batch", guid, sha, "extra" }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--run-batch", "not-a-guid", sha }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--run-batch", guid, "xyz" }));
            Assert.True(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--init-batch-channel" }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--init-batch-channel", "extra" }));
            // Slice 11: legacy commands retired, rejected.
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--measure-boot" }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--trim", "C", "SSD" }));
            Assert.False(ElevatedHelperValidation.HasValidArgumentCount(
                new[] { "--clean-system-temp", guid }));
        }

        private OptimizationTransactionEngine Engine(
            FakeRestorePoints? restorePoints = null)
            => new OptimizationTransactionEngine(null,
                restorePoints ?? new FakeRestorePoints(), _root, _mutexName);

        private static TransactionRequest DeferredRequest()
            => new TransactionRequest("TxRestorePointBatch", null, "slice-2-test",
                RequestRestorePoint: true,
                RestorePointMode: RestorePointMode.DeferredToElevatedHelper);

        [Fact]
        public async Task DeferredRestorePoint_RecordedBeforeCommit()
        {
            var restorePoints = new FakeRestorePoints();
            var engine = Engine(restorePoints);
            Guid id;
            await using (var scope = await engine.BeginAsync(DeferredRequest()))
            {
                id = scope.TransactionId;
                Assert.Equal(RestorePointStatus.DeferredToElevatedHelper,
                    scope.RestorePoint.Status);
                await scope.RecordRestorePointResultAsync(
                    new RestorePointOutcome(
                        RestorePointStatus.CreatedOrRecent, 99));
                Assert.Equal(TransactionStatus.Committed,
                    await scope.CommitAsync());
            }
            var tx = await engine.GetAsync(id);
            Assert.Equal(RestorePointStatus.CreatedOrRecent,
                tx!.RestorePoint.Status);
            Assert.Equal(99, tx.RestorePoint.SequenceNumber);
            // Helper owns TryEnd for deferred points; interactive
            // engine must not end it a second time on commit.
            Assert.Equal(0, restorePoints.EndCalls);
        }

        [Fact]
        public async Task DeferredRestorePoint_NeverRecorded_CommitsAsFailed()
        {
            var engine = Engine();
            Guid id;
            await using (var scope = await engine.BeginAsync(DeferredRequest()))
            {
                id = scope.TransactionId;
                await scope.CommitAsync();
            }
            var tx = await engine.GetAsync(id);
            Assert.Equal(RestorePointStatus.Failed, tx!.RestorePoint.Status);
        }

        [Fact]
        public async Task Launcher_UacCancelled_TransactionCancelledRecordKept()
        {
            var engine = Engine();
            var process = new FakeProcessLauncher
            {
                Respond = _ => new BatchProcessResult(true, false, null, null)
            };
            var launcher = new BatchLauncher(_root, process,
                exePathOverride: Path.Combine(_root, "Tempo.exe"));
            Guid id;
            await using (var scope = await engine.BeginAsync(DeferredRequest()))
            {
                id = scope.TransactionId;
                await scope.RecordAsync(new StateChangeEntry(
                    "batch.test.record-state", "a", new StateValue.Missing(),
                    null, true, DateTimeOffset.UtcNow));
                var outcome = await launcher.ExecuteAsync(scope,
                    new[] { Step("s1", "a") }, requestRestorePoint: true,
                    "TxRestorePointBatch");
                Assert.Equal(BatchLaunchStatus.Cancelled, outcome.Status);
                Assert.True(outcome.PortableWarning);
            }
            Assert.Single(process.Calls);
            Assert.Equal("--run-batch", process.Calls[0][0]);
            var tx = await engine.GetAsync(id);
            Assert.Equal(TransactionStatus.Cancelled, tx!.Status);
            Assert.Equal(EntryStepStatus.NotAttempted,
                tx.Entries[0].StepStatus);
        }

        [Fact]
        public async Task Launcher_Completed_OneLaunchLedgerRecorded()
        {
            var engine = Engine();
            var handler = new FakeHandler();
            var restorePoints = new FakeRestorePoints();
            var process = new FakeProcessLauncher
            {
                Respond = args =>
                {
                    // Simulate the elevated helper in-process.
                    Assert.True(Guid.TryParseExact(args[1], "N", out var planId));
                    int exit = BatchElevatedRunner.Run(planId, args[2],
                        Options(Handlers(handler), restorePoints));
                    return new BatchProcessResult(false, false, exit, null);
                }
            };
            var launcher = new BatchLauncher(_root, process,
                exePathOverride: Path.Combine(_root, "Tempo.exe"));
            Guid id;
            await using (var scope = await engine.BeginAsync(DeferredRequest()))
            {
                id = scope.TransactionId;
                await scope.RecordAsync(new StateChangeEntry(
                    "batch.test.record-state", "a", new StateValue.Missing(),
                    null, true, DateTimeOffset.UtcNow));
                var outcome = await launcher.ExecuteAsync(scope,
                    new[] { Step("s1", "a") }, requestRestorePoint: true,
                    "TxRestorePointBatch");
                Assert.Equal(BatchLaunchStatus.Completed, outcome.Status);
            }
            Assert.Single(process.Calls);
            var tx = await engine.GetAsync(id);
            Assert.Equal(TransactionStatus.Committed, tx!.Status);
            Assert.Equal(EntryStepStatus.Applied, tx.Entries[0].StepStatus);
            Assert.Equal(RestorePointStatus.CreatedOrRecent,
                tx.RestorePoint.Status);
        }

        [Fact]
        public async Task OrphanResult_ImportedIntoPendingTransaction()
        {
            var engine = Engine();
            Guid id;
            await using (var scope = await engine.BeginAsync(DeferredRequest()))
            {
                id = scope.TransactionId;
                await scope.RecordAsync(new StateChangeEntry(
                    "batch.test.record-state", "a", new StateValue.Missing(),
                    null, true, DateTimeOffset.UtcNow));
                // Dispose without commit: app "died" after helper ran.
            }
            var result = new BatchResult(Guid.NewGuid(), id,
                new RestorePointOutcome(RestorePointStatus.CreatedOrRecent, 5),
                new[]
                {
                    new BatchStepResult("s1", "batch.test.record-state", "a",
                        BatchStepStatus.Applied, new StateValue.Missing(),
                        new StateValue.Text("applied:a"), null, null)
                },
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            BatchPlanStore.WriteResult(result, _root, applyAcl: false);

            int imported = await BatchLauncher.RecoverOrphanResultsAsync(
                engine, _root);
            Assert.Equal(1, imported);
            var tx = await engine.GetAsync(id);
            Assert.Equal(TransactionStatus.Committed, tx!.Status);
            Assert.Equal(EntryStepStatus.Applied, tx.Entries[0].StepStatus);
            // Second pass imports nothing; crash recovery leaves it alone.
            Assert.Equal(0, await BatchLauncher.RecoverOrphanResultsAsync(
                engine, _root));
            Assert.Equal(0, await engine.RecoverInterruptedAsync());
        }

        [Fact]
        public void PortableWarning_ProgramFilesExemptWritableWarned()
        {
            string programFiles = @"C:\Program Files";
            Assert.False(BatchLauncher.NeedsPortableWarning(
                @"C:\Program Files\Tempo\Tempo.exe", programFiles));
            Assert.True(BatchLauncher.NeedsPortableWarning(
                @"C:\Users\test\Downloads\Tempo.exe", programFiles));
            Assert.True(BatchLauncher.NeedsPortableWarning(
                @"C:\Program Files Evil\Tempo.exe", programFiles));
        }
    }
}
