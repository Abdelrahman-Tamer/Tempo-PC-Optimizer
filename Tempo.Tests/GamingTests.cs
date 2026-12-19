using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Tempo.Services;
using Tempo.Services.Optimization.AppSleep;
using Tempo.Services.Optimization.Gaming;
using Tempo.ViewModels;
using Xunit;

namespace Tempo.Tests
{
    // Slice 8: Gaming Mode. Deterministic fakes only; no real
    // process, power plan or registry is touched.
    public class GamingTests
    {
        private static readonly DateTime Start =
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Local);

        private static ProcessIdentity Id(int pid, string path,
            string name = "app", int session = 1)
            => new ProcessIdentity(pid, Start, path, name, session);

        private sealed class FakeAdapter : IProcessQuietingAdapter
        {
            internal Dictionary<int, (ProcessPriorityClass P,
                uint C, uint S, DateTime Start, bool Known)> State
                { get; } = new();
            internal List<(ProcessIdentity, long)> Live { get; }
                = new();
            public int ForegroundPid { get; set; } = 10;
            public int CurrentSessionId => 1;
            internal HashSet<int> Denied { get; } = new();
            internal HashSet<int> ReadDenied { get; } = new();
            internal List<int> Writes { get; } = new();

            public IReadOnlyList<(ProcessIdentity, long)>
                ListCurrentSession() => Live;

            public bool TryRead(ProcessIdentity identity,
                out ProcessPriorityClass priority, out uint c,
                out uint s, out string? error)
                => TryReadState(identity, out priority, out c,
                    out s, out _, out error);

            public bool TryReadState(ProcessIdentity identity,
                out ProcessPriorityClass priority, out uint c,
                out uint s, out bool known, out string? error)
            {
                priority = ProcessPriorityClass.Normal;
                c = 0; s = 0; known = false; error = null;
                if (ReadDenied.Contains(identity.Pid))
                {
                    error = "Access denied.";
                    return false;
                }
                if (!State.TryGetValue(identity.Pid, out var v)
                    || v.Start != identity.StartTime)
                {
                    error = "Identity changed.";
                    return false;
                }
                priority = v.P; c = v.C; s = v.S;
                known = v.Known;
                return true;
            }

            public bool TryApply(ProcessIdentity identity,
                ProcessPriorityClass priority, uint c, uint s,
                out string? error)
            {
                error = null;
                if (Denied.Contains(identity.Pid))
                {
                    error = "Access denied.";
                    return false;
                }
                if (!State.TryGetValue(identity.Pid, out var v)
                    || v.Start != identity.StartTime)
                {
                    error = "Identity changed.";
                    return false;
                }
                State[identity.Pid] = (priority, c, s, v.Start,
                    true);
                Writes.Add(identity.Pid);
                return true;
            }

            public bool TryApplyPriorityOnly(
                ProcessIdentity identity,
                ProcessPriorityClass priority, out string? error)
            {
                if (!TryReadState(identity, out _, out uint c,
                        out uint s, out _, out error))
                    return false;
                return TryApply(identity, priority, c, s,
                    out error);
            }
        }

        private sealed class FakePower : IPowerPlanAdapter
        {
            internal static readonly Guid Balanced = Guid.NewGuid();
            internal static readonly Guid High = Guid.NewGuid();
            public bool IsOnAcPower { get; set; } = true;
            public Guid? ActiveScheme { get; set; } = Balanced;
            public Guid? ExistingHighPerformanceScheme { get; set; }
                = High;
            public bool TrySetActive(Guid scheme, out string? error)
            {
                ActiveScheme = scheme; error = null; return true;
            }
        }

        private sealed class FakeTrim : IMemoryTrimAdapter
        {
            internal int Calls;
            public int TrimOnce(
                IReadOnlyList<ProcessIdentity> targets)
            {
                Calls++;
                return targets.Count;
            }
        }

        private sealed class FakeJournal : IGamingJournalStore
        {
            internal GamingJournal? Value;
            public void Save(GamingJournal journal) => Value = journal;
            public GamingJournal? Load() => Value;
            public void Clear() => Value = null;
        }

        private static (GamingSessionCoordinator, FakeAdapter,
            FakePower, FakeTrim, FakeJournal) Setup(
            Func<DateTime>? clock = null)
        {
            var adapter = new FakeAdapter();
            var power = new FakePower();
            var trim = new FakeTrim();
            var journal = new FakeJournal();
            var coordinator = new GamingSessionCoordinator(
                adapter, power, trim, journal, clock);
            return (coordinator, adapter, power, trim, journal);
        }

        private static void AddLive(FakeAdapter adapter,
            ProcessIdentity identity, long mb = 100,
            ProcessPriorityClass priority
                = ProcessPriorityClass.Normal,
            bool known = true)
        {
            adapter.Live.Add((identity, mb * 1024 * 1024));
            adapter.State[identity.Pid] = (priority, 0, 0,
                identity.StartTime, known);
        }

        [Fact]
        public void Rule_ExactPathOnly_AndValidation()
        {
            Assert.False(ProcessRule.TryCreate("game.exe",
                ProcessRuleAction.Normal, true, out _, out _));
            Assert.False(ProcessRule.TryCreate(@"C:\Games\game.exe",
                ProcessRuleAction.AboveNormalGame, false,
                out _, out _));
            Assert.True(ProcessRule.TryCreate(@"C:\Games\game.exe",
                ProcessRuleAction.AboveNormalGame, true,
                out var rule, out _));
            Assert.True(rule!.Matches(
                Id(1, @"c:\games\GAME.EXE", "game")));
            Assert.False(rule.Matches(
                Id(2, @"C:\Other\game.exe", "game")));
        }

        [Fact]
        public void StartStop_QuietsBackground_AboveNormalGame_Restores()
        {
            var (coordinator, adapter, power, trim, journal)
                = Setup();
            var game = Id(10, @"C:\Games\game.exe", "game");
            var chat = Id(11, @"C:\Apps\chat.exe", "chat");
            var sameName = Id(12, @"C:\Other\chat.exe", "chat");
            AddLive(adapter, game); AddLive(adapter, chat);
            AddLive(adapter, sameName);
            var rules = new[]
            {
                new ProcessRule(game.Path,
                    ProcessRuleAction.AboveNormalGame, true),
                new ProcessRule(chat.Path,
                    ProcessRuleAction.QuietBackground, false)
            };
            var options = new GamingOptions(
                SwitchPowerPlan: true, MemoryTrimOnce: true);
            var preview = coordinator.Preview(rules, options);
            Assert.Equal(2, preview.Changes.Count);
            Assert.True(coordinator.Start(preview, options)
                .Success);
            Assert.Equal(ProcessPriorityClass.AboveNormal,
                adapter.State[10].P);
            Assert.Equal(ProcessPriorityClass.BelowNormal,
                adapter.State[11].P);
            Assert.Equal(1u, adapter.State[11].C);
            Assert.Equal(ProcessPriorityClass.Normal,
                adapter.State[12].P);
            Assert.Equal(FakePower.High, power.ActiveScheme);
            Assert.Equal(1, trim.Calls);
            Assert.NotNull(journal.Value);

            Assert.True(coordinator.Stop().Success);
            Assert.Equal(ProcessPriorityClass.Normal,
                adapter.State[10].P);
            Assert.Equal(ProcessPriorityClass.Normal,
                adapter.State[11].P);
            Assert.Equal(0u, adapter.State[11].C);
            Assert.Equal(FakePower.Balanced, power.ActiveScheme);
            Assert.Null(journal.Value);
        }

        [Fact]
        public void Protections_AntiCheatForegroundSession0Denied()
        {
            var (coordinator, adapter, _, _, _) = Setup();
            var vgc = Id(20, @"C:\Games\vgc.exe", "vgc");
            var fg = Id(10, @"C:\Apps\fg.exe", "fg");
            var sys = Id(21, @"C:\Apps\sys.exe", "sys", session: 0);
            AddLive(adapter, vgc); AddLive(adapter, fg);
            AddLive(adapter, sys);
            var rules = new[] { vgc, fg, sys }.Select(i =>
                new ProcessRule(i.Path,
                    ProcessRuleAction.QuietBackground, false))
                .ToArray();
            var preview = coordinator.Preview(rules,
                new GamingOptions());
            Assert.All(preview.Changes,
                c => Assert.NotNull(c.Rejection));
        }

        [Fact]
        public void Power_BatteryAndMissingScheme_SkippedHonestly()
        {
            var (coordinator, adapter, power, _, _) = Setup();
            var chat = Id(11, @"C:\Apps\chat.exe", "chat");
            AddLive(adapter, chat);
            var rules = new[]
            {
                new ProcessRule(chat.Path,
                    ProcessRuleAction.QuietBackground, false)
            };
            var options = new GamingOptions(SwitchPowerPlan: true);
            power.IsOnAcPower = false;
            var preview = coordinator.Preview(rules, options);
            Assert.Contains(preview.Lines,
                l => l.Contains("battery"));
            coordinator.Start(preview, options);
            Assert.Equal(FakePower.Balanced, power.ActiveScheme);
            coordinator.Stop();

            power.IsOnAcPower = true;
            power.ExistingHighPerformanceScheme = null;
            preview = coordinator.Preview(rules, options);
            Assert.Contains(preview.Lines,
                l => l.Contains("Modern Standby"));
        }

        [Fact]
        public void Power_UserChangedMidSession_NotOverridden()
        {
            var (coordinator, adapter, power, _, _) = Setup();
            var chat = Id(11, @"C:\Apps\chat.exe", "chat");
            AddLive(adapter, chat);
            var rules = new[]
            {
                new ProcessRule(chat.Path,
                    ProcessRuleAction.QuietBackground, false)
            };
            var options = new GamingOptions(SwitchPowerPlan: true);
            coordinator.Start(coordinator.Preview(rules, options),
                options);
            var userChoice = Guid.NewGuid();
            power.ActiveScheme = userChoice;
            var result = coordinator.Stop();
            Assert.Equal(userChoice, power.ActiveScheme);
            Assert.Contains(result.Notes,
                n => n.Contains("your choice"));
        }

        [Fact]
        public void CrashRecovery_RestoresPowerAndBackground()
        {
            var (coordinator, adapter, power, _, journal) = Setup();
            var chat = Id(11, @"C:\Apps\chat.exe", "chat");
            AddLive(adapter, chat);
            journal.Value = new GamingJournal(DateTime.UtcNow,
                null,
                new[]
                {
                    new JournalSnapshot(11, Start, chat.Path,
                        "chat", 1, "Normal", 0, 0, "High", false)
                },
                FakePower.Balanced.ToString(),
                FakePower.High.ToString());
            adapter.State[11] = (ProcessPriorityClass.BelowNormal,
                1, 1, Start, true);
            power.ActiveScheme = FakePower.High;
            var result = coordinator.RecoverOnStartup();
            Assert.True(result.Success);
            Assert.Equal(ProcessPriorityClass.Normal,
                adapter.State[11].P);
            Assert.Equal(FakePower.Balanced, power.ActiveScheme);
            Assert.Null(journal.Value);
        }

        [Fact]
        public void AutoDetect_Debounce_AltTabKeeps_GameExitRestores()
        {
            var now = DateTime.UtcNow;
            var (coordinator, adapter, _, _, _) =
                Setup(() => now);
            var game = Id(10, @"C:\Games\game.exe", "game");
            var chat = Id(11, @"C:\Apps\chat.exe", "chat");
            AddLive(adapter, game); AddLive(adapter, chat);
            var rules = new[]
            {
                new ProcessRule(game.Path,
                    ProcessRuleAction.Normal, true),
                new ProcessRule(chat.Path,
                    ProcessRuleAction.QuietBackground, false)
            };
            var options = new GamingOptions(AutoDetect: true);
            Assert.False(coordinator.CheckAuto(rules, options));
            now = now.AddSeconds(2);
            Assert.False(coordinator.CheckAuto(rules, options));
            now = now.AddSeconds(2);
            Assert.True(coordinator.CheckAuto(rules, options));
            Assert.Equal(GamingSessionState.Active,
                coordinator.State);
            // Alt-Tab: foreground changes, session stays.
            adapter.ForegroundPid = 11;
            Assert.False(coordinator.CheckAuto(rules, options));
            Assert.Equal(GamingSessionState.Active,
                coordinator.State);
            // Game exits: restore.
            adapter.Live.RemoveAll(x => x.Item1.Pid == 10);
            Assert.True(coordinator.CheckAuto(rules, options));
            Assert.Equal(GamingSessionState.Idle, coordinator.State);
            Assert.Equal(ProcessPriorityClass.Normal,
                adapter.State[11].P);
        }

        [Fact]
        public void ProtectedNormalGame_ReadFails_StartsQuiets_ExitRestores_NoGameWrite()
        {
            var (coordinator, adapter, _, _, journal) = Setup();
            var game = Id(10, @"C:\Games\game.exe", "game");
            var chat = Id(11, @"C:\Apps\chat.exe", "chat");
            AddLive(adapter, game); AddLive(adapter, chat);
            // Protected game: state cannot even be read.
            adapter.ReadDenied.Add(game.Pid);
            var rules = new[]
            {
                new ProcessRule(game.Path,
                    ProcessRuleAction.Normal, true),
                new ProcessRule(chat.Path,
                    ProcessRuleAction.QuietBackground, false)
            };
            var options = new GamingOptions(AutoDetect: true);
            var preview = coordinator.Preview(rules, options);
            Assert.True(coordinator.Start(preview, options)
                .Success);
            // Session starts and background is quieted even
            // though the game state was unreadable.
            Assert.Equal(GamingSessionState.Active,
                coordinator.State);
            Assert.Equal(ProcessPriorityClass.BelowNormal,
                adapter.State[11].P);
            Assert.Equal(1u, adapter.State[11].C);
            // ActiveGame identity survives the read failure,
            // but the marker is not a mutation snapshot.
            Assert.Equal(game.Pid, coordinator.ActiveGame!.Pid);
            Assert.Equal(game.StartTime,
                coordinator.ActiveGame.StartTime);
            Assert.Equal(game.Pid, journal.Value!.Game!.Pid);
            Assert.DoesNotContain(journal.Value.Snapshots,
                s => s.Pid == game.Pid);
            Assert.DoesNotContain(game.Pid, adapter.Writes);

            // Game exit ends the session and restores chat,
            // still without ever writing to the game.
            adapter.Live.RemoveAll(x => x.Item1.Pid == game.Pid);
            Assert.True(coordinator.CheckAuto(rules, options));
            Assert.Equal(GamingSessionState.Idle, coordinator.State);
            Assert.Equal(ProcessPriorityClass.Normal,
                adapter.State[11].P);
            Assert.Equal(0u, adapter.State[11].C);
            Assert.DoesNotContain(game.Pid, adapter.Writes);
            Assert.Null(journal.Value);
        }

        [Fact]
        public void AppSleep_AtomicApply_RollsBackEcoOnPriorityFailure()
        {
            bool ecoSet = false, rolledBack = false;
            bool ok = WindowsProcessQuietingAdapter.ApplyAtomic(
                () => { ecoSet = true; return true; },
                () => throw new InvalidOperationException("denied"),
                () => rolledBack = true, out string? error);
            Assert.False(ok);
            Assert.True(ecoSet);
            Assert.True(rolledBack);
            Assert.Contains("denied", error);
            // Eco failure: priority never attempted.
            bool priorityTried = false;
            ok = WindowsProcessQuietingAdapter.ApplyAtomic(
                () => false,
                () => { priorityTried = true; return true; },
                () => { }, out _);
            Assert.False(ok);
            Assert.False(priorityTried);
        }

        [Fact]
        public void EcoUnknown_WakeReturnsControlToWindows()
        {
            var adapter = new FakeAdapter();
            var chat = Id(11, @"C:\Apps\chat.exe", "chat");
            AddLive(adapter, chat, known: false);
            adapter.State[11] = (ProcessPriorityClass.Normal,
                9, 9, Start, false);
            var sleep = new AppSleepService(adapter);
            var slept = sleep.Sleep(chat);
            Assert.True(slept.Success);
            Assert.Equal(EcoQoSState.UnknownSystemManaged,
                slept.Snapshot!.EcoState);
            Assert.True(sleep.Wake(chat).Success);
            Assert.Equal(0u, adapter.State[11].C);
            Assert.Equal(0u, adapter.State[11].S);
        }

        [Fact]
        public void ViewModel_SelectionInvalidatesPreview_NoConfigureAwait()
        {
            string dir = Path.Combine(Path.GetTempPath(),
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var store = new ProcessRuleStore(
                    Path.Combine(dir, "rules.json"));
                store.Save(new[]
                {
                    new ProcessRule(@"C:\Games\game.exe",
                        ProcessRuleAction.Normal, true)
                });
                var (coordinator, _, _, _, _) = Setup();
                var vm = new GamingViewModel(coordinator, store,
                    new FakeSettings());
                vm.BuildPreview();
                Assert.True(vm.HasPreview);
                vm.Rows[0].IsSelected = false;
                Assert.False(vm.HasPreview);
            }
            finally { Directory.Delete(dir, true); }

            string root = FindRepoRoot();
            string vmSource = File.ReadAllText(Path.Combine(root,
                "ViewModels", "GamingViewModel.cs"));
            Assert.DoesNotContain("ConfigureAwait(false)",
                vmSource);
        }

        private sealed class FakeSettings : IGameSettingsReader
        {
            public IReadOnlyList<string> StatusLines()
                => new[] { "read-only" };
        }

        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null
                   && !File.Exists(Path.Combine(dir.FullName,
                       "Tempo.csproj")))
                dir = dir.Parent;
            return dir?.FullName
                ?? throw new InvalidOperationException("root");
        }
    }
}
