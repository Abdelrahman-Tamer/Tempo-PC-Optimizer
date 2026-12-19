using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Tempo.Services;
using Tempo.Services.Optimization.AppSleep;

namespace Tempo.Services.Optimization.Gaming
{
    public enum GamingSessionState
    {
        Idle, Armed, Active, Restoring
    }

    /// <summary>
    /// Gaming Mode session: manual start/stop primary, opt-in
    /// auto-detect by exact foreground exe path with debounce.
    /// Quiets selected background apps (EcoQoS/BelowNormal),
    /// optional AboveNormal for the game itself, optional
    /// existing High Performance power plan on AC only, optional
    /// one-shot Memory Trim at start. Snapshot journal is
    /// written before the first mutation; stop, game exit,
    /// Tempo exit and crash recovery all restore exact
    /// instances only. No FPS is promised. No UAC, no new
    /// BatchActionId: everything here is current-user scope.
    /// </summary>
    public sealed class GamingSessionCoordinator
    {
        public static readonly TimeSpan AutoDebounce =
            TimeSpan.FromSeconds(3);

        private readonly IProcessQuietingAdapter _adapter;
        private readonly AppSleepService _protections;
        private readonly IPowerPlanAdapter _power;
        private readonly IMemoryTrimAdapter _trim;
        private readonly IGamingJournalStore _journal;
        private readonly Func<DateTime> _clock;

        private GamingJournal? _active;
        private ProcessIdentity? _pendingGame;
        private DateTime _pendingSince;

        public GamingSessionCoordinator(
            IProcessQuietingAdapter? adapter = null,
            IPowerPlanAdapter? power = null,
            IMemoryTrimAdapter? trim = null,
            IGamingJournalStore? journal = null,
            Func<DateTime>? clock = null)
        {
            _adapter = adapter ?? new WindowsProcessQuietingAdapter();
            _protections = new AppSleepService(_adapter);
            _power = power ?? new WindowsPowerPlanAdapter();
            _trim = trim ?? new WindowsMemoryTrimAdapter();
            _journal = journal ?? new FileGamingJournalStore();
            _clock = clock ?? (() => DateTime.UtcNow);
        }

        public GamingSessionState State { get; private set; }
            = GamingSessionState.Idle;

        public ProcessIdentity? ActiveGame => _active?.Game?.Identity;

        private IReadOnlyList<(ProcessIdentity, long)> Live()
            => _adapter.ListCurrentSession();

        public GamingPreview Preview(
            IReadOnlyList<ProcessRule> rules, GamingOptions options)
        {
            var live = Live();
            var changes = new List<PlannedChange>();
            ProcessIdentity? game = null;
            foreach (var rule in rules)
            {
                foreach (var (identity, _) in live.Where(
                             x => rule.Matches(x.Item1)))
                {
                    bool isGameInstance = rule.IsGame;
                    if (isGameInstance) game = identity;
                    string? rejection = _protections.RejectReason(
                        identity, allowForeground: isGameInstance);
                    changes.Add(new PlannedChange(identity, rule,
                        Describe(rule), rejection));
                }
            }
            var lines = changes.Select(c =>
                (c.Rejection == null ? "" : "Skip: ")
                + c.Identity.Name + " (PID " + c.Identity.Pid
                + ") -> " + c.Description
                + (c.Rejection == null
                    ? "" : " [" + c.Rejection + "]")).ToList();
            if (options.SwitchPowerPlan)
                lines.Add(!_power.IsOnAcPower
                    ? "Power plan: skipped on battery."
                    : _power.ExistingHighPerformanceScheme == null
                        ? "Power plan: no existing High Performance "
                          + "scheme (Modern Standby/Balanced only); "
                          + "skipped honestly."
                        : "Power plan: switch to existing High "
                          + "Performance, restore on stop.");
            if (options.MemoryTrimOnce)
                lines.Add("Memory Trim: once at start for eligible "
                    + "background apps. Temporary working-set "
                    + "release, not extra RAM.");
            lines.Add("Gaming Mode quiets selected background "
                + "apps; it does not guarantee FPS.");
            return new GamingPreview(changes, game, lines);
        }

        private static string Describe(ProcessRule rule)
            => rule.Action switch
            {
                ProcessRuleAction.QuietBackground
                    => "EcoQoS + BelowNormal",
                ProcessRuleAction.EcoOnly => "EcoQoS only",
                ProcessRuleAction.BelowNormalOnly
                    => "BelowNormal only",
                ProcessRuleAction.Normal => rule.IsGame
                    ? "Game marker (no priority change)"
                    : "Normal priority",
                ProcessRuleAction.AboveNormalGame
                    => "AboveNormal (opt-in, game only)",
                _ => rule.Action.ToString()
            };

        public GamingResult Start(GamingPreview preview,
            GamingOptions options)
        {
            if (State == GamingSessionState.Active)
                return new GamingResult(false,
                    "Session already active.", Array.Empty<string>());
            var notes = new List<string>();
            var snapshots = new List<JournalSnapshot>();
            var applicable = preview.Changes
                .Where(c => c.Rejection == null)
                .GroupBy(c => c.Identity.Pid)
                .Select(g => g.First()).ToList();
            foreach (var change in applicable)
            {
                // A Normal game rule is only a session marker:
                // it never becomes a mutation snapshot, so
                // Restore can never write to the game.
                if (change.Rule.IsGame
                    && change.Rule.Action
                        == ProcessRuleAction.Normal)
                    continue;
                if (!_adapter.TryReadState(change.Identity,
                        out var priority, out uint c, out uint st,
                        out bool known, out string? error))
                {
                    notes.Add("Skip " + change.Identity.Name
                        + ": " + (error ?? "not readable"));
                    continue;
                }
                snapshots.Add(new JournalSnapshot(
                    change.Identity.Pid, change.Identity.StartTime,
                    change.Identity.Path, change.Identity.Name,
                    change.Identity.SessionId, priority.ToString(),
                    known ? c : 0, known ? st : 0,
                    !known ? nameof(EcoQoSState.UnknownSystemManaged)
                    : (c & 1) != 0 && (st & 1) != 0
                        ? nameof(EcoQoSState.Eco)
                        : nameof(EcoQoSState.High),
                    change.Rule.Action
                        == ProcessRuleAction.AboveNormalGame));
            }
            Guid? powerOriginal = _power.ActiveScheme;
            Guid? powerTarget = options.SwitchPowerPlan
                && _power.IsOnAcPower
                ? _power.ExistingHighPerformanceScheme : null;
            // ActiveGame identity comes straight from the
            // preview, regardless of TryReadState: a protected
            // game whose state cannot be read must still end
            // the session on exit. This marker is separate
            // from the mutation snapshots above.
            var gameSnapshot = snapshots.FirstOrDefault(s =>
                preview.Game != null
                && s.Pid == preview.Game.Pid
                && s.StartTime == preview.Game.StartTime)
                ?? (preview.Game == null ? null
                    : new JournalSnapshot(preview.Game.Pid,
                        preview.Game.StartTime, preview.Game.Path,
                        preview.Game.Name, preview.Game.SessionId,
                        nameof(ProcessPriorityClass.Normal), 0, 0,
                        nameof(EcoQoSState.UnknownSystemManaged),
                        false));
            _active = new GamingJournal(_clock(), gameSnapshot,
                snapshots, powerOriginal?.ToString(),
                powerTarget?.ToString());
            // Journal before the first mutation: crash recovery
            // can always restore from here.
            _journal.Save(_active);

            foreach (var change in applicable)
            {
                if (change.Rule.IsGame
                    && change.Rule.Action
                        == ProcessRuleAction.Normal)
                    continue; // marker only, never rewrites game
                var snap = snapshots.FirstOrDefault(s =>
                    s.Pid == change.Identity.Pid
                    && s.StartTime == change.Identity.StartTime);
                if (snap == null) continue;
                bool ok;
                string? error;
                switch (change.Rule.Action)
                {
                    case ProcessRuleAction.AboveNormalGame:
                        ok = _adapter.TryApplyPriorityOnly(
                            change.Identity,
                            ProcessPriorityClass.AboveNormal,
                            out error);
                        break;
                    case ProcessRuleAction.EcoOnly:
                        ok = _adapter.TryApply(change.Identity,
                            snap.PriorityClass, 1, 1, out error);
                        break;
                    case ProcessRuleAction.BelowNormalOnly:
                        ok = _adapter.TryApply(change.Identity,
                            ProcessPriorityClass.BelowNormal,
                            snap.EcoControl, snap.EcoState,
                            out error);
                        break;
                    case ProcessRuleAction.Normal:
                        ok = _adapter.TryApply(change.Identity,
                            ProcessPriorityClass.Normal, 0, 0,
                            out error);
                        break;
                    default:
                        ok = _adapter.TryApply(change.Identity,
                            ProcessPriorityClass.BelowNormal, 1, 1,
                            out error);
                        break;
                }
                if (!ok)
                    notes.Add("Skipped " + change.Identity.Name
                        + " (protected/access denied): "
                        + (error ?? "apply failed"));
            }
            if (powerTarget != null
                && powerOriginal != powerTarget)
            {
                if (!_power.TrySetActive(powerTarget.Value,
                        out string? error))
                {
                    notes.Add("Power plan switch failed, session "
                        + "continues without it: " + error);
                    _active = _active with
                    {
                        PowerAppliedGuid = null
                    };
                    _journal.Save(_active);
                }
            }
            else if (options.SwitchPowerPlan && powerTarget == null)
            {
                notes.Add(_power.IsOnAcPower
                    ? "Power plan skipped: no existing High "
                      + "Performance scheme."
                    : "Power plan skipped on battery.");
                _active = _active with { PowerAppliedGuid = null };
                _journal.Save(_active);
            }
            if (options.MemoryTrimOnce)
            {
                var targets = Live()
                    .Where(x => _protections.RejectReason(x.Item1)
                                == null
                                && (preview.Game == null
                                    || x.Item1.Pid
                                        != preview.Game.Pid)
                                && x.Item2 >= 40L * 1024 * 1024)
                    .OrderByDescending(x => x.Item2).Take(10)
                    .Select(x => x.Item1).ToList();
                int trimmed = _trim.TrimOnce(targets);
                notes.Add("Memory Trim once: " + trimmed
                    + " background app(s).");
            }
            State = GamingSessionState.Active;
            return new GamingResult(true,
                "Gaming session active. Stop restores everything.",
                notes);
        }

        public GamingResult Stop()
        {
            if (_active == null)
            {
                var loaded = _journal.Load();
                if (loaded == null)
                    return new GamingResult(false,
                        "No active session.", Array.Empty<string>());
                _active = loaded;
            }
            State = GamingSessionState.Restoring;
            var notes = Restore(_active);
            _journal.Clear();
            _active = null;
            State = GamingSessionState.Idle;
            return new GamingResult(true,
                "Session restored.", notes);
        }

        private List<string> Restore(GamingJournal journal)
        {
            var notes = new List<string>();
            foreach (var snap in journal.Snapshots)
            {
                bool ok;
                string? error;
                if (snap.PriorityOnly)
                    ok = _adapter.TryApplyPriorityOnly(snap.Identity,
                        snap.PriorityClass, out error);
                else
                    // Unknown Eco original: 0,0 returns control
                    // to Windows, stated honestly in preview/UI.
                    ok = _adapter.TryApply(snap.Identity,
                        snap.PriorityClass, snap.EcoControl,
                        snap.EcoState, out error);
                if (!ok)
                    notes.Add(snap.Name
                        + " already ended or changed; untouched.");
            }
            if (journal.PowerAppliedGuid != null
                && journal.PowerOriginalGuid != null
                && Guid.TryParse(journal.PowerAppliedGuid,
                    out var applied)
                && Guid.TryParse(journal.PowerOriginalGuid,
                    out var original))
            {
                if (_power.ActiveScheme == applied)
                {
                    if (!_power.TrySetActive(original,
                            out string? error))
                        notes.Add("Power plan restore failed: "
                            + error);
                }
                else
                {
                    notes.Add("Power plan was changed during the "
                        + "session; your choice is left as-is.");
                }
            }
            return notes;
        }

        /// <summary>Crash/Tempo-exit recovery on startup.</summary>
        public GamingResult RecoverOnStartup()
        {
            var journal = _journal.Load();
            if (journal == null)
                return new GamingResult(true, "No session journal.",
                    Array.Empty<string>());
            bool gameAlive = journal.Game != null && Live().Any(x =>
                x.Item1.Pid == journal.Game.Pid
                && x.Item1.StartTime == journal.Game.StartTime
                && string.Equals(x.Item1.Path, journal.Game.Path,
                    StringComparison.OrdinalIgnoreCase));
            if (gameAlive)
            {
                _active = journal;
                State = GamingSessionState.Active;
                return new GamingResult(true,
                    "Gaming session recovered; Stop restores it.",
                    Array.Empty<string>());
            }
            _active = journal;
            var result = Stop();
            return new GamingResult(result.Success,
                "Recovered and restored a previous session.",
                result.Notes);
        }

        /// <summary>Auto-detect tick: exact foreground game path
        /// stable for the debounce starts; Alt-Tab never ends a
        /// session, only exact game-instance exit does.</summary>
        public bool CheckAuto(IReadOnlyList<ProcessRule> rules,
            GamingOptions options)
        {
            if (!options.AutoDetect)
            {
                _pendingGame = null;
                return false;
            }
            if (State == GamingSessionState.Active)
            {
                if (ActiveGame != null && !Live().Any(x =>
                        x.Item1.Pid == ActiveGame.Pid
                        && x.Item1.StartTime == ActiveGame.StartTime))
                {
                    Stop();
                    return true;
                }
                return false;
            }
            State = GamingSessionState.Armed;
            var foreground = Live().FirstOrDefault(x =>
                x.Item1.Pid == _adapter.ForegroundPid).Item1;
            var gameRule = foreground == null ? null
                : rules.FirstOrDefault(r => r.IsGame
                    && r.Matches(foreground));
            if (foreground == null || gameRule == null)
            {
                _pendingGame = null;
                return false;
            }
            if (_pendingGame == null
                || _pendingGame.Pid != foreground.Pid
                || _pendingGame.StartTime != foreground.StartTime)
            {
                _pendingGame = foreground;
                _pendingSince = _clock();
                return false;
            }
            if (_clock() - _pendingSince < AutoDebounce)
                return false;
            _pendingGame = null;
            var preview = Preview(rules, options);
            return Start(preview, options).Success;
        }
    }
}
