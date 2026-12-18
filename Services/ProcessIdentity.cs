using System;
using System.Collections.Generic;
using System.IO;

namespace Tempo.Services
{
    /// <summary>
    /// Exact identity of one process instance captured when it was displayed to the
    /// user. End Task may only terminate an instance whose PID, start time, and
    /// executable path still match this snapshot, so a same-name process that was
    /// never displayed (or a recycled PID) is never killed (P0 #1).
    /// </summary>
    public sealed record ProcessIdentity(int Pid, DateTime StartTime, string Path, string Name, int SessionId)
    {
        public bool MatchesLiveProcess(int livePid, DateTime liveStartTime, string? livePath)
        {
            if (Pid != livePid) return false;
            if (StartTime != liveStartTime) return false;
            if (string.IsNullOrWhiteSpace(Path) || string.IsNullOrWhiteSpace(livePath)) return false;
            return string.Equals(
                System.IO.Path.GetFullPath(Path),
                System.IO.Path.GetFullPath(livePath),
                StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// From a live snapshot, select only the captured instances that still
        /// match exactly. Same-name instances with other PIDs are never selected.
        /// </summary>
        public static IReadOnlyList<ProcessIdentity> SelectKillTargets(
            IReadOnlyList<ProcessIdentity> captured,
            IEnumerable<ProcessIdentity> live)
        {
            var liveByPid = new Dictionary<int, ProcessIdentity>();
            foreach (var candidate in live)
            {
                liveByPid[candidate.Pid] = candidate;
            }

            var targets = new List<ProcessIdentity>();
            foreach (var identity in captured)
            {
                if (liveByPid.TryGetValue(identity.Pid, out var liveInstance) &&
                    identity.MatchesLiveProcess(liveInstance.Pid, liveInstance.StartTime, liveInstance.Path))
                {
                    targets.Add(identity);
                }
            }
            return targets;
        }

        /// <summary>
        /// Count a termination (and its freed memory) only for instances that
        /// actually exited. A process that survived the kill attempt is not
        /// reported as closed.
        /// </summary>
        public static (int killedCount, double freedMb) SummarizeKillResults(
            IEnumerable<(bool hasExited, double workingSetMb)> results)
        {
            int killedCount = 0;
            double freedMb = 0;
            foreach (var (hasExited, workingSetMb) in results)
            {
                if (!hasExited) continue;
                killedCount++;
                freedMb += workingSetMb;
            }
            return (killedCount, freedMb);
        }

        /// <summary>
        /// A process is protected only when its name is a known system process
        /// AND it runs from an expected system location (or in session 0, where
        /// core system processes have no readable path). A same-name executable
        /// in a user folder is not protected by its name alone (P1 #16).
        /// </summary>
        public static bool IsProtectedProcess(
            string? name,
            string? exePath,
            int sessionId,
            IReadOnlySet<string> protectedNames,
            string windowsDir,
            string programFilesDir,
            string programFilesX86Dir)
        {
            if (string.IsNullOrWhiteSpace(name)) return true;
            if (!protectedNames.Contains(name.Trim())) return false;
            if (sessionId == 0) return true;
            if (string.IsNullOrWhiteSpace(exePath)) return false;

            return IsUnderDirectory(exePath, windowsDir) ||
                   IsUnderDirectory(exePath, programFilesDir) ||
                   IsUnderDirectory(exePath, programFilesX86Dir);
        }

        internal static bool IsUnderDirectory(string path, string directory)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(directory))
                return false;

            string fullPath = System.IO.Path.GetFullPath(path).TrimEnd('\\', '/');
            string fullDir = System.IO.Path.GetFullPath(directory).TrimEnd('\\', '/');
            return fullPath.Equals(fullDir, StringComparison.OrdinalIgnoreCase) ||
                   fullPath.StartsWith(fullDir + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                   fullPath.StartsWith(fullDir + System.IO.Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
    }
}
