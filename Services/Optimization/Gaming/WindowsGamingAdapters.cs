using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Tempo.Services;

namespace Tempo.Services.Optimization.Gaming
{
    /// <summary>Existing-scheme power switching in user scope.
    /// Never creates Ultimate Performance, never edits scheme
    /// values, never touches overlay registry.</summary>
    public sealed class WindowsPowerPlanAdapter : IPowerPlanAdapter
    {
        private static readonly Guid HighPerformance =
            new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemPowerStatus
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public uint BatteryLifeTime;
            public uint BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GetSystemPowerStatus(
            ref SystemPowerStatus status);

        [DllImport("powrprof.dll")]
        private static extern uint PowerGetActiveScheme(
            IntPtr root, out IntPtr scheme);

        [DllImport("powrprof.dll")]
        private static extern uint PowerSetActiveScheme(
            IntPtr root, ref Guid scheme);

        [DllImport("powrprof.dll")]
        private static extern uint PowerEnumerate(IntPtr root,
            IntPtr scheme, IntPtr subgroup, uint access,
            uint index, byte[] buffer, ref uint size);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        public bool IsOnAcPower
        {
            get
            {
                var status = new SystemPowerStatus();
                return GetSystemPowerStatus(ref status)
                       && status.ACLineStatus == 1;
            }
        }

        public Guid? ActiveScheme
        {
            get
            {
                if (PowerGetActiveScheme(IntPtr.Zero,
                        out IntPtr ptr) != 0 || ptr == IntPtr.Zero)
                    return null;
                try { return Marshal.PtrToStructure<Guid>(ptr); }
                finally { LocalFree(ptr); }
            }
        }

        public Guid? ExistingHighPerformanceScheme
        {
            get
            {
                // ACCESS_SCHEME = 16. Only an enumerated existing
                // scheme may be selected.
                for (uint i = 0; i < 64; i++)
                {
                    var buffer = new byte[16];
                    uint size = 16;
                    uint result = PowerEnumerate(IntPtr.Zero,
                        IntPtr.Zero, IntPtr.Zero, 16, i, buffer,
                        ref size);
                    if (result != 0) break;
                    if (new Guid(buffer) == HighPerformance)
                        return HighPerformance;
                }
                return null;
            }
        }

        public bool TrySetActive(Guid scheme, out string? error)
        {
            uint result = PowerSetActiveScheme(IntPtr.Zero,
                ref scheme);
            error = result == 0 ? null
                : "PowerSetActiveScheme error " + result;
            return result == 0;
        }
    }

    /// <summary>One-shot exact-identity working-set trim.</summary>
    public sealed class WindowsMemoryTrimAdapter
        : IMemoryTrimAdapter
    {
        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool EmptyWorkingSet(IntPtr process);

        public int TrimOnce(IReadOnlyList<ProcessIdentity> targets)
        {
            int trimmed = 0;
            foreach (var identity in targets)
            {
                try
                {
                    using var process =
                        Process.GetProcessById(identity.Pid);
                    string? path = process.MainModule?.FileName;
                    if (process.HasExited
                        || !identity.MatchesLiveProcess(process.Id,
                            process.StartTime, path))
                        continue;
                    if (EmptyWorkingSet(process.Handle)) trimmed++;
                }
                catch (Exception ex) when (ex is not
                    OutOfMemoryException) { }
            }
            return trimmed;
        }
    }

    /// <summary>Game Mode / DVR / HAGS: read-only status plus
    /// Settings deep links. No registry writes: HAGS is
    /// driver-dependent and needs restart, DVR-off breaks
    /// clips, Game Mode is already Windows-managed.</summary>
    public sealed class WindowsGameSettingsReader
        : IGameSettingsReader
    {
        public IReadOnlyList<string> StatusLines()
        {
            string Read(RegistryHive hive, string key, string name)
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(
                        hive, RegistryView.Default);
                    using var sub = baseKey.OpenSubKey(key);
                    object? value = sub?.GetValue(name);
                    return value?.ToString() ?? "default";
                }
                catch (Exception ex) when (ex is not
                    OutOfMemoryException)
                {
                    return "unreadable";
                }
            }
            return new[]
            {
                "Game Mode (AutoGameModeEnabled): " + Read(
                    RegistryHive.CurrentUser,
                    @"Software\Microsoft\GameBar",
                    "AutoGameModeEnabled")
                    + " — ms-settings:gaming-gamemode",
                "Game DVR (GameDVR_Enabled): " + Read(
                    RegistryHive.CurrentUser,
                    @"System\GameConfigStore", "GameDVR_Enabled")
                    + " — ms-settings:gaming-gamedvr",
                "HAGS (HwSchMode): " + Read(
                    RegistryHive.LocalMachine,
                    @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers",
                    "HwSchMode")
                    + " — ms-settings:display-advancedgraphics"
            };
        }

        public static void OpenSettings(string uri)
        {
            if (!uri.StartsWith("ms-settings:",
                    StringComparison.Ordinal))
                return;
            Process.Start(new ProcessStartInfo(uri)
            {
                UseShellExecute = true
            });
        }
    }

    /// <summary>Foreground-change hook, out-of-context only:
    /// no DLL injection, no keyboard/CBT hook. Registered only
    /// while auto-detect is enabled; a light 3s fallback timer
    /// covers hook-registration failure.</summary>
    public sealed class ForegroundWatcher : IDisposable
    {
        private const uint EventSystemForeground = 0x0003;
        private const uint WineventOutOfContext = 0x0000;
        private const uint WineventSkipOwnProcess = 0x0002;

        private delegate void WinEventProc(IntPtr hook, uint ev,
            IntPtr hwnd, int idObject, int idChild, uint thread,
            uint time);

        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(uint min,
            uint max, IntPtr module, WinEventProc callback,
            uint process, uint thread, uint flags);

        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hook);

        private readonly WinEventProc _callback;
        private IntPtr _hook;
        private System.Threading.Timer? _fallback;

        public event Action? ForegroundChanged;
        public bool HookActive => _hook != IntPtr.Zero;

        public ForegroundWatcher()
        {
            _callback = (_, _, _, _, _, _, _) =>
                ForegroundChanged?.Invoke();
        }

        public void Start()
        {
            if (_hook != IntPtr.Zero || _fallback != null) return;
            _hook = SetWinEventHook(EventSystemForeground,
                EventSystemForeground, IntPtr.Zero, _callback, 0,
                0, WineventOutOfContext | WineventSkipOwnProcess);
            if (_hook == IntPtr.Zero)
                _fallback = new System.Threading.Timer(
                    _ => ForegroundChanged?.Invoke(), null,
                    TimeSpan.FromSeconds(3),
                    TimeSpan.FromSeconds(3));
        }

        public void Stop()
        {
            if (_hook != IntPtr.Zero)
            {
                UnhookWinEvent(_hook);
                _hook = IntPtr.Zero;
            }
            _fallback?.Dispose();
            _fallback = null;
        }

        public void Dispose() => Stop();
    }
}
