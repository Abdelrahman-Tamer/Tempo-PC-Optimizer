using System;
using System.Collections.Generic;
using System.Diagnostics;
using Tempo.Services;
using Tempo.Services.Optimization.AppSleep;

namespace Tempo.Services.Optimization.Gaming
{
    /// <summary>Closed rule actions. No High/Realtime, affinity,
    /// suspend, thread priority or kill exists here, ever.</summary>
    public enum ProcessRuleAction
    {
        QuietBackground, EcoOnly, BelowNormalOnly, Normal,
        AboveNormalGame
    }

    /// <summary>Persistent intent keyed by normalized full exe
    /// path only. A same-name exe elsewhere is never matched;
    /// a moved exe makes the rule stale, shown as such.</summary>
    public sealed record ProcessRule(string ExePath,
        ProcessRuleAction Action, bool IsGame)
    {
        public static bool TryCreate(string? path,
            ProcessRuleAction action, bool isGame,
            out ProcessRule? rule, out string? error)
        {
            rule = null; error = null;
            if (string.IsNullOrWhiteSpace(path)
                || !System.IO.Path.IsPathFullyQualified(path.Trim())
                || !path.Trim().EndsWith(".exe",
                    StringComparison.OrdinalIgnoreCase))
            {
                error = "Rule needs a full .exe path.";
                return false;
            }
            if (action == ProcessRuleAction.AboveNormalGame
                && !isGame)
            {
                error = "AboveNormal is only for a game rule.";
                return false;
            }
            rule = new ProcessRule(
                System.IO.Path.GetFullPath(path.Trim()), action,
                isGame);
            return true;
        }

        public bool Matches(ProcessIdentity identity)
            => !string.IsNullOrWhiteSpace(identity.Path)
               && string.Equals(
                   System.IO.Path.GetFullPath(ExePath),
                   System.IO.Path.GetFullPath(identity.Path),
                   StringComparison.OrdinalIgnoreCase);
    }

    public sealed record GamingOptions(
        bool SwitchPowerPlan = false,
        bool MemoryTrimOnce = false,
        bool AutoDetect = false);

    public sealed record PlannedChange(ProcessIdentity Identity,
        ProcessRule Rule, string Description, string? Rejection);

    public sealed record GamingPreview(
        IReadOnlyList<PlannedChange> Changes,
        ProcessIdentity? Game, IReadOnlyList<string> Lines)
    {
        public bool IsEmpty => Changes.Count == 0;
    }

    public sealed record GamingResult(bool Success, string Status,
        IReadOnlyList<string> Notes);

    /// <summary>Serializable snapshot in the session journal.</summary>
    public sealed record JournalSnapshot(int Pid, DateTime StartTime,
        string Path, string Name, int SessionId, string Priority,
        uint EcoControl, uint EcoState, string EcoKind,
        bool PriorityOnly)
    {
        public ProcessIdentity Identity
            => new ProcessIdentity(Pid, StartTime, Path, Name,
                SessionId);
        public ProcessPriorityClass PriorityClass
            => Enum.TryParse<ProcessPriorityClass>(Priority,
                out var p) ? p : ProcessPriorityClass.Normal;
    }

    public sealed record GamingJournal(DateTime StartedUtc,
        JournalSnapshot? Game,
        IReadOnlyList<JournalSnapshot> Snapshots,
        string? PowerOriginalGuid, string? PowerAppliedGuid);

    public interface IGamingJournalStore
    {
        void Save(GamingJournal journal);
        GamingJournal? Load();
        void Clear();
    }

    public interface IPowerPlanAdapter
    {
        bool IsOnAcPower { get; }
        Guid? ActiveScheme { get; }
        /// <summary>Existing High Performance scheme only;
        /// null on Modern Standby / Balanced-only devices.</summary>
        Guid? ExistingHighPerformanceScheme { get; }
        bool TrySetActive(Guid scheme, out string? error);
    }

    public interface IMemoryTrimAdapter
    {
        /// <summary>Trim exact identities once; returns count.</summary>
        int TrimOnce(IReadOnlyList<ProcessIdentity> targets);
    }

    public interface IGameSettingsReader
    {
        /// <summary>Read-only status lines; never writes.</summary>
        IReadOnlyList<string> StatusLines();
    }
}
