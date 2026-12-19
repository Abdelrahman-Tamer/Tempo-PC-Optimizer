using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Microsoft.Win32;
using Tempo.Services.Optimization.Transactions;

namespace Tempo.Services.Optimization.Privacy
{
    public enum TweakScope
    {
        System,
        User
    }

    public enum TweakRisk
    {
        Safe,
        Caution
    }

    /// <summary>Read from the device, never assumed. ManagedByPolicy is
    /// read-only: a policy value Tempo did not write (organization,
    /// MDM, another tool) is never overwritten — "no forcing" per the
    /// master plan. Tempo's own applied system tweaks classify as
    /// Applied via the transaction ledger and roll back normally.</summary>
    public enum TweakStateKind
    {
        Applied,
        NotApplied,
        Custom,
        ManagedByPolicy,
        Unknown
    }

    /// <summary>One fixed registry value of a tweak. Paths and names
    /// exist only here in code — never in a batch plan, never free.
    /// AppliedEncoded is the kind-tagged applied value ("D:1",
    /// "S:0"); RestoreValues is the closed set of DWord values a
    /// rollback may write back (system tweaks only).</summary>
    public sealed record TweakValueSpec(
        RegistryHive Hive,
        string SubKey,
        string Name,
        string AppliedEncoded,
        IReadOnlyList<uint>? RestoreValues = null);

    /// <summary>HKLM/HKCU policy value that overrides a user tweak.
    /// When present with a managing value, the HKCU write would be
    /// ignored by Windows, so the tweak is ManagedByPolicy instead of
    /// a placebo. ManagingValues null means any present value manages
    /// (0 and 1 are both policy decisions); otherwise only the listed
    /// values manage (LetAppsRunInBackground 0 = user in control).</summary>
    public sealed record PolicyOverrideSpec(
        string SubKey,
        string Name,
        IReadOnlyList<uint>? ManagingValues = null);

    public sealed record PrivacyTweak(
        string Id,
        TweakScope Scope,
        TweakRisk Risk,
        string TitleKey,
        string DescKey,
        IReadOnlyList<TweakValueSpec> Values,
        PolicyOverrideSpec? PolicyOverride = null,
        bool RequiresSignOut = false);

    public sealed record TweakSnapshot(
        PrivacyTweak Tweak,
        IReadOnlyDictionary<string, string?> Values)
    {
        public bool AllMissing => Values.Values.All(v => v == null);

        public bool IsApplied => Tweak.Values.All(spec =>
            Values.TryGetValue(spec.Name, out var value)
            && string.Equals(value, spec.AppliedEncoded,
                StringComparison.Ordinal));

        public StateValue ToStateValue() => AllMissing
            ? new StateValue.Missing()
            : new StateValue.Text(TweakSnapshotCodec.Encode(Values));
    }

    public sealed record TweakState(
        PrivacyTweak Tweak,
        TweakStateKind Kind,
        TweakSnapshot Snapshot)
    {
        public bool CanApply => Kind == TweakStateKind.NotApplied
            || Kind == TweakStateKind.Custom;
    }

    /// <summary>Snapshot wire/ledger encoding: JSON object of fixed
    /// value name to kind-tagged value or null (Missing). Same
    /// kind-tag scheme as Slice 4 PrivacyTraces so rollback restores
    /// bytes and kinds exactly, including a Custom original.</summary>
    public static class TweakSnapshotCodec
    {
        public static string Encode(
            IReadOnlyDictionary<string, string?> values)
            => JsonSerializer.Serialize(values);

        public static bool TryDecode(string? json,
            out Dictionary<string, string?> values)
        {
            values = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(json) || json.Length > 4096)
                return false;
            try
            {
                var parsed = JsonSerializer
                    .Deserialize<Dictionary<string, string?>>(json);
                if (parsed == null)
                    return false;
                values = new Dictionary<string, string?>(parsed,
                    StringComparer.Ordinal);
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        public static Dictionary<string, string?> FromState(
            PrivacyTweak tweak, StateValue state)
        {
            if (state is StateValue.Missing)
            {
                return tweak.Values.ToDictionary(v => v.Name,
                    _ => (string?)null, StringComparer.Ordinal);
            }
            if (state is StateValue.Text text
                && TryDecode(text.Value, out var values))
            {
                return values;
            }
            throw new InvalidOperationException(
                "Tweak snapshot state has an unexpected shape.");
        }

        public static Dictionary<string, string?> AppliedValues(
            PrivacyTweak tweak)
            => tweak.Values.ToDictionary(v => v.Name,
                v => (string?)v.AppliedEncoded, StringComparer.Ordinal);

        /// <summary>Closed-schema validation used by the elevated
        /// handler: keys are exactly the tweak's fixed value names,
        /// every value is Missing or a DWord inside the documented
        /// restore range. Apply mode additionally requires the exact
        /// fixed applied snapshot — the plan cannot choose values.</summary>
        public static bool ValidateDesired(PrivacyTweak tweak,
            IReadOnlyDictionary<string, string?> desired, bool applyMode,
            out string error)
        {
            error = string.Empty;
            if (desired.Count != tweak.Values.Count
                || tweak.Values.Any(spec => !desired.ContainsKey(spec.Name)))
            {
                error = "Desired state keys must be exactly the "
                    + "tweak's fixed values.";
                return false;
            }
            foreach (var spec in tweak.Values)
            {
                string? value = desired[spec.Name];
                if (applyMode)
                {
                    if (!string.Equals(value, spec.AppliedEncoded,
                            StringComparison.Ordinal))
                    {
                        error = "Apply values are fixed by the catalog.";
                        return false;
                    }
                    continue;
                }
                if (value == null)
                    continue;
                if (spec.RestoreValues == null
                    || !TryParseDWord(value, out uint number)
                    || !spec.RestoreValues.Contains(number))
                {
                    error = "Restore value outside the documented "
                        + "range for " + spec.Name + ".";
                    return false;
                }
            }
            return true;
        }

        public static bool TryParseDWord(string? encoded, out uint value)
        {
            value = 0;
            return encoded != null
                && encoded.StartsWith("D:", StringComparison.Ordinal)
                && uint.TryParse(encoded.Substring(2),
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out value);
        }
    }

    /// <summary>Registry seam so tests use a fake store and never
    /// touch the real registry. Encoded values carry their kind.</summary>
    public interface ITweakRegistryStore
    {
        string? Read(RegistryHive hive, string subKey, string name);
        void Write(RegistryHive hive, string subKey, string name,
            string? encoded);
    }

    public sealed class WindowsTweakRegistryStore : ITweakRegistryStore
    {
        public string? Read(RegistryHive hive, string subKey, string name)
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive,
                RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(subKey);
            if (key == null)
                return null;
            object? raw = key.GetValue(name, null,
                RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (raw == null)
                return null;
            return EncodeValue(key.GetValueKind(name), raw);
        }

        public void Write(RegistryHive hive, string subKey, string name,
            string? encoded)
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive,
                RegistryView.Registry64);
            using var key = baseKey.CreateSubKey(subKey);
            if (key == null)
                throw new InvalidOperationException(
                    "Cannot open registry key for writing.");
            if (encoded == null)
            {
                key.DeleteValue(name, throwOnMissingValue: false);
                return;
            }
            var decoded = DecodeValue(encoded);
            key.SetValue(name, decoded.Value, decoded.Kind);
        }

        internal static string EncodeValue(RegistryValueKind kind,
            object raw) => kind switch
        {
            RegistryValueKind.String => "S:" + raw,
            RegistryValueKind.ExpandString => "E:" + raw,
            RegistryValueKind.MultiString => "M:"
                + JsonSerializer.Serialize((string[])raw),
            // Registry DWord/QWord surface as signed int/long. The
            // snapshot encoding is culture-invariant; DWord is the
            // unsigned bit pattern so high-bit custom values do not
            // become negative or localized text that rollback cannot
            // parse.
            RegistryValueKind.DWord => "D:" + unchecked((uint)(int)raw)
                .ToString(CultureInfo.InvariantCulture),
            RegistryValueKind.QWord => "Q:" + ((long)raw)
                .ToString(CultureInfo.InvariantCulture),
            RegistryValueKind.Binary => "B:"
                + Convert.ToBase64String((byte[])raw),
            _ => "S:" + raw
        };

        internal static (object Value, RegistryValueKind Kind)
            DecodeValue(string encoded)
        {
            if (encoded.Length < 2 || encoded[1] != ':')
                return (encoded, RegistryValueKind.String);
            string body = encoded.Substring(2);
            return encoded[0] switch
            {
                'E' => (body, RegistryValueKind.ExpandString),
                'M' => (JsonSerializer.Deserialize<string[]>(body)
                    ?? Array.Empty<string>(),
                    RegistryValueKind.MultiString),
                'D' => (DecodeDWord(body), RegistryValueKind.DWord),
                'Q' => (long.Parse(body, CultureInfo.InvariantCulture),
                    RegistryValueKind.QWord),
                'B' => (Convert.FromBase64String(body),
                    RegistryValueKind.Binary),
                _ => (body, RegistryValueKind.String)
            };
        }

        private static int DecodeDWord(string body)
            => uint.TryParse(body, NumberStyles.None,
                    CultureInfo.InvariantCulture, out uint value)
                ? unchecked((int)value)
                // Legacy snapshots encoded the signed int directly.
                : int.Parse(body, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Closed catalog of 8 honest tweaks (Slice 5). No Defender,
    /// SmartScreen, Windows Update, Pagefile, TCP/IP, services
    /// (Slice 6), Copilot/Widgets/Recall/Bing, and no Registry
    /// Cleaner. Telemetry writes 1 (Required) only — never 0, which
    /// Home/Pro treats as 1 and would be a false "fully off" promise.
    /// Visual effects never write Font Smoothing, Thumbnails,
    /// VisualFXSetting, or UserPreferencesMask.
    /// </summary>
    public static class TweakCatalog
    {
        public const string TelemetryId = "telemetry-required-only";
        public const string DeliveryOptimizationId =
            "delivery-optimization-no-peering";
        public const string ActivityHistoryId = "activity-history-off";
        public const string AdvertisingIdId = "advertising-id-off";
        public const string TailoredExperiencesId =
            "tailored-experiences-off";
        public const string AppLaunchTrackingId =
            "app-launch-tracking-off";
        public const string BackgroundUwpId = "background-uwp-off";
        public const string VisualEffectsId = "visual-effects-reduced";

        public static readonly IReadOnlyList<PrivacyTweak> All = new[]
        {
            new PrivacyTweak(TelemetryId, TweakScope.System,
                TweakRisk.Caution, "PrivacyTweakTelemetryTitle",
                "PrivacyTweakTelemetryDesc",
                new[]
                {
                    new TweakValueSpec(RegistryHive.LocalMachine,
                        @"SOFTWARE\Policies\Microsoft\Windows\DataCollection",
                        "AllowTelemetry", "D:1",
                        new uint[] { 0, 1, 2, 3 })
                }),
            new PrivacyTweak(DeliveryOptimizationId, TweakScope.System,
                TweakRisk.Caution, "PrivacyTweakDeliveryTitle",
                "PrivacyTweakDeliveryDesc",
                new[]
                {
                    new TweakValueSpec(RegistryHive.LocalMachine,
                        @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization",
                        "DODownloadMode", "D:0",
                        new uint[] { 0, 1, 2, 3, 99, 100 })
                }),
            new PrivacyTweak(ActivityHistoryId, TweakScope.System,
                TweakRisk.Caution, "PrivacyTweakActivityTitle",
                "PrivacyTweakActivityDesc",
                new[]
                {
                    new TweakValueSpec(RegistryHive.LocalMachine,
                        @"SOFTWARE\Policies\Microsoft\Windows\System",
                        "PublishUserActivities", "D:0",
                        new uint[] { 0, 1 }),
                    new TweakValueSpec(RegistryHive.LocalMachine,
                        @"SOFTWARE\Policies\Microsoft\Windows\System",
                        "UploadUserActivities", "D:0",
                        new uint[] { 0, 1 })
                }),
            new PrivacyTweak(AdvertisingIdId, TweakScope.User,
                TweakRisk.Safe, "PrivacyTweakAdvertisingTitle",
                "PrivacyTweakAdvertisingDesc",
                new[]
                {
                    new TweakValueSpec(RegistryHive.CurrentUser,
                        @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo",
                        "Enabled", "D:0")
                },
                new PolicyOverrideSpec(
                    @"SOFTWARE\Policies\Microsoft\Windows\AdvertisingInfo",
                    "DisabledByGroupPolicy")),
            new PrivacyTweak(TailoredExperiencesId, TweakScope.User,
                TweakRisk.Safe, "PrivacyTweakTailoredTitle",
                "PrivacyTweakTailoredDesc",
                new[]
                {
                    new TweakValueSpec(RegistryHive.CurrentUser,
                        @"Software\Microsoft\Windows\CurrentVersion\Privacy",
                        "TailoredExperiencesWithDiagnosticDataEnabled",
                        "D:0")
                },
                new PolicyOverrideSpec(
                    @"SOFTWARE\Policies\Microsoft\Windows\CloudContent",
                    "DisableTailoredExperiencesWithDiagnosticData")),
            new PrivacyTweak(AppLaunchTrackingId, TweakScope.User,
                TweakRisk.Safe, "PrivacyTweakAppLaunchTitle",
                "PrivacyTweakAppLaunchDesc",
                new[]
                {
                    new TweakValueSpec(RegistryHive.CurrentUser,
                        @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                        "Start_TrackProgs", "D:0")
                },
                new PolicyOverrideSpec(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer",
                    "NoInstrumentation")),
            new PrivacyTweak(BackgroundUwpId, TweakScope.User,
                TweakRisk.Caution, "PrivacyTweakBackgroundTitle",
                "PrivacyTweakBackgroundDesc",
                new[]
                {
                    new TweakValueSpec(RegistryHive.CurrentUser,
                        @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications",
                        "GlobalUserDisabled", "D:1")
                },
                new PolicyOverrideSpec(
                    @"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy",
                    "LetAppsRunInBackground",
                    new uint[] { 1, 2 }),
                RequiresSignOut: true),
            new PrivacyTweak(VisualEffectsId, TweakScope.User,
                TweakRisk.Caution, "PrivacyTweakVisualTitle",
                "PrivacyTweakVisualDesc",
                new[]
                {
                    new TweakValueSpec(RegistryHive.CurrentUser,
                        @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                        "EnableTransparency", "D:0"),
                    new TweakValueSpec(RegistryHive.CurrentUser,
                        @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                        "TaskbarAnimations", "D:0"),
                    new TweakValueSpec(RegistryHive.CurrentUser,
                        @"Control Panel\Desktop\WindowMetrics",
                        "MinAnimate", "S:0")
                },
                RequiresSignOut: true)
        };

        public static PrivacyTweak? Find(string? id)
            => All.FirstOrDefault(t => string.Equals(t.Id, id,
                StringComparison.Ordinal));

        public static PrivacyTweak? FindSystem(string? id)
            => All.FirstOrDefault(t => t.Scope == TweakScope.System
                && string.Equals(t.Id, id, StringComparison.Ordinal));
    }
}
