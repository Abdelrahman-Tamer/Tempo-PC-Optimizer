using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Tempo.Services.Elevation;
using Xunit;

namespace Tempo.Tests
{
    public class BatchAllowlistTests
    {
        private static JsonElement Json(object? value)
            => JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement.Clone();

        private static IReadOnlyDictionary<string, JsonElement> Params(
            params (string Key, object? Value)[] entries)
        {
            var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var (key, value) in entries)
                dict[key] = Json(value);
            return dict;
        }

        private static BatchPlan SingleStepPlan(BatchStep step, bool requestRestorePoint = false)
        {
            var now = DateTimeOffset.UtcNow;
            return new BatchPlan(
                Guid.NewGuid(),
                Guid.NewGuid(),
                now,
                now + TimeSpan.FromMinutes(3),
                requestRestorePoint,
                "TxRestorePointBatch",
                new[] { step });
        }

        [Fact]
        public void ProductionActionIds_ContainsExactEightLockedActions()
        {
            string[] expected =
            {
                "system.restore-point.create",
                "boot.run-approved.set",
                "boot.startup-folder-approved.set",
                "boot.scheduled-task.set-enabled",
                "clean.system-category.purge",
                "clean.dism.component-cleanup",
                "privacy.system-tweak.set",
                "services.startup-type.set"
            };

            Assert.Equal(8, BatchActionAllowlist.ProductionActionIds.Count);
            Assert.Equal(expected.OrderBy(x => x, StringComparer.Ordinal),
                BatchActionAllowlist.ProductionActionIds.OrderBy(x => x, StringComparer.Ordinal));
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("batch.test.record-state")]
        [InlineData("batch.test.noop")]
        [InlineData("system.ssd.trim")]
        [InlineData("clean.drive.trim")]
        [InlineData("drive.trim")]
        [InlineData("ssd.retrim")]
        [InlineData("--trim")]
        [InlineData("--set-approved")]
        [InlineData("--measure-boot")]
        [InlineData("--clean-system-temp")]
        [InlineData("shell.exec")]
        [InlineData("registry.write")]
        [InlineData("System.Restore-Point.Create")]
        public void Allowlist_RejectsUnknownTestTrimAndLegacyActions(string actionId)
        {
            Assert.False(BatchActionAllowlist.IsProductionAction(actionId), actionId);
            Assert.False(BatchActionAllowlist.TryGetProductionAction(actionId, out _), actionId);

            var plan = SingleStepPlan(new BatchStep(
                "s1",
                actionId,
                "system-restore-point",
                new StateValue.Missing(),
                new Dictionary<string, JsonElement>()));

            Assert.False(BatchActionAllowlist.ValidatePlan(plan, out string error), actionId);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }

        [Theory]
        [InlineData(@"..\Windows\System32")]
        [InlineData(@"boot|run|system|64|..\evil")]
        [InlineData(@"C:\Windows\System32\cmd.exe")]
        [InlineData(@"\\attacker-share\payload")]
        [InlineData("//attacker-share/payload")]
        [InlineData("bad\0target")]
        [InlineData("%SystemRoot%\\Temp")]
        public void ValidatePlan_RejectsPathTraversalAndArbitraryPaths(string targetId)
        {
            var plan = SingleStepPlan(new BatchStep(
                "s1",
                BatchActionAllowlist.CleanSystemPurgeActionId,
                targetId,
                new StateValue.Missing(),
                Params(
                    ("category", "win-temp"),
                    ("cutoffHours", 24),
                    ("scannedAtUtc", DateTimeOffset.UtcNow.ToString("o")))));

            Assert.False(BatchActionAllowlist.ValidatePlan(plan, out _), targetId);
        }

        [Fact]
        public void DismComponentCleanup_AllowsOnlyAnalyzeAndCleanup_NeverResetBase()
        {
            Assert.Equal("/Online /Cleanup-Image /AnalyzeComponentStore",
                DismCommandLine.ArgumentsFor("analyze"));
            Assert.Equal("/Online /Cleanup-Image /StartComponentCleanup",
                DismCommandLine.ArgumentsFor("cleanup"));

            foreach (string forbidden in new[] { "resetbase", "/ResetBase", "ResetBase", "cleanup /ResetBase", "", "analyze /ResetBase" })
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => DismCommandLine.ArgumentsFor(forbidden));
            }

            var validAnalyze = SingleStepPlan(new BatchStep(
                "s1",
                BatchActionAllowlist.CleanDismActionId,
                "clean:dism-analyze",
                new StateValue.Missing(),
                Params(("mode", "analyze"))));
            Assert.True(BatchActionAllowlist.ValidatePlan(validAnalyze, out string err1), err1);

            var validCleanup = SingleStepPlan(new BatchStep(
                "s1",
                BatchActionAllowlist.CleanDismActionId,
                "clean:dism-cleanup",
                new StateValue.Missing(),
                Params(("mode", "cleanup"))));
            Assert.True(BatchActionAllowlist.ValidatePlan(validCleanup, out string err2), err2);

            foreach (string badMode in new[] { "resetbase", "/ResetBase", "reset-base", "full" })
            {
                var badPlan = SingleStepPlan(new BatchStep(
                    "s1",
                    BatchActionAllowlist.CleanDismActionId,
                    "clean:dism-" + badMode,
                    new StateValue.Missing(),
                    Params(("mode", badMode))));
                Assert.False(BatchActionAllowlist.ValidatePlan(badPlan, out _), badMode);
            }
        }

        [Fact]
        public void ServicesStartupType_AllowsManualOnlyOnApply_NeverDisabled()
        {
            var applyManual = SingleStepPlan(new BatchStep(
                "s1",
                BatchActionAllowlist.ServiceStartupTypeActionId,
                "DiagTrack",
                new StateValue.Text("automatic"),
                Params(("serviceName", "DiagTrack"), ("mode", "apply"), ("desiredState", "manual"))));
            Assert.True(BatchActionAllowlist.ValidatePlan(applyManual, out string errApply), errApply);

            foreach (string badApplyState in new[] { "disabled", "automatic", "automatic-delayed", "boot", "system" })
            {
                var badApply = SingleStepPlan(new BatchStep(
                    "s1",
                    BatchActionAllowlist.ServiceStartupTypeActionId,
                    "DiagTrack",
                    new StateValue.Text("automatic"),
                    Params(("serviceName", "DiagTrack"), ("mode", "apply"), ("desiredState", badApplyState))));
                Assert.False(BatchActionAllowlist.ValidatePlan(badApply, out _), badApplyState);
            }

            foreach (string validRestoreState in new[] { "automatic", "automatic-delayed", "manual", "disabled" })
            {
                var validRestore = SingleStepPlan(new BatchStep(
                    "s1",
                    BatchActionAllowlist.ServiceStartupTypeActionId,
                    "DiagTrack",
                    new StateValue.Text("manual"),
                    Params(("serviceName", "DiagTrack"), ("mode", "restore"), ("desiredState", validRestoreState))));
                Assert.True(BatchActionAllowlist.ValidatePlan(validRestore, out string errRestore), errRestore);
            }

            foreach (string forbiddenRestoreState in new[] { "boot", "system", "unknown", "" })
            {
                var badRestore = SingleStepPlan(new BatchStep(
                    "s1",
                    BatchActionAllowlist.ServiceStartupTypeActionId,
                    "DiagTrack",
                    new StateValue.Text("manual"),
                    Params(("serviceName", "DiagTrack"), ("mode", "restore"), ("desiredState", forbiddenRestoreState))));
                Assert.False(BatchActionAllowlist.ValidatePlan(badRestore, out _), forbiddenRestoreState);
            }
        }

        [Fact]
        public void ValidatePlan_AcceptsValidShapesForAllEightProductionActions()
        {
            string approved03 = Convert.ToBase64String(new byte[] { 0x03, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
            string nowIso = DateTimeOffset.UtcNow.ToString("o");

            var steps = new[]
            {
                new BatchStep("s1", BatchActionAllowlist.RestorePointActionId,
                    BatchActionAllowlist.RestorePointTargetId, new StateValue.Missing(),
                    Params()),
                new BatchStep("s2", BatchActionAllowlist.BootRunApprovedActionId,
                    "boot|run|system|64|My%20App", new StateValue.Missing(),
                    Params(("view", "registry64"), ("valueName", "My App"), ("approvedBytes", approved03))),
                new BatchStep("s3", BatchActionAllowlist.BootStartupFolderActionId,
                    "boot|folder|system|MyApp.lnk", new StateValue.Missing(),
                    Params(("fileName", "MyApp.lnk"), ("approvedBytes", approved03))),
                new BatchStep("s4", BatchActionAllowlist.BootScheduledTaskActionId,
                    "boot|task|system|" + Uri.EscapeDataString(@"\Vendor\MyTask"), new StateValue.DWord(1),
                    Params(("taskPath", @"\Vendor\MyTask"), ("enabled", false))),
                new BatchStep("s5", BatchActionAllowlist.CleanSystemPurgeActionId,
                    "clean:win-temp", new StateValue.Missing(),
                    Params(("category", "win-temp"), ("cutoffHours", 24), ("scannedAtUtc", nowIso))),
                new BatchStep("s6", BatchActionAllowlist.CleanDismActionId,
                    "clean:dism-cleanup", new StateValue.Missing(),
                    Params(("mode", "cleanup"))),
                new BatchStep("s7", BatchActionAllowlist.PrivacySystemTweakActionId,
                    "telemetry-required-only", new StateValue.Missing(),
                    Params(("tweakId", "telemetry-required-only"), ("mode", "apply"), ("desiredState", "{\"AllowTelemetry\":\"D:1\"}"))),
                new BatchStep("s8", BatchActionAllowlist.ServiceStartupTypeActionId,
                    "DiagTrack", new StateValue.Text("automatic"),
                    Params(("serviceName", "DiagTrack"), ("mode", "apply"), ("desiredState", "manual")))
            };

            var now = DateTimeOffset.UtcNow;
            var plan = new BatchPlan(
                Guid.NewGuid(), Guid.NewGuid(), now, now + TimeSpan.FromMinutes(3),
                false, "TxRestorePointBatch", steps);

            Assert.True(BatchActionAllowlist.ValidatePlan(plan, out string error), error);
        }

        [Fact]
        public void ValidatePlan_RejectsBootRun0x06AndMicrosoftScheduledTaskAndRedListedService()
        {
            string forged06 = Convert.ToBase64String(new byte[] { 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
            var badBoot = SingleStepPlan(new BatchStep(
                "s1",
                BatchActionAllowlist.BootRunApprovedActionId,
                "boot|run|system|64|MyApp",
                new StateValue.Missing(),
                Params(("view", "registry64"), ("valueName", "MyApp"), ("approvedBytes", forged06))));
            Assert.False(BatchActionAllowlist.ValidatePlan(badBoot, out _));

            var badTask = SingleStepPlan(new BatchStep(
                "s1",
                BatchActionAllowlist.BootScheduledTaskActionId,
                @"boot|task|system|\Microsoft\Windows\Defrag\ScheduledDefrag",
                new StateValue.DWord(1),
                Params(("taskPath", @"\Microsoft\Windows\Defrag\ScheduledDefrag"), ("enabled", false))));
            Assert.False(BatchActionAllowlist.ValidatePlan(badTask, out _));

            var badService = SingleStepPlan(new BatchStep(
                "s1",
                BatchActionAllowlist.ServiceStartupTypeActionId,
                "WinDefend",
                new StateValue.Text("automatic"),
                Params(("serviceName", "WinDefend"), ("mode", "apply"), ("desiredState", "manual"))));
            Assert.False(BatchActionAllowlist.ValidatePlan(badService, out _));
        }

        [Fact]
        public void PlanContract_RejectsUnknownFieldsDuplicatePropertiesAndNestedParameters()
        {
            var step = new BatchStep(
                "s1",
                BatchActionAllowlist.CleanDismActionId,
                "clean:dism-analyze",
                new StateValue.Missing(),
                Params(("mode", "analyze")));
            var validBytes = BatchPlanContract.SerializePlan(SingleStepPlan(step));
            Assert.True(BatchPlanContract.TryParsePlan(validBytes, out var parsed, out string err), err);
            Assert.NotNull(parsed);

            string validJson = System.Text.Encoding.UTF8.GetString(validBytes);
            string extraFieldJson = validJson.Replace("\"steps\"", "\"injected\":1,\"steps\"", StringComparison.Ordinal);
            Assert.False(BatchPlanContract.TryParsePlan(
                System.Text.Encoding.UTF8.GetBytes(extraFieldJson), out _, out _));

            string nestedParamJson = validJson.Replace("\"mode\":\"analyze\"", "\"mode\":{\"nested\":true}", StringComparison.Ordinal);
            Assert.False(BatchPlanContract.TryParsePlan(
                System.Text.Encoding.UTF8.GetBytes(nestedParamJson), out _, out _));
        }
    }
}
