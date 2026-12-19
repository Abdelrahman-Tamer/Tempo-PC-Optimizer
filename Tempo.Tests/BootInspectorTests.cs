using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Boot;
using Tempo.Services.Optimization.Transactions;
using Xunit;

namespace Tempo.Tests
{
    // Slice 3: Deep Boot Inspector. All rules test against fakes at
    // the source/store seams; no real registry, Task Scheduler or
    // signature store is touched.
    public class BootInspectorTests : IDisposable
    {
        private readonly string _root;
        private readonly string _mutexName;

        public BootInspectorTests()
        {
            _root = Path.Combine(Path.GetTempPath(),
                "tempo-boot-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _mutexName = "Local\\Tempo.BootTests."
                + Guid.NewGuid().ToString("N");
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        private sealed class FakeRegistry : IBootRegistryStore
        {
            internal Dictionary<string, string> RunValues { get; }
                = new Dictionary<string, string>();
            internal Dictionary<string, byte[]> Approved { get; }
                = new Dictionary<string, byte[]>();

            private static string RunKey(RegistryHive hive,
                RegistryView view, bool runOnce)
                => hive + "|" + view + "|" + (runOnce ? "once" : "run");
            private static string ApprovedKey(RegistryHive hive,
                BootApprovedKind kind, string name)
                => hive + "|" + kind + "|" + name;

            internal void SeedRun(RegistryHive hive, RegistryView view,
                string name, string command, bool runOnce = false)
                => RunValues[RunKey(hive, view, runOnce) + "|" + name]
                    = command;

            internal void SeedApproved(RegistryHive hive,
                BootApprovedKind kind, string name, byte[] bytes)
                => Approved[ApprovedKey(hive, kind, name)] = bytes;

            public IReadOnlyList<(string Name, string Command)> ReadRunValues(
                RegistryHive hive, RegistryView view, bool runOnce)
            {
                string prefix = RunKey(hive, view, runOnce) + "|";
                return RunValues
                    .Where(p => p.Key.StartsWith(prefix,
                        StringComparison.Ordinal))
                    .Select(p => (p.Key.Substring(prefix.Length), p.Value))
                    .ToList();
            }

            public string? GetRunCommand(RegistryHive hive,
                RegistryView view, string name)
                => RunValues.TryGetValue(
                    RunKey(hive, view, false) + "|" + name, out var command)
                    ? command : null;

            public byte[]? ReadApproved(RegistryHive hive,
                BootApprovedKind kind, string name)
                => Approved.TryGetValue(ApprovedKey(hive, kind, name),
                    out var bytes) ? bytes : null;

            public void WriteApproved(RegistryHive hive,
                BootApprovedKind kind, string name, byte[]? bytes)
            {
                string key = ApprovedKey(hive, kind, name);
                if (bytes == null) Approved.Remove(key);
                else Approved[key] = bytes;
            }

            public IReadOnlyList<(string Name, string ImagePath,
                string DisplayName)> ReadAutoStartServices()
                => new[] { ("FakeSvc", @"C:\Apps\svc.exe", "Fake Service") };

            public IReadOnlyList<(string Name, string Clsid, string? DllPath,
                BootScope Scope)> ReadShellExtensions()
                => new[]
                {
                    ("FakeExt", "{11111111-1111-1111-1111-111111111111}",
                        (string?)@"C:\Apps\ext.dll", BootScope.System)
                };
        }

        private sealed class FakeFolders : IBootFolderStore
        {
            internal HashSet<string> Common { get; } = new HashSet<string>();
            internal HashSet<string> User { get; } = new HashSet<string>();

            public IReadOnlyList<(string FileName, string FullPath,
                string? TargetPath, string? Arguments)>
                ListStartupFiles(bool common)
                => (common ? Common : User)
                    .Select(f => (f, @"C:\Startup\" + f,
                        (string?)@"C:\Apps\app.exe", (string?)null))
                    .ToList();

            public bool StartupFileExists(bool common, string fileName)
                => (common ? Common : User).Contains(fileName);
        }

        private sealed class FakeTasks : IScheduledTaskBootProvider
        {
            internal Dictionary<string, ScheduledTaskInfo> Tasks { get; }
                = new Dictionary<string, ScheduledTaskInfo>();
            internal int SetCalls;

            public IReadOnlyList<ScheduledTaskInfo> ReadTasks()
                => Tasks.Values.ToList();

            public ScheduledTaskInfo? TryGetTask(string taskPath)
                => Tasks.TryGetValue(taskPath, out var task) ? task : null;

            public void SetEnabled(string taskPath, bool enabled)
            {
                SetCalls++;
                var task = Tasks[taskPath];
                Tasks[taskPath] = task with { Enabled = enabled };
            }
        }

        private sealed class FakeVerifier : IPublisherVerifier
        {
            public PublisherInfo Verify(string targetPath)
                => targetPath.Contains("microsoft",
                        StringComparison.OrdinalIgnoreCase)
                    ? new PublisherInfo(
                        BootSignatureStatus.SignedMicrosoft, "Microsoft")
                    : new PublisherInfo(
                        BootSignatureStatus.SignedThirdParty, "Contoso");
        }

        private sealed class FakeRestorePoints : IRestorePointService
        {
            public RestorePointOutcome TryBegin(string description)
                => new RestorePointOutcome(
                    RestorePointStatus.CreatedOrRecent, 9);
            public void TryEnd(long sequenceNumber) { }
        }

        private sealed class CountingLauncher : IBatchProcessLauncher
        {
            private readonly Func<IReadOnlyList<string>, BatchProcessResult>
                _behavior;
            internal int LaunchCalls;
            internal CountingLauncher(
                Func<IReadOnlyList<string>, BatchProcessResult> behavior)
                => _behavior = behavior;

            public Task<BatchProcessResult> LaunchAsync(
                IReadOnlyList<string> args, TimeSpan timeout,
                CancellationToken ct)
            {
                LaunchCalls++;
                return Task.FromResult(_behavior(args));
            }
        }

        private static BootEntry Entry(
            BootSourceKind source = BootSourceKind.RegistryRun,
            BootScope scope = BootScope.User,
            string name = "App",
            string command = @"C:\Apps\app.exe",
            BootSignatureStatus signature =
                BootSignatureStatus.SignedThirdParty,
            bool generic = false, bool orphan = false,
            bool systemManaged = false, string key = "App")
            => new BootEntry(name, source, scope, "64", key, command,
                @"C:\Apps\app.exe", null, IsEnabled: true,
                systemManaged, generic, orphan)
            {
                Publisher = new PublisherInfo(signature, "Contoso")
            };

        [Theory]
        [InlineData("\"C:\\Program Files\\App\\app.exe\" /silent",
            @"C:\Program Files\App\app.exe", false)]
        [InlineData(@"C:\Program Files\App\app.exe /silent",
            @"C:\Program Files\App\app.exe", false)]
        [InlineData(@"C:\Windows\System32\rundll32.exe C:\Apps\helper.dll,Start",
            @"C:\Apps\helper.dll", true)]
        [InlineData("cmd.exe /c \"C:\\Apps\\job.bat\"",
            @"C:\Apps\job.bat", true)]
        [InlineData(@"powershell.exe -File C:\Apps\job.ps1",
            @"C:\Apps\job.ps1", true)]
        public void Parser_ExtractsTargetAndGenericHost(
            string command, string expectedTarget, bool generic)
        {
            var parsed = BootCommandParser.Parse(command, s => s);
            Assert.True(parsed.IsParseable);
            Assert.Equal(expectedTarget, parsed.TargetPath);
            Assert.Equal(generic, parsed.IsGenericHost);
        }

        [Fact]
        public void Parser_UnparseableAndOrphanAreDistinct()
        {
            var parsed = BootCommandParser.Parse("not-a-command", s => s);
            Assert.False(parsed.IsParseable);
            Assert.False(BootCommandParser.IsOrphanTarget(
                @"\\server\share\app.exe", _ => false));
            Assert.True(BootCommandParser.IsOrphanTarget(
                @"C:\Apps\gone.exe", _ => false));
            Assert.False(BootCommandParser.IsOrphanTarget(
                @"C:\Apps\app.exe", _ => true));
        }

        [Fact]
        public void Classifier_ProtectedAlwaysWins()
        {
            Assert.Equal(BootClassification.Protected,
                BootClassifier.Classify(Entry(
                    signature: BootSignatureStatus.SignedMicrosoft))
                    .Classification);
            Assert.Equal(BootClassification.Protected,
                BootClassifier.Classify(Entry(systemManaged: true))
                    .Classification);
            Assert.Equal(BootClassification.Protected,
                BootClassifier.Classify(Entry(
                    BootSourceKind.ScheduledTask, BootScope.System,
                    key: @"\Microsoft\Windows\Defrag\ScheduledDefrag"))
                    .Classification);
            Assert.Equal(BootClassification.Protected,
                BootClassifier.Classify(Entry(
                    BootSourceKind.AutoStartService, BootScope.System))
                    .Classification);
            // Generic host never earns Safe/Protected from host signer.
            Assert.Equal(BootClassification.Caution,
                BootClassifier.Classify(Entry(generic: true,
                    signature: BootSignatureStatus.SignedMicrosoft))
                    .Classification);
            Assert.Equal(BootClassification.Caution,
                BootClassifier.Classify(Entry(
                    signature: BootSignatureStatus.Unsigned)).Classification);
            Assert.Equal(BootClassification.Safe,
                BootClassifier.Classify(Entry()).Classification);
        }

        [Fact]
        public async Task Scan_CoversSourcesAndPartialFailureIsHonest()
        {
            var registry = new FakeRegistry();
            registry.SeedRun(RegistryHive.CurrentUser,
                RegistryView.Registry64, "UserApp", @"C:\Apps\app.exe");
            registry.SeedRun(RegistryHive.LocalMachine,
                RegistryView.Registry32, "SysApp32", @"C:\Apps\app.exe");
            registry.SeedRun(RegistryHive.CurrentUser,
                RegistryView.Registry64, "OnceApp", @"C:\Apps\app.exe",
                runOnce: true);
            var folders = new FakeFolders();
            folders.User.Add("UserApp.lnk");
            folders.Common.Add("CommonApp.lnk");
            var tasks = new FakeTasks();
            tasks.Tasks[@"\Contoso\Boot"] = new ScheduledTaskInfo(
                @"\Contoso\Boot", "Boot", true, "SYSTEM",
                @"C:\Apps\app.exe", null, true);
            tasks.Tasks[@"\Contoso\TimeOnly"] = new ScheduledTaskInfo(
                @"\Contoso\TimeOnly", "TimeOnly", true, "SYSTEM",
                @"C:\Apps\app.exe", null, false);

            var inspector = new BootInspector(
                new IBootSource[]
                {
                    new RegistryBootSource(registry),
                    new StartupFolderBootSource(folders, registry),
                    new ScheduledTaskBootSource(tasks, "user"),
                    new AutoStartServiceBootSource(registry),
                    new ShellExtensionBootSource(registry),
                    new ThrowingSource()
                },
                new FakeVerifier());
            var result = await inspector.ScanAsync();

            Assert.True(result.IsPartial);
            Assert.Single(result.Errors);
            Assert.Contains(result.Entries,
                e => e.Source == BootSourceKind.RegistryRun
                     && e.Scope == BootScope.System && e.View == "32");
            Assert.Contains(result.Entries,
                e => e.Source == BootSourceKind.RegistryRunOnce
                     && !e.CanToggle);
            Assert.Contains(result.Entries,
                e => e.Source == BootSourceKind.StartupFolder
                     && e.Scope == BootScope.System);
            Assert.Contains(result.Entries,
                e => e.Source == BootSourceKind.ScheduledTask);
            Assert.DoesNotContain(result.Entries,
                e => e.Key == @"\Contoso\TimeOnly");
            Assert.Contains(result.Entries,
                e => e.Source == BootSourceKind.AutoStartService
                     && !e.CanToggle);
            Assert.Contains(result.Entries,
                e => e.Source == BootSourceKind.ShellExtension
                     && !e.CanToggle);
        }

        private sealed class ThrowingSource : IBootSource
        {
            public string Name => "Broken";
            public Task<IReadOnlyList<BootEntry>> ReadAsync(
                CancellationToken ct)
                => throw new InvalidOperationException("boom");
        }

        private BatchStep Step(string actionId, string targetId,
            StateValue expected, Dictionary<string, JsonElement> parameters)
            => new BatchStep("s1", actionId, targetId, expected, parameters);

        private static Dictionary<string, JsonElement> Params(
            params (string Key, string Json)[] items)
            => items.ToDictionary(i => i.Key,
                i => JsonDocument.Parse(i.Json).RootElement.Clone());

        private static string ApprovedJson(bool enable)
            => "\"" + Convert.ToBase64String(
                BootEntryFactory.BuildApprovedBytes(null, enable)) + "\"";

        [Fact]
        public async Task ScheduledTask_OtherUserIsProtectedReadOnly()
        {
            var tasks = new FakeTasks();
            tasks.Tasks[@"\Contoso\Own"] = new ScheduledTaskInfo(
                @"\Contoso\Own", "Own", true, @"DOMAIN\ali",
                @"C:\Apps\app.exe", null, true);
            tasks.Tasks[@"\Contoso\Bare"] = new ScheduledTaskInfo(
                @"\Contoso\Bare", "Bare", true, "ali",
                @"C:\Apps\app.exe", null, true);
            tasks.Tasks[@"\Contoso\Sid"] = new ScheduledTaskInfo(
                @"\Contoso\Sid", "Sid", true, "S-1-5-21-1-2-3-1001",
                @"C:\Apps\app.exe", null, true);
            // Suffix lookalike: wali ends with ali but is not ali.
            tasks.Tasks[@"\Contoso\Other"] = new ScheduledTaskInfo(
                @"\Contoso\Other", "Other", true, @"DOMAIN\wali",
                @"C:\Apps\app.exe", null, true);
            tasks.Tasks[@"\Contoso\Sys"] = new ScheduledTaskInfo(
                @"\Contoso\Sys", "Sys", true, "SYSTEM",
                @"C:\Apps\app.exe", null, true);

            var source = new ScheduledTaskBootSource(
                tasks, "ali", "S-1-5-21-1-2-3-1001");
            var entries = await source.ReadAsync(
                CancellationToken.None);
            var byName = entries.ToDictionary(e => e.Name,
                e => e with
                {
                    Publisher = new PublisherInfo(
                        BootSignatureStatus.SignedThirdParty, "Contoso")
                });

            foreach (string own in new[] { "Own", "Bare", "Sid" })
            {
                Assert.Equal(BootScope.User, byName[own].Scope);
                Assert.False(byName[own].IsOtherUserPrincipal);
            }
            var other = byName["Other"];
            Assert.True(other.IsOtherUserPrincipal);
            Assert.Equal(BootClassification.Protected,
                BootClassifier.Classify(other).Classification);
            Assert.Equal("BootReasonOtherUserTask",
                BootClassifier.Classify(other).Reason);
            var classified = other with
            {
                Classification = BootClassifier.Classify(other)
                    .Classification
            };
            Assert.False(classified.CanToggle);
            Assert.False(byName["Sys"].IsOtherUserPrincipal);
            Assert.True(byName["Sys"].IsSystemPrincipal);
        }

        [Fact]
        public void BatchHandlers_RejectProtectedAndInvalid()
        {
            var registry = new FakeRegistry();
            var folders = new FakeFolders();
            var tasks = new FakeTasks();
            registry.SeedRun(RegistryHive.LocalMachine,
                RegistryView.Registry64, "SysApp", @"C:\Apps\app.exe");
            registry.SeedApproved(RegistryHive.LocalMachine,
                BootApprovedKind.Run, "SysApp",
                new byte[] { 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
            folders.Common.Add("CommonApp.lnk");
            tasks.Tasks[@"\Microsoft\Windows\X"] = new ScheduledTaskInfo(
                @"\Microsoft\Windows\X", "X", true, "SYSTEM",
                @"C:\Apps\app.exe", null, true);

            var handlers = BootBatchHandlers.Create(registry, folders, tasks)
                .ToDictionary(h => h.ActionId);

            var runStep = Step(
                BatchActionAllowlist.BootRunApprovedActionId,
                "boot|run|system|64|SysApp", new StateValue.Missing(),
                Params(("view", "\"registry64\""),
                    ("valueName", "\"SysApp\""),
                    ("approvedBytes", ApprovedJson(false))));
            Assert.False(handlers[runStep.ActionId]
                .ValidateParameters(runStep, out string runError));
            Assert.Contains("0x06", runError);

            var folderStep = Step(
                BatchActionAllowlist.BootStartupFolderActionId,
                "boot|folder|system|..%5Cevil.lnk",
                new StateValue.Missing(),
                Params(("fileName", "\"..\\\\evil.lnk\""),
                    ("approvedBytes", ApprovedJson(false))));
            Assert.False(handlers[folderStep.ActionId]
                .ValidateParameters(folderStep, out string folderError));
            Assert.Contains("plain file name", folderError);

            var taskStep = Step(
                BatchActionAllowlist.BootScheduledTaskActionId,
                "boot|task|system|%5CMicrosoft%5CWindows%5CX",
                new StateValue.DWord(1),
                Params(("taskPath", "\"\\\\Microsoft\\\\Windows\\\\X\""),
                    ("enabled", "false")));
            Assert.False(handlers[taskStep.ActionId]
                .ValidateParameters(taskStep, out string taskError));
            Assert.Contains("Microsoft scheduled tasks are protected",
                taskError);
        }

        [Fact]
        public void ProductionRegistry_HasExactlyApprovedBootActions()
        {
            var ids = BatchActionAllowlist.ProductionActionIds;
            Assert.Contains(BatchActionAllowlist.BootRunApprovedActionId, ids);
            Assert.Contains(BatchActionAllowlist.BootStartupFolderActionId, ids);
            Assert.Contains(BatchActionAllowlist.BootScheduledTaskActionId, ids);
            Assert.Equal(7, ids.Count); // +2 Slice 4 cleaner, +1 Slice 5 privacy
            Assert.DoesNotContain(ids,
                id => id.StartsWith("batch.test.", StringComparison.Ordinal));
        }

        [Fact]
        public async Task UserToggle_IsTransactionalAndRollbackRestoresBytes()
        {
            var registry = new FakeRegistry();
            var tasks = new FakeTasks();
            var original = new byte[]
                { 0x02, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8 };
            registry.SeedApproved(RegistryHive.CurrentUser,
                BootApprovedKind.Run, "App", original);
            var engine = new OptimizationTransactionEngine(
                BootStateRestorers.CreateAll(registry, tasks),
                new FakeRestorePoints(), _root, _mutexName);
            var toggle = new BootToggleService(engine,
                new BatchLauncher(_root), registry, tasks);
            var entry = Entry() with { ApprovedBytes = original };

            var applied = await toggle.ApplyAsync(new[]
            {
                new BootToggleChange(entry, DesiredEnabled: false)
            });
            Assert.Equal(BootApplyStatus.Applied, applied.Status);
            byte[] after = registry.ReadApproved(RegistryHive.CurrentUser,
                BootApprovedKind.Run, "App")!;
            Assert.Equal(0x03, after[0]);
            Assert.Equal(original.Skip(4), after.Skip(4));

            var rollback = await engine.RollbackAsync(
                applied.TransactionId!.Value);
            Assert.Equal(TransactionStatus.RolledBack, rollback.Status);
            Assert.Equal(original, registry.ReadApproved(
                RegistryHive.CurrentUser, BootApprovedKind.Run, "App"));
        }

        [Fact]
        public async Task SystemToggle_OneUacAndGroupedRollbackOneUac()
        {
            var registry = new FakeRegistry();
            var folders = new FakeFolders();
            var tasks = new FakeTasks();
            registry.SeedRun(RegistryHive.LocalMachine,
                RegistryView.Registry64, "SysApp", @"C:\Apps\app.exe");
            registry.SeedRun(RegistryHive.LocalMachine,
                RegistryView.Registry32, "SysApp32", @"C:\Apps\app.exe");
            folders.Common.Add("CommonApp.lnk");
            tasks.Tasks[@"\Contoso\Boot"] = new ScheduledTaskInfo(
                @"\Contoso\Boot", "Boot", true, "SYSTEM",
                @"C:\Apps\app.exe", null, true);

            var handlers = BatchProductionHandlers.Create(
                new FakeRestorePoints(),
                BootBatchHandlers.Create(registry, folders, tasks));
            var launcher = new CountingLauncher(args =>
            {
                var planId = Guid.ParseExact(args[1], "N");
                int exit = BatchElevatedRunner.Run(planId, args[2],
                    new BatchRunnerOptions(_root, ApplyAcl: false,
                        Handlers: handlers,
                        RestorePoints: new FakeRestorePoints()));
                return new BatchProcessResult(false, false, exit, null);
            });
            var batch = new BatchLauncher(_root, launcher);
            var engine = new OptimizationTransactionEngine(
                BootStateRestorers.CreateAll(registry, tasks, batch),
                new FakeRestorePoints(), _root, _mutexName);
            var toggle = new BootToggleService(engine, batch, registry, tasks);

            var changes = new[]
            {
                new BootToggleChange(Entry(scope: BootScope.System,
                    name: "SysApp", key: "SysApp"), false),
                new BootToggleChange(Entry(scope: BootScope.System,
                    name: "SysApp32", key: "SysApp32") with
                    { View = "32" }, false),
                new BootToggleChange(Entry(
                    BootSourceKind.StartupFolder, BootScope.System,
                    name: "CommonApp", key: "CommonApp.lnk") with
                    { View = "common" }, false),
                new BootToggleChange(Entry(
                    BootSourceKind.ScheduledTask, BootScope.System,
                    name: "Boot", key: @"\Contoso\Boot") with
                    { View = "system" }, false)
            };
            // BootEntry View is positional; rebuild 32-bit entry properly.
            changes[1] = new BootToggleChange(
                new BootEntry("SysApp32", BootSourceKind.RegistryRun,
                    BootScope.System, "32", "SysApp32", @"C:\Apps\app.exe",
                    @"C:\Apps\app.exe", null, true)
                {
                    Publisher = new PublisherInfo(
                        BootSignatureStatus.SignedThirdParty, "Contoso"),
                    Classification = BootClassification.Caution
                }, false);

            var applied = await toggle.ApplyAsync(changes);
            Assert.Equal(BootApplyStatus.Applied, applied.Status);
            Assert.Equal(1, launcher.LaunchCalls);
            Assert.Equal(0x03, registry.ReadApproved(
                RegistryHive.LocalMachine, BootApprovedKind.Run,
                "SysApp")![0]);
            Assert.Equal(0x03, registry.ReadApproved(
                RegistryHive.LocalMachine, BootApprovedKind.Run32,
                "SysApp32")![0]);
            Assert.False(tasks.Tasks[@"\Contoso\Boot"].Enabled);

            var rollback = await engine.RollbackAsync(
                applied.TransactionId!.Value);
            Assert.Equal(TransactionStatus.RolledBack, rollback.Status);
            Assert.Equal(2, launcher.LaunchCalls); // one grouped UAC
            Assert.Null(registry.ReadApproved(RegistryHive.LocalMachine,
                BootApprovedKind.Run, "SysApp"));
            Assert.True(tasks.Tasks[@"\Contoso\Boot"].Enabled);
        }

        [Fact]
        public async Task ProtectedToggle_IsRejectedBeforeTransaction()
        {
            var registry = new FakeRegistry();
            var tasks = new FakeTasks();
            var engine = new OptimizationTransactionEngine(
                BootStateRestorers.CreateAll(registry, tasks),
                new FakeRestorePoints(), _root, _mutexName);
            var toggle = new BootToggleService(engine,
                new BatchLauncher(_root), registry, tasks);
            var entry = Entry(
                signature: BootSignatureStatus.SignedMicrosoft) with
            {
                Classification = BootClassification.Protected
            };
            var result = await toggle.ApplyAsync(new[]
            {
                new BootToggleChange(entry, false)
            });
            Assert.Equal(BootApplyStatus.Rejected, result.Status);
            Assert.Empty(await engine.ListAsync());
        }
    }
}
