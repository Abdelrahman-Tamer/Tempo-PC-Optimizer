using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services.Optimization.Transactions;
using Tempo.Services.Optimization.WinGet;
using Tempo.ViewModels;
using Xunit;

namespace Tempo.Tests
{
    // Slice 9: WinGet App Hub. Fake runner only; no real
    // winget process is started.
    public class WinGetHubTests
    {
        private sealed class FakeRunner : IWingetRunner
        {
            public bool IsAvailable { get; set; } = true;
            internal List<string[]> Calls { get; } = new();
            internal int MaxConcurrent { get; private set; }
            private int _running;
            internal Func<string[], WingetRunResult> Handler
                { get; set; } = _ => new WingetRunResult(0,
                    Array.Empty<string>());
            internal int DelayMs { get; set; }

            public async Task<WingetRunResult> RunAsync(
                IReadOnlyList<string> args, TimeSpan timeout,
                Action<string>? onLine = null,
                CancellationToken ct = default)
            {
                Calls.Add(args.ToArray());
                _running++;
                MaxConcurrent = Math.Max(MaxConcurrent, _running);
                try
                {
                    if (DelayMs > 0)
                        await Task.Delay(DelayMs, ct);
                    var result = Handler(args.ToArray());
                    foreach (string line in result.Lines)
                        onLine?.Invoke(line);
                    return result;
                }
                catch (OperationCanceledException)
                {
                    return new WingetRunResult(-1,
                        Array.Empty<string>(), Cancelled: true);
                }
                finally { _running--; }
            }
        }

        private sealed class FakeScope : ITransactionScope
        {
            internal List<StateChangeEntry> Entries { get; } = new();
            internal List<string> Applied { get; } = new();
            internal List<string> Failed { get; } = new();
            public Guid TransactionId { get; } = Guid.NewGuid();
            public RestorePointOutcome RestorePoint { get; }
                = new RestorePointOutcome(
                    RestorePointStatus.NotRequested);
            public Task RecordAsync(StateChangeEntry entry,
                CancellationToken ct = default)
            { Entries.Add(entry); return Task.CompletedTask; }
            public Task MarkAppliedAsync(string actionId,
                string targetId, StateValue afterState,
                CancellationToken ct = default)
            { Applied.Add(targetId); return Task.CompletedTask; }
            public Task MarkFailedAsync(string actionId,
                string targetId, string error,
                CancellationToken ct = default)
            { Failed.Add(targetId); return Task.CompletedTask; }
            public Task<TransactionStatus> CommitAsync(
                CancellationToken ct = default)
                => Task.FromResult(TransactionStatus.Committed);
            public Task RecordRestorePointResultAsync(
                RestorePointOutcome outcome,
                CancellationToken ct = default)
                => Task.CompletedTask;
            public Task<TransactionStatus> CancelAsync(
                string reason, CancellationToken ct = default)
                => Task.FromResult(TransactionStatus.Cancelled);
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class FakeEngine
            : IOptimizationTransactionEngine
        {
            internal FakeScope Scope { get; } = new();
            public Task<ITransactionScope> BeginAsync(
                TransactionRequest request,
                CancellationToken ct = default)
                => Task.FromResult<ITransactionScope>(Scope);
            public Task<IReadOnlyList<TransactionSummary>> ListAsync(
                CancellationToken ct = default)
                => throw new NotImplementedException();
            public Task<OptimizationTransaction?> GetAsync(
                Guid transactionId, CancellationToken ct = default)
                => throw new NotImplementedException();
            public Task<RollbackResult> RollbackAsync(
                Guid transactionId, CancellationToken ct = default)
                => throw new NotImplementedException();
            public Task<int> RecoverInterruptedAsync(
                CancellationToken ct = default)
                => throw new NotImplementedException();
            public Task<bool> CompletePendingAsync(
                Guid transactionId,
                RestorePointOutcome? restorePoint,
                IReadOnlyList<ExternalStepUpdate> updates,
                CancellationToken ct = default)
                => throw new NotImplementedException();
        }

        private static WingetOperation Op(
            WingetOperationKind kind, string id = "Git.Git",
            string before = "2.40.0", string available = "2.47.0")
            => new WingetOperation(kind, id, id, before,
                available, false);

        private static string[] Table(params string[] rows)
            => new[]
            {
                "Name        Id        Version   Available  Source",
                "-------------------------------------------------"
            }.Concat(rows).ToArray();

        [Theory]
        [InlineData("Git.Git", true)]
        [InlineData("Notepad++.Notepad++", true)]
        [InlineData("Git.Git;rm", false)]
        [InlineData("Git Git", false)]
        [InlineData("-Git.Git", false)]
        [InlineData("--source", false)]
        [InlineData("Git.Git|calc", false)]
        [InlineData("Git..Git", false)]
        [InlineData("Git...Git", false)]
        [InlineData("..", false)]
        [InlineData("Git.Git$(x)", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void IdRegex_RejectsMetacharacters(string? id,
            bool valid)
            => Assert.Equal(valid, WingetId.IsValid(id));

        [Fact]
        public void Catalog_ExactUniqueValidIds()
        {
            Assert.All(WingetCatalog.Apps,
                a => Assert.True(WingetId.IsValid(a.Id)));
            Assert.Equal(WingetCatalog.Apps.Count,
                WingetCatalog.Apps.Select(a => a.Id)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count());
        }

        [Fact]
        public void Arguments_ExactSourceSilentAndConsentBlock()
        {
            var args = WingetArguments.Build(
                Op(WingetOperationKind.Install), consent: true,
                interactive: false);
            Assert.Equal(new[]
            {
                "install", "--id", "Git.Git", "--exact",
                "--source", "winget",
                "--accept-source-agreements",
                "--accept-package-agreements",
                "--silent", "--disable-interactivity"
            }, args);
            var interactive = WingetArguments.Build(
                Op(WingetOperationKind.Install), consent: true,
                interactive: true);
            Assert.DoesNotContain("--silent", interactive);
            Assert.DoesNotContain("--disable-interactivity",
                interactive);
            Assert.Throws<InvalidOperationException>(() =>
                WingetArguments.Build(
                    Op(WingetOperationKind.Install),
                    consent: false, interactive: false));
        }

        [Theory]
        [InlineData("Microsoft.VCRedist.2015+.x64", "VC++")]
        [InlineData("Microsoft.EdgeWebView2Runtime", "WebView2")]
        [InlineData("Microsoft.Windows.Defender", "Defender")]
        [InlineData("NVIDIA.GraphicsDriver", "Driver")]
        [InlineData("Microsoft.DotNet.DesktopRuntime.8", "runtime")]
        public void UninstallDenylist_BlocksCritical(string id,
            string name)
        {
            Assert.True(WingetDenylist.IsDenied(id, name));
            Assert.Throws<InvalidOperationException>(() =>
                WingetArguments.Build(
                    Op(WingetOperationKind.Uninstall, id),
                    consent: true, interactive: false));
        }

        [Fact]
        public void Parser_IgnoresSpinnerAndReadsTable()
        {
            var packages = WingetOutputParser.ParseTable(
                new[] { "-", "\\", "|", "████▒▒ 50%" }
                    .Concat(Table(
                        "Git  Git.Git  2.40.0  2.47.0  winget",
                        "Store App  9ABC  1.0  2.0  msstore")));
            Assert.Equal(2, packages.Count);
            Assert.Equal("Git.Git", packages[0].Id);
            Assert.Equal("2.47.0", packages[0].AvailableVersion);
            Assert.Null(WingetOutputParser.SanitizeLine("-"));
            Assert.Null(WingetOutputParser.SanitizeLine("██▒ 10%"));
        }

        [Fact]
        public async Task Queue_SequentialPostCheckAndLedger()
        {
            var runner = new FakeRunner { DelayMs = 20 };
            int listCalls = 0;
            runner.Handler = args =>
            {
                if (args[0] == "list")
                {
                    listCalls++;
                    // After both ops: Git upgraded, VLC present.
                    return new WingetRunResult(0, Table(
                        "Git  Git.Git  2.47.0  winget",
                        "VLC  VideoLAN.VLC  3.0.0  winget"));
                }
                return new WingetRunResult(0,
                    new[] { "-", "done" });
            };
            var engine = new FakeEngine();
            var executor = new WinGetExecutor(runner, engine);
            var results = await executor.ExecuteQueueAsync(
                new[]
                {
                    Op(WingetOperationKind.Upgrade),
                    Op(WingetOperationKind.Install, "VideoLAN.VLC",
                        string.Empty, string.Empty)
                },
                consent: true, interactive: false);
            Assert.All(results, r => Assert.True(r.Success));
            Assert.Equal(1, runner.MaxConcurrent);
            Assert.Equal(2, listCalls);
            Assert.Equal(2, engine.Scope.Entries.Count);
            Assert.All(engine.Scope.Entries,
                e => Assert.False(e.IsReversible));
            Assert.Equal(2, engine.Scope.Applied.Count);
            // Sequential order: upgrade, list, install, list.
            Assert.Equal(new[] { "upgrade", "list", "install",
                "list" },
                runner.Calls.Select(c => c[0]).ToArray());
        }

        [Fact]
        public async Task ExitZeroButPostCheckFails_IsFailure()
        {
            var runner = new FakeRunner
            {
                Handler = args => args[0] == "list"
                    ? new WingetRunResult(0, Table())
                    : new WingetRunResult(0, Array.Empty<string>())
            };
            var engine = new FakeEngine();
            var executor = new WinGetExecutor(runner, engine);
            var results = await executor.ExecuteQueueAsync(
                new[] { Op(WingetOperationKind.Install) },
                consent: true, interactive: false);
            Assert.False(results[0].Success);
            Assert.Contains("not verified", results[0].Status);
            Assert.Single(engine.Scope.Failed);
        }

        [Fact]
        public async Task NoConsent_BlocksBeforeAnyProcess()
        {
            var runner = new FakeRunner();
            var executor = new WinGetExecutor(runner,
                new FakeEngine());
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => executor.ExecuteQueueAsync(
                    new[] { Op(WingetOperationKind.Install) },
                    consent: false, interactive: false));
            Assert.Empty(runner.Calls);
        }

        [Fact]
        public async Task CancelBetweenOps_StopsQueue()
        {
            using var cts = new CancellationTokenSource();
            var runner = new FakeRunner
            {
                Handler = args =>
                {
                    if (args[0] == "upgrade") cts.Cancel();
                    return args[0] == "list"
                        ? new WingetRunResult(0, Table(
                            "Git  Git.Git  2.47.0  winget"))
                        : new WingetRunResult(0,
                            Array.Empty<string>());
                }
            };
            var executor = new WinGetExecutor(runner,
                new FakeEngine());
            var results = await executor.ExecuteQueueAsync(
                new[]
                {
                    Op(WingetOperationKind.Upgrade),
                    Op(WingetOperationKind.Install, "VideoLAN.VLC",
                        string.Empty, string.Empty)
                },
                consent: true, interactive: false, null, cts.Token);
            Assert.True(results[0].Success);
            Assert.False(results[1].Success);
            Assert.Contains("Cancelled", results[1].Status);
            Assert.DoesNotContain(runner.Calls,
                c => c[0] == "install");
        }

        [Fact]
        public async Task TimeoutResult_IsHonestFailure()
        {
            var runner = new FakeRunner
            {
                Handler = _ => new WingetRunResult(-1,
                    Array.Empty<string>(), TimedOut: true)
            };
            var executor = new WinGetExecutor(runner,
                new FakeEngine());
            var results = await executor.ExecuteQueueAsync(
                new[] { Op(WingetOperationKind.Install) },
                consent: true, interactive: false);
            Assert.False(results[0].Success);
            Assert.Contains("Timed out", results[0].Status);
        }

        [Fact]
        public async Task Scan_FiltersToWingetSourceOnly()
        {
            var runner = new FakeRunner
            {
                Handler = args => args[0] == "--version"
                    ? new WingetRunResult(0,
                        new[] { "-", "████ 50%", " v1.9.0 " })
                    : new WingetRunResult(0, Table(
                        "Git  Git.Git  2.40.0  2.47.0  winget",
                        "Store  9XYZ.App  1.0  2.0  msstore"))
            };
            var executor = new WinGetExecutor(runner,
                new FakeEngine());
            var scan = await executor.ScanAsync(consent: true);
            Assert.True(scan.Available);
            Assert.Equal("v1.9.0", scan.Version);
            Assert.Single(scan.Installed);
            Assert.Equal("Git.Git", scan.Installed[0].Id);
            var noConsent = await executor.ScanAsync(
                consent: false);
            Assert.Empty(noConsent.Installed);
        }

        [Fact]
        public void Drain_RawLinesPreserveSeparatorUiSanitized()
        {
            var lines = new List<string>();
            var ui = new List<string>();
            var gate = new object();
            foreach (string line in new[]
            {
                "-",
                "Name  Id  Version  Available  Source",
                "-------------------------------------",
                "Git  Git.Git  2.40.0  2.47.0  winget"
            })
                WindowsWingetRunner.CollectLine(
                    line, lines, gate, ui.Add);
            // Parser sees the raw separator; UI log does not
            // see spinner frames or the separator.
            Assert.Contains(
                "-------------------------------------", lines);
            Assert.DoesNotContain("-", ui);
            Assert.DoesNotContain(
                "-------------------------------------", ui);
            var packages =
                WingetOutputParser.ParseTable(lines);
            Assert.Single(packages);
            Assert.Equal("Git.Git", packages[0].Id);
        }

        [Fact]
        public async Task ViewModel_UpgradeRowsExcludeUnsafe()
        {
            var runner = new FakeRunner
            {
                Handler = args => args[0] switch
                {
                    "--version" => new WingetRunResult(0,
                        new[] { "v1.9.0" }),
                    "upgrade" => new WingetRunResult(0, Table(
                        "Git  Git.Git  2.40.0  2.47.0  winget",
                        "VC Runtime  "
                            + "Microsoft.VCRedist.2015+.x64  "
                            + "14.0  14.1  winget",
                        "Mystery  Mystery.App  Unknown  2.0  "
                            + "winget",
                        "Future  Future.App  1.0  Unknown  "
                            + "winget",
                        "Empty  Empty.App  1.0  winget")),
                    _ => new WingetRunResult(0, Table(
                        "Git  Git.Git  2.40.0  winget"))
                }
            };
            var vm = new WinGetHubViewModel(
                new WinGetExecutor(runner, new FakeEngine()));
            vm.Consent = true;
            await vm.RefreshAsync();
            Assert.Single(vm.UpgradeRows);
            Assert.Equal("Git.Git",
                vm.UpgradeRows[0].Operation.Id);
        }

        [Fact]
        public async Task ViewModel_SummarySurvivesRefresh()
        {
            int upgradeCalls = 0;
            var runner = new FakeRunner();
            runner.Handler = args =>
            {
                if (args[0] == "--version")
                    return new WingetRunResult(0,
                        new[] { "v1.9.0" });
                if (args[0] == "upgrade")
                {
                    upgradeCalls++;
                    return new WingetRunResult(0,
                        upgradeCalls == 1
                            ? Table("Git  Git.Git  2.40.0  "
                                + "2.47.0  winget")
                            : Table());
                }
                if (args[0] == "list")
                    return new WingetRunResult(0, Table(
                        "Git  Git.Git  2.47.0  winget"));
                return new WingetRunResult(0,
                    new[] { "done" });
            };
            var vm = new WinGetHubViewModel(
                new WinGetExecutor(runner, new FakeEngine()));
            vm.Consent = true;
            await vm.RefreshAsync();
            Assert.Single(vm.UpgradeRows);
            vm.UpgradeRows[0].IsSelected = true;
            vm.BuildPreview();
            await vm.ApplyAsync();
            Assert.Contains("Upgrade verified", vm.StatusText);
            Assert.Contains("winget v1.9.0", vm.StatusText);
            Assert.Empty(vm.UpgradeRows);
        }

        [Fact]
        public void ViewModel_PreviewInvalidatesOnSelection()
        {
            var vm = new WinGetHubViewModel(
                new WinGetExecutor(new FakeRunner(),
                    new FakeEngine()));
            vm.Consent = true;
            vm.CatalogRows[0].IsSelected = true;
            vm.BuildPreview();
            Assert.True(vm.HasPreview);
            vm.CatalogRows[1].IsSelected = true;
            Assert.False(vm.HasPreview);
        }

        [Fact]
        public void ViewModel_NoConfigureAwaitFalse()
        {
            string path = FindRepoFile(
                "ViewModels/WinGetHubViewModel.cs");
            Assert.DoesNotContain("ConfigureAwait(false)",
                File.ReadAllText(path));
        }

        private static string FindRepoFile(string relative)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                string candidate = Path.Combine(dir.FullName,
                    relative);
                if (File.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
            throw new FileNotFoundException(relative);
        }
    }
}
