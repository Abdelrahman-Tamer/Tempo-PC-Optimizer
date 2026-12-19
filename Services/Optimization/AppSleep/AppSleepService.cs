using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Tempo.Services;

namespace Tempo.Services.Optimization.AppSleep
{
    public sealed record SleepCandidate(
        ProcessIdentity Identity, long WorkingSetBytes,
        bool CanSleep, string Reason);

    public sealed record SleepSnapshot(
        ProcessIdentity Identity, ProcessPriorityClass Priority,
        uint EcoControlMask, uint EcoStateMask);

    public sealed record SleepResult(
        bool Success, string? Error, SleepSnapshot? Snapshot = null);

    /// <summary>Process power/priority seam for deterministic tests.</summary>
    public interface IProcessQuietingAdapter
    {
        bool TryRead(ProcessIdentity identity,
            out ProcessPriorityClass priority,
            out uint ecoControl, out uint ecoState, out string? error);
        bool TryApply(ProcessIdentity identity,
            ProcessPriorityClass priority, uint ecoControl,
            uint ecoState, out string? error);
        int ForegroundPid { get; }
        int CurrentSessionId { get; }
        IReadOnlyList<(ProcessIdentity Identity, long WorkingSet)>
            ListCurrentSession();
    }

    /// <summary>
    /// App Sleep is manual runtime quieting only: EcoQoS +
    /// BelowNormal for the exact displayed instances, pinned by
    /// PID + creation time + path, current user session only.
    /// It never suspends threads, never touches foreground,
    /// Session 0, protected/elevated/unknown or anti-cheat
    /// processes, never UWP (Windows PLM already suspends those;
    /// background-uwp-off in Slice 5 covers the setting), and has
    /// no watcher daemon. Wake restores the captured original
    /// priority and EcoQoS masks for the same instance only; a
    /// recycled PID is never touched.
    /// </summary>
    public sealed class AppSleepService
    {
        private static readonly HashSet<string> AntiCheatNames =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "EasyAntiCheat", "EasyAntiCheat_EOS", "BEService",
                "vgc", "vgtray", "FACEIT", "faceitclient",
                "BattlEye", "PnkBstrA", "PnkBstrB", "mhyprot",
                "ACE-Helper", "SGuard"
            };

        private static readonly HashSet<string> ProtectedNames =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "System", "Registry", "smss", "csrss", "wininit",
                "winlogon", "services", "lsass", "svchost", "dwm",
                "explorer", "audiodg", "spoolsv", "MsMpEng",
                "SecurityHealthService", "fontdrvhost", "sihost",
                "taskhostw", "ctfmon", "SearchHost", "StartMenuExperienceHost"
            };

        private readonly IProcessQuietingAdapter _adapter;
        private readonly Dictionary<int, SleepSnapshot> _sleeping =
            new Dictionary<int, SleepSnapshot>();

        public AppSleepService(IProcessQuietingAdapter? adapter = null)
            => _adapter = adapter ?? new WindowsProcessQuietingAdapter();

        public IReadOnlyList<SleepSnapshot> Sleeping
            => _sleeping.Values.ToList();

        public IReadOnlyList<SleepCandidate> ListCandidates()
        {
            var result = new List<SleepCandidate>();
            foreach (var (identity, workingSet)
                     in _adapter.ListCurrentSession())
            {
                string? reason = RejectReason(identity);
                result.Add(new SleepCandidate(identity, workingSet,
                    reason == null, reason ?? "Eligible"));
            }
            return result.OrderByDescending(c => c.WorkingSetBytes)
                .ToList();
        }

        internal string? RejectReason(ProcessIdentity identity)
        {
            if (identity.Pid == Environment.ProcessId)
                return "Tempo itself";
            if (identity.SessionId == 0
                || identity.SessionId != _adapter.CurrentSessionId)
                return "Other session";
            if (identity.Pid == _adapter.ForegroundPid)
                return "Foreground app";
            if (string.IsNullOrWhiteSpace(identity.Path))
                return "Unknown path";
            string name = Path.GetFileNameWithoutExtension(identity.Path);
            if (AntiCheatNames.Contains(name)
                || AntiCheatNames.Contains(identity.Name))
                return "Anti-cheat";
            if (ProtectedNames.Contains(name))
                return "Protected system process";
            if (identity.Path.IndexOf(@"\WindowsApps\",
                    StringComparison.OrdinalIgnoreCase) >= 0)
                return "UWP app (Windows manages its background state)";
            string windows = Environment.GetFolderPath(
                Environment.SpecialFolder.Windows);
            if (!string.IsNullOrEmpty(windows)
                && ProcessIdentity.IsUnderDirectory(identity.Path,
                    windows))
                return "Windows system process";
            return null;
        }

        public SleepResult Sleep(ProcessIdentity identity)
        {
            string? reject = RejectReason(identity);
            if (reject != null)
                return new SleepResult(false, reject);
            if (!_adapter.TryRead(identity, out var priority,
                    out uint ecoControl, out uint ecoState,
                    out string? error))
                return new SleepResult(false,
                    error ?? "Process state is not readable "
                    + "(elevated or exited).");
            var snapshot = new SleepSnapshot(identity, priority,
                ecoControl, ecoState);
            // EcoQoS on: control + state mask bit 0
            // (PROCESS_POWER_THROTTLING_EXECUTION_SPEED).
            if (!_adapter.TryApply(identity,
                    ProcessPriorityClass.BelowNormal, 1, 1, out error))
                return new SleepResult(false,
                    error ?? "Could not quiet the process.");
            _sleeping[identity.Pid] = snapshot;
            return new SleepResult(true, null, snapshot);
        }

        public SleepResult Wake(ProcessIdentity identity)
        {
            if (!_sleeping.TryGetValue(identity.Pid,
                    out var snapshot)
                || snapshot.Identity.StartTime != identity.StartTime
                || !string.Equals(snapshot.Identity.Path,
                    identity.Path, StringComparison.OrdinalIgnoreCase))
            {
                return new SleepResult(false,
                    "No sleeping snapshot for this exact instance.");
            }
            if (!_adapter.TryApply(identity, snapshot.Priority,
                    snapshot.EcoControlMask, snapshot.EcoStateMask,
                    out string? error))
            {
                // Exited process: session state ended honestly,
                // nothing else is touched.
                _sleeping.Remove(identity.Pid);
                return new SleepResult(false,
                    error ?? "Process exited; nothing to wake.");
            }
            _sleeping.Remove(identity.Pid);
            return new SleepResult(true, null, snapshot);
        }
    }

    public sealed class WindowsProcessQuietingAdapter
        : IProcessQuietingAdapter
    {
        private const int ProcessPowerThrottling = 4;

        [StructLayout(LayoutKind.Sequential)]
        private struct PowerThrottlingState
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessInformation(
            IntPtr process, int infoClass, ref PowerThrottlingState info,
            int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(
            IntPtr process, int infoClass, ref PowerThrottlingState info,
            int size);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(
            IntPtr window, out uint pid);

        public int ForegroundPid
        {
            get
            {
                IntPtr window = GetForegroundWindow();
                if (window == IntPtr.Zero) return -1;
                GetWindowThreadProcessId(window, out uint pid);
                return (int)pid;
            }
        }

        public int CurrentSessionId
        {
            get
            {
                using var self = Process.GetCurrentProcess();
                return self.SessionId;
            }
        }

        public IReadOnlyList<(ProcessIdentity, long)>
            ListCurrentSession()
        {
            var result = new List<(ProcessIdentity, long)>();
            int session = CurrentSessionId;
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        if (process.SessionId != session) continue;
                        string? path = null;
                        try { path = process.MainModule?.FileName; }
                        catch (Exception ex) when (ex is not
                            OutOfMemoryException) { }
                        result.Add((new ProcessIdentity(process.Id,
                            process.StartTime, path ?? string.Empty,
                            process.ProcessName, process.SessionId),
                            process.WorkingSet64));
                    }
                    catch (Exception ex) when (ex is not
                        OutOfMemoryException)
                    {
                        // Exited/inaccessible: not a candidate.
                    }
                }
            }
            return result;
        }

        private static bool VerifyExact(Process process,
            ProcessIdentity identity, out string? error)
        {
            error = null;
            try
            {
                if (process.HasExited)
                {
                    error = "Process exited.";
                    return false;
                }
                string? path = process.MainModule?.FileName;
                if (!identity.MatchesLiveProcess(process.Id,
                        process.StartTime, path))
                {
                    error = "Process identity changed "
                        + "(PID may have been recycled).";
                    return false;
                }
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                error = "Process is not accessible: " + ex.Message;
                return false;
            }
        }

        public bool TryRead(ProcessIdentity identity,
            out ProcessPriorityClass priority, out uint ecoControl,
            out uint ecoState, out string? error)
        {
            priority = ProcessPriorityClass.Normal;
            ecoControl = 0;
            ecoState = 0;
            try
            {
                using var process = Process.GetProcessById(identity.Pid);
                if (!VerifyExact(process, identity, out error))
                    return false;
                priority = process.PriorityClass;
                var info = new PowerThrottlingState { Version = 1 };
                if (GetProcessInformation(process.Handle,
                        ProcessPowerThrottling, ref info,
                        Marshal.SizeOf<PowerThrottlingState>()))
                {
                    ecoControl = info.ControlMask;
                    ecoState = info.StateMask;
                }
                error = null;
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                error = ex.Message;
                return false;
            }
        }

        public bool TryApply(ProcessIdentity identity,
            ProcessPriorityClass priority, uint ecoControl,
            uint ecoState, out string? error)
        {
            try
            {
                using var process = Process.GetProcessById(identity.Pid);
                if (!VerifyExact(process, identity, out error))
                    return false;
                process.PriorityClass = priority;
                var info = new PowerThrottlingState
                {
                    Version = 1,
                    ControlMask = ecoControl,
                    StateMask = ecoState
                };
                if (!SetProcessInformation(process.Handle,
                        ProcessPowerThrottling, ref info,
                        Marshal.SizeOf<PowerThrottlingState>()))
                {
                    error = "EcoQoS could not be set (Win32 error "
                        + Marshal.GetLastWin32Error() + ").";
                    return false;
                }
                error = null;
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                error = ex.Message;
                return false;
            }
        }
    }
}
