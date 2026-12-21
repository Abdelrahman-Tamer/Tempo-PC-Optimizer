using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Tempo.Services.Elevation;

namespace Tempo.Services
{
    public static class TuneConstants
    {
        public const string PrivacyHkcuActionId = "privacy.hkcu-tweak.set";
        public const string PowerPlanActionId = "profiles.powerplan.set";
        public const string VisualFxActionId = "profiles.visual-fx.set";
    }

    public enum VisualEffectsPreset
    {
        Balanced = 0,
        BestAppearance = 1,
        BestPerformance = 2,
        Custom = 3
    }

    public sealed record HkcuRegistryDwordTarget(
        string SubKey,
        string ValueName,
        uint PrivacyEnabledValue,
        uint? WindowsDefaultValue);

    public sealed record HkcuPrivacyTweakDefinition(
        string TweakId,
        IReadOnlyList<HkcuRegistryDwordTarget> Targets);

    public sealed record ServiceLiveStatus(
        bool Exists,
        string StartType,
        bool IsRunning);

    public sealed record PowerSchemeInfo(
        Guid SchemeGuid,
        string FriendlyName,
        bool IsActive);

    public sealed record VisualEffectsSnapshot(
        VisualEffectsPreset Preset,
        StateValue State);

    /// <summary>
    /// Real OS adapters for Tune Privacy (HKCU + read-only HKLM), Safe Services
    /// status queries (Win32 SCM), Windows Power Schemes (powrprof.dll), and
    /// Visual Effects (HKCU Explorer/Desktop flags). Zero placebo behavior.
    /// </summary>
    public static class TuneSystemService
    {
        private const string VisualEffectsSubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects";
        private const string DesktopSubKey = @"Control Panel\Desktop";
        private const string WindowMetricsSubKey = @"Control Panel\Desktop\WindowMetrics";
        private const string ExplorerAdvancedSubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";

        // Standard Windows UserPreferencesMask presets (8 bytes) for Best Appearance vs Best Performance
        private static readonly byte[] BestAppearanceMask = { 0x9E, 0x1E, 0x07, 0x80, 0x12, 0x00, 0x00, 0x00 };
        private static readonly byte[] BalancedMask = { 0x9E, 0x1E, 0x07, 0x80, 0x12, 0x00, 0x00, 0x00 };
        private static readonly byte[] BestPerformanceMask = { 0x90, 0x12, 0x03, 0x80, 0x10, 0x00, 0x00, 0x00 };

        private static readonly IReadOnlyDictionary<string, HkcuPrivacyTweakDefinition> HkcuTweaksMap =
            new Dictionary<string, HkcuPrivacyTweakDefinition>(StringComparer.Ordinal)
            {
                ["advertising-id-off"] = new(
                    "advertising-id-off",
                    new[]
                    {
                        new HkcuRegistryDwordTarget(
                            @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo",
                            "Enabled",
                            0u,
                            1u)
                    }),
                ["tailored-experiences-off"] = new(
                    "tailored-experiences-off",
                    new[]
                    {
                        new HkcuRegistryDwordTarget(
                            @"Software\Microsoft\Windows\Privacy",
                            "TailoredExperiencesWithDiagnosticDataEnabled",
                            0u,
                            1u)
                    }),
                ["start-bing-search-off"] = new(
                    "start-bing-search-off",
                    new[]
                    {
                        new HkcuRegistryDwordTarget(
                            @"Software\Policies\Microsoft\Windows\Explorer",
                            "DisableSearchBoxSuggestions",
                            1u,
                            null)
                    }),
                ["feedback-frequency-never"] = new(
                    "feedback-frequency-never",
                    new[]
                    {
                        new HkcuRegistryDwordTarget(
                            @"Software\Microsoft\Siuf\Rules",
                            "NumberOfSIUFInPeriod",
                            0u,
                            null)
                    }),
                ["tips-and-lockscreen-off"] = new(
                    "tips-and-lockscreen-off",
                    new[]
                    {
                        new HkcuRegistryDwordTarget(
                            @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager",
                            "SubscribedContent-338389Enabled",
                            0u,
                            1u),
                        new HkcuRegistryDwordTarget(
                            @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager",
                            "RotatingLockScreenOverlayEnabled",
                            0u,
                            1u),
                        new HkcuRegistryDwordTarget(
                            @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager",
                            "SubscribedContent-338387Enabled",
                            0u,
                            1u)
                    })
            };

        public static IReadOnlyDictionary<string, HkcuPrivacyTweakDefinition> HkcuPrivacyTweaks => HkcuTweaksMap;

        public static (bool IsPrivacyEnabled, StateValue CurrentState) ReadHkcuPrivacyState(string tweakId)
        {
            if (!HkcuTweaksMap.TryGetValue(tweakId, out var def))
                return (false, new StateValue.Missing());

            var pairs = new List<(string ValueName, uint? Value)>(def.Targets.Count);
            bool anyPresent = false;
            bool allMatchPrivacy = true;

            foreach (var target in def.Targets)
            {
                uint? val = ReadDword(RegistryHive.CurrentUser, RegistryView.Default, target.SubKey, target.ValueName);
                if (val.HasValue)
                    anyPresent = true;
                if (val != target.PrivacyEnabledValue)
                    allMatchPrivacy = false;
                pairs.Add((target.ValueName, val));
            }

            StateValue state = anyPresent
                ? new StateValue.Text(TuneCatalog.SerializeDwordSnapshot(pairs))
                : new StateValue.Missing();

            return (allMatchPrivacy, state);
        }

        public static StateValue ApplyHkcuPrivacyTweak(string tweakId, bool enablePrivacy)
        {
            if (!HkcuTweaksMap.TryGetValue(tweakId, out var def))
                throw new ArgumentOutOfRangeException(nameof(tweakId), "Unknown HKCU privacy tweak.");

            foreach (var target in def.Targets)
            {
                if (enablePrivacy)
                {
                    WriteDword(RegistryHive.CurrentUser, target.SubKey, target.ValueName, target.PrivacyEnabledValue);
                }
                else if (target.WindowsDefaultValue.HasValue)
                {
                    WriteDword(RegistryHive.CurrentUser, target.SubKey, target.ValueName, target.WindowsDefaultValue.Value);
                }
                else
                {
                    DeleteValue(RegistryHive.CurrentUser, target.SubKey, target.ValueName);
                }
            }

            return ReadHkcuPrivacyState(tweakId).CurrentState;
        }

        public static bool RestoreHkcuPrivacySnapshot(string tweakId, StateValue beforeState, out string? error)
        {
            error = null;
            if (!HkcuTweaksMap.TryGetValue(tweakId, out var def))
            {
                error = "Unknown HKCU privacy tweak.";
                return false;
            }

            try
            {
                if (beforeState is StateValue.Missing)
                {
                    foreach (var target in def.Targets)
                        DeleteValue(RegistryHive.CurrentUser, target.SubKey, target.ValueName);
                    return true;
                }

                if (beforeState is StateValue.Text text)
                {
                    var sysShape = new SystemPrivacyTweakDefinition(
                        def.TweakId,
                        def.Targets.Select(t => new RegistryDwordTarget(t.SubKey, t.ValueName, t.PrivacyEnabledValue)).ToList());
                    if (!TuneCatalog.TryParseRestoreState(sysShape, text.Value, out var map, out string parseError))
                    {
                        error = parseError;
                        return false;
                    }

                    foreach (var target in def.Targets)
                    {
                        if (map.TryGetValue(target.ValueName, out uint? val) && val.HasValue)
                            WriteDword(RegistryHive.CurrentUser, target.SubKey, target.ValueName, val.Value);
                        else
                            DeleteValue(RegistryHive.CurrentUser, target.SubKey, target.ValueName);
                    }
                    return true;
                }

                error = "Unsupported HKCU privacy state value.";
                return false;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                error = ex.Message;
                return false;
            }
        }

        public static (bool IsPrivacyEnabled, StateValue CurrentState) ReadHklmPrivacyState(string tweakId)
        {
            if (!TuneCatalog.SystemPrivacyTweaks.TryGetValue(tweakId, out var def))
                return (false, new StateValue.Missing());

            var pairs = new List<(string ValueName, uint? Value)>(def.Targets.Count);
            bool anyPresent = false;
            bool allMatchPrivacy = true;

            foreach (var target in def.Targets)
            {
                uint? val = ReadDword(RegistryHive.LocalMachine, RegistryView.Registry64, target.SubKey, target.ValueName);
                if (val.HasValue)
                    anyPresent = true;
                if (val != target.TargetValue)
                    allMatchPrivacy = false;
                pairs.Add((target.ValueName, val));
            }

            StateValue state = anyPresent
                ? new StateValue.Text(TuneCatalog.SerializeDwordSnapshot(pairs))
                : new StateValue.Missing();

            return (allMatchPrivacy, state);
        }

        public static ServiceLiveStatus ReadServiceLiveStatus(string serviceName)
        {
            if (string.IsNullOrWhiteSpace(serviceName)
                || HardcodedRedList.IsCriticalService(serviceName))
            {
                return new ServiceLiveStatus(false, "manual", false);
            }

            IntPtr scm = OpenSCManagerW(null, null, 0x0001); // SC_MANAGER_CONNECT
            if (scm == IntPtr.Zero)
                return new ServiceLiveStatus(false, "manual", false);

            try
            {
                IntPtr svc = OpenServiceW(scm, serviceName, 0x0001 | 0x0004); // SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS
                if (svc == IntPtr.Zero)
                    return new ServiceLiveStatus(false, "manual", false);

                try
                {
                    string startType = "manual";
                    QueryServiceConfigW(svc, IntPtr.Zero, 0, out int bytesNeeded);
                    if (bytesNeeded > 0)
                    {
                        IntPtr buf = Marshal.AllocHGlobal(bytesNeeded);
                        try
                        {
                            if (QueryServiceConfigW(svc, buf, bytesNeeded, out _))
                            {
                                uint rawStart = unchecked((uint)Marshal.ReadInt32(buf, 4));
                                startType = rawStart switch
                                {
                                    2 => ReadDelayedAutoStart(svc) ? "automatic-delayed" : "automatic",
                                    4 => "disabled",
                                    _ => "manual"
                                };
                            }
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(buf);
                        }
                    }

                    bool isRunning = false;
                    IntPtr statusBuf = Marshal.AllocHGlobal(36); // sizeof(SERVICE_STATUS_PROCESS)
                    try
                    {
                        if (QueryServiceStatusEx(svc, 0, statusBuf, 36, out _))
                        {
                            int currentState = Marshal.ReadInt32(statusBuf, 4); // dwCurrentState offset = 4
                            isRunning = currentState == 4; // SERVICE_RUNNING
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(statusBuf);
                    }

                    return new ServiceLiveStatus(true, startType, isRunning);
                }
                finally
                {
                    CloseServiceHandle(svc);
                }
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        public static IReadOnlyList<PowerSchemeInfo> GetAvailablePowerSchemes(out Guid activeSchemeGuid)
        {
            activeSchemeGuid = GetActivePowerSchemeGuid();
            var list = new List<PowerSchemeInfo>();

            uint index = 0;
            uint bufSize = 16;
            IntPtr guidBuf = Marshal.AllocHGlobal(16);
            try
            {
                while (true)
                {
                    bufSize = 16;
                    uint res = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 16 /* ACCESS_SCHEME */, index, guidBuf, ref bufSize);
                    if (res == 259 /* ERROR_NO_MORE_ITEMS */)
                        break;
                    if (res != 0)
                        break;

                    Guid schemeGuid = Marshal.PtrToStructure<Guid>(guidBuf);
                    string name = ReadPowerSchemeFriendlyName(schemeGuid);
                    if (string.IsNullOrWhiteSpace(name))
                        name = schemeGuid.ToString("D");
                    list.Add(new PowerSchemeInfo(schemeGuid, name, schemeGuid == activeSchemeGuid));
                    index++;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(guidBuf);
            }

            if (list.Count == 0 && activeSchemeGuid != Guid.Empty)
            {
                string activeName = ReadPowerSchemeFriendlyName(activeSchemeGuid);
                list.Add(new PowerSchemeInfo(
                    activeSchemeGuid,
                    string.IsNullOrWhiteSpace(activeName) ? "Active Plan" : activeName,
                    true));
            }

            return list;
        }

        public static Guid GetActivePowerSchemeGuid()
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr ptr) != 0 || ptr == IntPtr.Zero)
                return Guid.Empty;
            try
            {
                return Marshal.PtrToStructure<Guid>(ptr);
            }
            finally
            {
                LocalFree(ptr);
            }
        }

        public static bool SetActivePowerScheme(Guid schemeGuid)
        {
            if (schemeGuid == Guid.Empty)
                return false;
            Guid g = schemeGuid;
            return PowerSetActiveScheme(IntPtr.Zero, ref g) == 0;
        }

        public static VisualEffectsSnapshot ReadVisualEffectsSnapshot()
        {
            uint? fx = ReadDword(RegistryHive.CurrentUser, RegistryView.Default, VisualEffectsSubKey, "VisualFXSetting");
            byte[]? mask = ReadBinary(RegistryHive.CurrentUser, DesktopSubKey, "UserPreferencesMask");
            string? minAnim = ReadString(RegistryHive.CurrentUser, WindowMetricsSubKey, "MinAnimate");
            uint? taskbarAnim = ReadDword(RegistryHive.CurrentUser, RegistryView.Default, ExplorerAdvancedSubKey, "TaskbarAnimations");

            VisualEffectsPreset preset = fx switch
            {
                1 => VisualEffectsPreset.BestAppearance,
                2 => VisualEffectsPreset.BestPerformance,
                3 => VisualEffectsPreset.Custom,
                _ => VisualEffectsPreset.Balanced
            };

            if (!fx.HasValue && mask == null && minAnim == null && !taskbarAnim.HasValue)
                return new VisualEffectsSnapshot(preset, new StateValue.Missing());

            string json = SerializeVisualSnapshot(fx, mask, minAnim, taskbarAnim);
            return new VisualEffectsSnapshot(preset, new StateValue.Text(json));
        }

        public static StateValue ApplyVisualEffectsPreset(VisualEffectsPreset preset)
        {
            if (preset == VisualEffectsPreset.Custom)
                preset = VisualEffectsPreset.Balanced;

            uint fxSetting = (uint)preset;
            byte[] mask = preset switch
            {
                VisualEffectsPreset.BestAppearance => BestAppearanceMask,
                VisualEffectsPreset.BestPerformance => BestPerformanceMask,
                _ => BalancedMask
            };
            string minAnimate = preset == VisualEffectsPreset.BestPerformance ? "0" : "1";
            uint taskbarAnimations = preset == VisualEffectsPreset.BestPerformance ? 0u : 1u;

            WriteDword(RegistryHive.CurrentUser, VisualEffectsSubKey, "VisualFXSetting", fxSetting);
            WriteBinary(RegistryHive.CurrentUser, DesktopSubKey, "UserPreferencesMask", mask);
            WriteString(RegistryHive.CurrentUser, WindowMetricsSubKey, "MinAnimate", minAnimate);
            WriteDword(RegistryHive.CurrentUser, ExplorerAdvancedSubKey, "TaskbarAnimations", taskbarAnimations);

            NotifyUserSettingsChanged();
            return ReadVisualEffectsSnapshot().State;
        }

        public static bool RestoreVisualEffectsSnapshot(StateValue beforeState, out string? error)
        {
            error = null;
            try
            {
                if (beforeState is StateValue.Missing)
                {
                    DeleteValue(RegistryHive.CurrentUser, VisualEffectsSubKey, "VisualFXSetting");
                    DeleteValue(RegistryHive.CurrentUser, DesktopSubKey, "UserPreferencesMask");
                    DeleteValue(RegistryHive.CurrentUser, WindowMetricsSubKey, "MinAnimate");
                    DeleteValue(RegistryHive.CurrentUser, ExplorerAdvancedSubKey, "TaskbarAnimations");
                    NotifyUserSettingsChanged();
                    return true;
                }

                if (beforeState is not StateValue.Text text)
                {
                    error = "Unsupported visual effects state value.";
                    return false;
                }

                using var doc = JsonDocument.Parse(text.Value);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    error = "Invalid visual effects state payload.";
                    return false;
                }

                if (root.TryGetProperty("VisualFXSetting", out var fxEl) && fxEl.ValueKind == JsonValueKind.String)
                {
                    string raw = fxEl.GetString() ?? "M";
                    if (raw == "M") DeleteValue(RegistryHive.CurrentUser, VisualEffectsSubKey, "VisualFXSetting");
                    else if (raw.StartsWith("D:", StringComparison.Ordinal) && uint.TryParse(raw.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out uint val))
                        WriteDword(RegistryHive.CurrentUser, VisualEffectsSubKey, "VisualFXSetting", val);
                }

                if (root.TryGetProperty("UserPreferencesMask", out var maskEl) && maskEl.ValueKind == JsonValueKind.String)
                {
                    string raw = maskEl.GetString() ?? "M";
                    if (raw == "M") DeleteValue(RegistryHive.CurrentUser, DesktopSubKey, "UserPreferencesMask");
                    else if (raw.StartsWith("B:", StringComparison.Ordinal))
                        WriteBinary(RegistryHive.CurrentUser, DesktopSubKey, "UserPreferencesMask", Convert.FromBase64String(raw.Substring(2)));
                }

                if (root.TryGetProperty("MinAnimate", out var minEl) && minEl.ValueKind == JsonValueKind.String)
                {
                    string raw = minEl.GetString() ?? "M";
                    if (raw == "M") DeleteValue(RegistryHive.CurrentUser, WindowMetricsSubKey, "MinAnimate");
                    else if (raw.StartsWith("S:", StringComparison.Ordinal))
                        WriteString(RegistryHive.CurrentUser, WindowMetricsSubKey, "MinAnimate", raw.Substring(2));
                }

                if (root.TryGetProperty("TaskbarAnimations", out var tbEl) && tbEl.ValueKind == JsonValueKind.String)
                {
                    string raw = tbEl.GetString() ?? "M";
                    if (raw == "M") DeleteValue(RegistryHive.CurrentUser, ExplorerAdvancedSubKey, "TaskbarAnimations");
                    else if (raw.StartsWith("D:", StringComparison.Ordinal) && uint.TryParse(raw.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out uint val))
                        WriteDword(RegistryHive.CurrentUser, ExplorerAdvancedSubKey, "TaskbarAnimations", val);
                }

                NotifyUserSettingsChanged();
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                error = ex.Message;
                return false;
            }
        }

        private static string SerializeVisualSnapshot(uint? fx, byte[]? mask, string? minAnim, uint? taskbarAnim)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteString("VisualFXSetting", fx.HasValue ? $"D:{fx.Value.ToString(CultureInfo.InvariantCulture)}" : "M");
                writer.WriteString("UserPreferencesMask", mask != null ? $"B:{Convert.ToBase64String(mask)}" : "M");
                writer.WriteString("MinAnimate", minAnim != null ? $"S:{minAnim}" : "M");
                writer.WriteString("TaskbarAnimations", taskbarAnim.HasValue ? $"D:{taskbarAnim.Value.ToString(CultureInfo.InvariantCulture)}" : "M");
                writer.WriteEndObject();
            }
            return Encoding.UTF8.GetString(stream.ToArray());
        }

        private static string ReadPowerSchemeFriendlyName(Guid schemeGuid)
        {
            Guid g = schemeGuid;
            uint size = 0;
            uint res = PowerReadFriendlyName(IntPtr.Zero, ref g, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);
            if (res != 0 && res != 234 /* ERROR_MORE_DATA */)
                return string.Empty;
            if (size == 0)
                return string.Empty;

            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PowerReadFriendlyName(IntPtr.Zero, ref g, IntPtr.Zero, IntPtr.Zero, buf, ref size) != 0)
                    return string.Empty;
                int charCount = (int)(size / 2);
                return (Marshal.PtrToStringUni(buf, charCount) ?? string.Empty).TrimEnd('\0').Trim();
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        private static void NotifyUserSettingsChanged()
        {
            try
            {
                // Non-blocking broadcast (WM_SETTINGCHANGE = 0x001A, HWND_BROADCAST = 0xFFFF)
                SendNotifyMessageW(new IntPtr(0xFFFF), 0x001A, IntPtr.Zero, "WindowMetrics");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }

        private static uint? ReadDword(RegistryHive hive, RegistryView view, string subKey, string valueName)
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(subKey, writable: false);
            return key?.GetValue(valueName) switch
            {
                int i => unchecked((uint)i),
                uint u => u,
                _ => null
            };
        }

        private static byte[]? ReadBinary(RegistryHive hive, string subKey, string valueName)
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var key = baseKey.OpenSubKey(subKey, writable: false);
            return key?.GetValue(valueName) as byte[];
        }

        private static string? ReadString(RegistryHive hive, string subKey, string valueName)
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var key = baseKey.OpenSubKey(subKey, writable: false);
            return key?.GetValue(valueName) as string;
        }

        private static void WriteDword(RegistryHive hive, string subKey, string valueName, uint value)
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var key = baseKey.CreateSubKey(subKey, writable: true);
            key?.SetValue(valueName, unchecked((int)value), RegistryValueKind.DWord);
        }

        private static void WriteBinary(RegistryHive hive, string subKey, string valueName, byte[] value)
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var key = baseKey.CreateSubKey(subKey, writable: true);
            key?.SetValue(valueName, value, RegistryValueKind.Binary);
        }

        private static void WriteString(RegistryHive hive, string subKey, string valueName, string value)
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var key = baseKey.CreateSubKey(subKey, writable: true);
            key?.SetValue(valueName, value, RegistryValueKind.String);
        }

        private static void DeleteValue(RegistryHive hive, string subKey, string valueName)
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var key = baseKey.OpenSubKey(subKey, writable: true);
            key?.DeleteValue(valueName, throwOnMissingValue: false);
        }

        private static bool ReadDelayedAutoStart(IntPtr svc)
        {
            IntPtr infoPtr = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                if (QueryServiceConfig2W(svc, 3 /* SERVICE_CONFIG_DELAYED_AUTO_START_INFO */, infoPtr, sizeof(int), out _))
                    return Marshal.ReadInt32(infoPtr) != 0;
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(infoPtr);
            }
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryServiceConfigW(IntPtr hService, IntPtr lpServiceConfig, int cbBufSize, out int pcbBytesNeeded);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryServiceConfig2W(IntPtr hService, uint dwInfoLevel, IntPtr lpBuffer, int cbBufSize, out int pcbBytesNeeded);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryServiceStatusEx(IntPtr hService, int infoLevel, IntPtr lpBuffer, int cbBufSize, out int pcbBytesNeeded);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseServiceHandle(IntPtr hSCObject);

        [DllImport("powrprof.dll")]
        private static extern uint PowerGetActiveScheme(IntPtr UserRootPowerKey, out IntPtr ActivePolicyGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerSetActiveScheme(IntPtr UserRootPowerKey, ref Guid SchemeGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerEnumerate(
            IntPtr RootPowerKey,
            IntPtr SchemeGuid,
            IntPtr SubGroupOfPowerSettingsGuid,
            uint AccessFlags,
            uint Index,
            IntPtr Buffer,
            ref uint BufferSize);

        [DllImport("powrprof.dll", CharSet = CharSet.Unicode)]
        private static extern uint PowerReadFriendlyName(
            IntPtr RootPowerKey,
            ref Guid SchemeGuid,
            IntPtr SubGroupOfPowerSettingsGuid,
            IntPtr PowerSettingGuid,
            IntPtr Buffer,
            ref uint BufferSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SendNotifyMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, string lParam);
    }
}
