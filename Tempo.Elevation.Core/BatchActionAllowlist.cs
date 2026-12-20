using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace Tempo.Services.Elevation
{
    /// <summary>Closed set of exactly 8 production batch actions. Adding an action
    /// requires explicit code change and review — never configuration or reflection.</summary>
    public enum BatchActionId
    {
        SystemRestorePointCreate,
        BootRunApprovedSet,
        BootStartupFolderApprovedSet,
        BootScheduledTaskSetEnabled,
        CleanSystemCategoryPurge,
        CleanDismComponentCleanup,
        PrivacySystemTweakSet,
        ServiceStartupTypeSet
    }

    public sealed class BatchStepException : Exception
    {
        public string ErrorCode { get; }

        public BatchStepException(string errorCode, string message)
            : base(message) => ErrorCode = errorCode;
    }

    public interface IBatchActionHandler
    {
        string ActionId { get; }
        bool ValidateParameters(BatchStep step, out string error);
        StateValue CaptureBefore(BatchStep step);
        StateValue Apply(BatchStep step);
    }

    /// <summary>Locked DISM argument mapping: Analyze and StartComponentCleanup only,
    /// NEVER /ResetBase.</summary>
    public static class DismCommandLine
    {
        public static string ArgumentsFor(string? mode) => mode switch
        {
            "analyze" => "/Online /Cleanup-Image /AnalyzeComponentStore",
            "cleanup" => "/Online /Cleanup-Image /StartComponentCleanup",
            _ => throw new ArgumentOutOfRangeException(nameof(mode),
                "Only 'analyze' and 'cleanup' modes are permitted; /ResetBase is forbidden.")
        };
    }

    public static class BatchActionAllowlist
    {
        public const string RestorePointActionId = "system.restore-point.create";
        public const string RestorePointTargetId = "system-restore-point";
        public const string BootRunApprovedActionId = "boot.run-approved.set";
        public const string BootStartupFolderActionId = "boot.startup-folder-approved.set";
        public const string BootScheduledTaskActionId = "boot.scheduled-task.set-enabled";
        public const string CleanSystemPurgeActionId = "clean.system-category.purge";
        public const string CleanDismActionId = "clean.dism.component-cleanup";
        public const string PrivacySystemTweakActionId = "privacy.system-tweak.set";
        public const string ServiceStartupTypeActionId = "services.startup-type.set";

        private static readonly IReadOnlyDictionary<string, BatchActionId> ProductionActions =
            new Dictionary<string, BatchActionId>(StringComparer.Ordinal)
            {
                [RestorePointActionId] = BatchActionId.SystemRestorePointCreate,
                [BootRunApprovedActionId] = BatchActionId.BootRunApprovedSet,
                [BootStartupFolderActionId] = BatchActionId.BootStartupFolderApprovedSet,
                [BootScheduledTaskActionId] = BatchActionId.BootScheduledTaskSetEnabled,
                [CleanSystemPurgeActionId] = BatchActionId.CleanSystemCategoryPurge,
                [CleanDismActionId] = BatchActionId.CleanDismComponentCleanup,
                [PrivacySystemTweakActionId] = BatchActionId.PrivacySystemTweakSet,
                [ServiceStartupTypeActionId] = BatchActionId.ServiceStartupTypeSet
            };

        private static readonly HashSet<string> AllowedSystemCleanCategories =
            new(StringComparer.Ordinal)
            {
                "win-temp",
                "update-download",
                "cbs-logs",
                "minidump"
            };

        private static readonly HashSet<string> AllowedSystemTweaks =
            new(StringComparer.Ordinal)
            {
                "telemetry-required-only",
                "delivery-optimization-no-peering",
                "activity-history-off"
            };

        private static readonly HashSet<string> AllowedServiceRestoreStates =
            new(StringComparer.Ordinal)
            {
                "automatic",
                "automatic-delayed",
                "manual",
                "disabled"
            };

        public static IReadOnlyCollection<string> ProductionActionIds
            => ProductionActions.Keys.ToList();

        public static bool IsProductionAction(string? actionId)
            => actionId != null && ProductionActions.ContainsKey(actionId);

        public static bool TryGetProductionAction(string? actionId, out BatchActionId action)
        {
            if (actionId == null)
            {
                action = default;
                return false;
            }
            return ProductionActions.TryGetValue(actionId, out action);
        }

        public static bool ValidatePlan(BatchPlan plan, out string error)
            => ValidatePlan(plan, null, allowTestHandlers: false, out error);

        public static bool ValidatePlan(
            BatchPlan plan,
            IReadOnlyDictionary<string, IBatchActionHandler> handlers,
            out string error)
            => ValidatePlan(plan, handlers, allowTestHandlers: false, out error);

        internal static bool ValidatePlan(
            BatchPlan plan,
            IReadOnlyDictionary<string, IBatchActionHandler>? handlers,
            bool allowTestHandlers,
            out string error)
        {
            error = string.Empty;
            if (!IsValidDescriptionKey(plan.RestorePointDescriptionKey))
            {
                error = "Invalid restore point description key.";
                return false;
            }
            if (plan.Steps.Count == 0 && !plan.RequestRestorePoint)
            {
                error = "Plan has nothing to do.";
                return false;
            }
            if (plan.Steps.Count > BatchPlanContract.MaxSteps)
            {
                error = "Plan exceeds step limit.";
                return false;
            }

            var stepIds = new HashSet<string>(StringComparer.Ordinal);
            var actionTargets = new HashSet<string>(StringComparer.Ordinal);

            foreach (var step in plan.Steps)
            {
                if (!IsValidStepId(step.StepId) || !stepIds.Add(step.StepId))
                {
                    error = "Invalid or duplicate stepId.";
                    return false;
                }

                bool isProduction = TryGetProductionAction(step.ActionId, out var action);
                bool isAllowedTest = allowTestHandlers
                    && step.ActionId.StartsWith("batch.test.", StringComparison.Ordinal);

                if (!isProduction && !isAllowedTest)
                {
                    error = "Unregistered or forbidden batch action: " + step.ActionId;
                    return false;
                }

                IBatchActionHandler? handler = null;
                if (handlers != null && !handlers.TryGetValue(step.ActionId, out handler))
                {
                    error = "No handler registered for batch action: " + step.ActionId;
                    return false;
                }

                if (!actionTargets.Add(step.ActionId + "\n" + step.TargetId))
                {
                    error = "Duplicate action/target in plan.";
                    return false;
                }

                if (!IsValidTargetId(step.TargetId))
                {
                    error = "Invalid targetId.";
                    return false;
                }

                if (HardcodedRedList.IsRedListed(step.TargetId)
                    || step.Parameters.Values.Any(p =>
                        p.ValueKind == JsonValueKind.String
                        && HardcodedRedList.IsRedListed(p.GetString())))
                {
                    error = "Step touches a red-listed target.";
                    return false;
                }

                if (plan.RequestRestorePoint && step.ActionId == RestorePointActionId)
                {
                    error = "Restore point requested twice.";
                    return false;
                }

                if (isProduction && !ValidateProductionSemantics(action, step, out error))
                    return false;

                if (handler != null && !handler.ValidateParameters(step, out error))
                    return false;
            }

            return true;
        }

        private static bool ValidateProductionSemantics(BatchActionId action, BatchStep step, out string error)
        {
            error = string.Empty;
            return action switch
            {
                BatchActionId.SystemRestorePointCreate => ValidateRestorePoint(step, out error),
                BatchActionId.BootRunApprovedSet => ValidateBootRun(step, out error),
                BatchActionId.BootStartupFolderApprovedSet => ValidateBootFolder(step, out error),
                BatchActionId.BootScheduledTaskSetEnabled => ValidateBootTask(step, out error),
                BatchActionId.CleanSystemCategoryPurge => ValidateCleanSystem(step, out error),
                BatchActionId.CleanDismComponentCleanup => ValidateCleanDism(step, out error),
                BatchActionId.PrivacySystemTweakSet => ValidatePrivacyTweak(step, out error),
                BatchActionId.ServiceStartupTypeSet => ValidateServiceStartup(step, out error),
                _ => RejectUnknown(out error)
            };
        }

        private static bool RejectUnknown(out string error)
        {
            error = "Unknown action.";
            return false;
        }

        private static bool ValidateRestorePoint(BatchStep step, out string error)
        {
            error = string.Empty;
            if (step.TargetId != RestorePointTargetId)
            {
                error = "Restore point step target is fixed.";
                return false;
            }
            if (step.Parameters.Count != 0)
            {
                error = "Restore point step takes no parameters.";
                return false;
            }
            if (step.ExpectedBefore is not StateValue.Missing)
            {
                error = "Restore point step expects Missing before-state.";
                return false;
            }
            return true;
        }

        private static bool ValidateBootRun(BatchStep step, out string error)
        {
            if (!ExactKeys(step, new[] { "view", "valueName", "approvedBytes" }, out error)
                || !TryGetString(step, "view", out string view, out error)
                || (view != "registry64" && view != "registry32")
                || !TryGetString(step, "valueName", out string valueName, out error)
                || !IsSafeIdentifier(valueName, 255)
                || !TryApprovedBytes(step, out error))
            {
                if (error.Length == 0) error = "Invalid boot.run-approved parameters.";
                return false;
            }
            string expectedTarget = "boot|run|system|" + (view == "registry32" ? "32" : "64")
                + "|" + Uri.EscapeDataString(valueName);
            if (!string.Equals(step.TargetId, expectedTarget, StringComparison.Ordinal))
            {
                error = "TargetId does not match boot.run-approved parameters.";
                return false;
            }
            if (step.ExpectedBefore is not (StateValue.Missing or StateValue.Binary))
            {
                error = "expectedBefore must be Missing or Binary.";
                return false;
            }
            return true;
        }

        private static bool ValidateBootFolder(BatchStep step, out string error)
        {
            if (!ExactKeys(step, new[] { "fileName", "approvedBytes" }, out error)
                || !TryGetString(step, "fileName", out string fileName, out error)
                || !IsSafeIdentifier(fileName, 255)
                || fileName.Contains('\\') || fileName.Contains('/')
                || fileName.Contains("..", StringComparison.Ordinal) || fileName.Contains(':')
                || !TryApprovedBytes(step, out error))
            {
                if (error.Length == 0) error = "Invalid boot.startup-folder-approved parameters.";
                return false;
            }
            string expectedTarget = "boot|folder|system|" + Uri.EscapeDataString(fileName);
            if (!string.Equals(step.TargetId, expectedTarget, StringComparison.Ordinal))
            {
                error = "TargetId does not match boot.startup-folder-approved parameters.";
                return false;
            }
            if (step.ExpectedBefore is not (StateValue.Missing or StateValue.Binary))
            {
                error = "expectedBefore must be Missing or Binary.";
                return false;
            }
            return true;
        }

        private static bool ValidateBootTask(BatchStep step, out string error)
        {
            if (!ExactKeys(step, new[] { "taskPath", "enabled" }, out error)
                || !TryGetString(step, "taskPath", out string taskPath, out error))
            {
                return false;
            }
            var enabledEl = step.Parameters["enabled"];
            if (enabledEl.ValueKind != JsonValueKind.True && enabledEl.ValueKind != JsonValueKind.False)
            {
                error = "enabled must be a boolean.";
                return false;
            }
            if (!taskPath.StartsWith("\\", StringComparison.Ordinal)
                || taskPath.StartsWith("\\\\", StringComparison.Ordinal)
                || taskPath.Length > 512
                || taskPath.Contains("..", StringComparison.Ordinal)
                || taskPath.Contains('/') || taskPath.Contains(':')
                || taskPath.Any(char.IsControl)
                || taskPath.Equals(@"\Microsoft", StringComparison.OrdinalIgnoreCase)
                || taskPath.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase))
            {
                error = "Invalid or protected taskPath.";
                return false;
            }
            string expectedTarget = "boot|task|system|" + Uri.EscapeDataString(taskPath);
            if (!string.Equals(step.TargetId, expectedTarget, StringComparison.Ordinal))
            {
                error = "TargetId does not match boot.scheduled-task parameters.";
                return false;
            }
            if (step.ExpectedBefore is not StateValue.DWord)
            {
                error = "expectedBefore must be DWord.";
                return false;
            }
            return true;
        }

        private static bool ValidateCleanSystem(BatchStep step, out string error)
        {
            if (!ExactKeys(step, new[] { "category", "cutoffHours", "scannedAtUtc" }, out error)
                || !TryGetString(step, "category", out string category, out error)
                || !AllowedSystemCleanCategories.Contains(category)
                || !step.Parameters["cutoffHours"].TryGetInt32(out int cutoffHours)
                || cutoffHours < 24 || cutoffHours > 720
                || !TryGetString(step, "scannedAtUtc", out string scannedText, out error)
                || !DateTimeOffset.TryParse(scannedText, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out _))
            {
                if (error.Length == 0) error = "Invalid clean.system-category.purge parameters.";
                return false;
            }
            if (!string.Equals(step.TargetId, "clean:" + category, StringComparison.Ordinal))
            {
                error = "TargetId does not match system clean category.";
                return false;
            }
            return true;
        }

        private static bool ValidateCleanDism(BatchStep step, out string error)
        {
            if (!ExactKeys(step, new[] { "mode" }, out error)
                || !TryGetString(step, "mode", out string mode, out error)
                || (mode != "analyze" && mode != "cleanup")
                || !string.Equals(step.TargetId, "clean:dism-" + mode, StringComparison.Ordinal))
            {
                error = "Invalid clean.dism.component-cleanup parameters; only 'analyze' and 'cleanup' are permitted.";
                return false;
            }
            if (step.ExpectedBefore is not StateValue.Missing)
            {
                error = "DISM step expects Missing before-state.";
                return false;
            }
            return true;
        }

        private static bool ValidatePrivacyTweak(BatchStep step, out string error)
        {
            if (!ExactKeys(step, new[] { "tweakId", "mode", "desiredState" }, out error)
                || !TryGetString(step, "tweakId", out string tweakId, out error)
                || !AllowedSystemTweaks.Contains(tweakId)
                || !string.Equals(step.TargetId, tweakId, StringComparison.Ordinal)
                || !TryGetString(step, "mode", out string mode, out error)
                || (mode != "apply" && mode != "restore")
                || !TryGetString(step, "desiredState", out _, out error))
            {
                if (error.Length == 0) error = "Invalid privacy.system-tweak.set parameters.";
                return false;
            }
            if (step.ExpectedBefore is not (StateValue.Missing or StateValue.Text))
            {
                error = "expectedBefore must be Missing or Text.";
                return false;
            }
            return true;
        }

        private static bool ValidateServiceStartup(BatchStep step, out string error)
        {
            if (!ExactKeys(step, new[] { "serviceName", "mode", "desiredState" }, out error)
                || !TryGetString(step, "serviceName", out string serviceName, out error)
                || !IsSafeIdentifier(serviceName, 256)
                || !string.Equals(step.TargetId, serviceName, StringComparison.Ordinal)
                || !TryGetString(step, "mode", out string mode, out error)
                || (mode != "apply" && mode != "restore")
                || !TryGetString(step, "desiredState", out string desired, out error))
            {
                if (error.Length == 0) error = "Invalid services.startup-type.set parameters.";
                return false;
            }
            if (mode == "apply" && desired != "manual")
            {
                error = "services.startup-type.set apply mode permits 'manual' only, never 'disabled'.";
                return false;
            }
            if (!AllowedServiceRestoreStates.Contains(desired))
            {
                error = "Desired service startup type is outside the closed enum.";
                return false;
            }
            if (step.ExpectedBefore is StateValue.Text expected)
            {
                if (!AllowedServiceRestoreStates.Contains(expected.Value))
                {
                    error = "expectedBefore is outside the closed service startup enum.";
                    return false;
                }
            }
            else if (step.ExpectedBefore is not StateValue.Missing)
            {
                error = "expectedBefore must be Missing or a service startup type.";
                return false;
            }
            return true;
        }

        private static bool ExactKeys(BatchStep step, string[] keys, out string error)
        {
            error = string.Empty;
            if (step.Parameters.Count != keys.Length || keys.Any(k => !step.Parameters.ContainsKey(k)))
            {
                error = "Parameters do not match the action schema.";
                return false;
            }
            return true;
        }

        private static bool TryGetString(BatchStep step, string name, out string value, out string error)
        {
            value = string.Empty;
            error = string.Empty;
            if (!step.Parameters.TryGetValue(name, out var el) || el.ValueKind != JsonValueKind.String)
            {
                error = $"Parameter '{name}' must be a string.";
                return false;
            }
            value = el.GetString() ?? string.Empty;
            if (value.Length == 0 || value.Length > 4096)
            {
                error = $"Parameter '{name}' is empty or too long.";
                return false;
            }
            return true;
        }

        private static bool TryApprovedBytes(BatchStep step, out string error)
        {
            error = string.Empty;
            var el = step.Parameters["approvedBytes"];
            if (el.ValueKind == JsonValueKind.Null)
                return true;
            if (el.ValueKind != JsonValueKind.String)
            {
                error = "approvedBytes must be base64 or null.";
                return false;
            }
            byte[] bytes;
            try { bytes = Convert.FromBase64String(el.GetString()!); }
            catch (FormatException)
            {
                error = "approvedBytes is not valid base64.";
                return false;
            }
            if (bytes.Length != 12 || (bytes[0] != 0x02 && bytes[0] != 0x03))
            {
                error = "approvedBytes must be 12 bytes starting 0x02/0x03.";
                return false;
            }
            return true;
        }

        private static bool IsSafeIdentifier(string? value, int maxLen)
            => !string.IsNullOrWhiteSpace(value)
               && value.Length <= maxLen
               && !value.Any(char.IsControl);

        internal static bool IsValidStepId(string? stepId)
            => stepId != null && stepId.Length >= 1 && stepId.Length <= 32
               && stepId.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_');

        internal static bool IsValidDescriptionKey(string? key)
            => key != null && key.Length >= 1 && key.Length <= 64
               && key.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

        internal static bool IsValidTargetId(string? targetId)
        {
            if (string.IsNullOrWhiteSpace(targetId) || targetId.Length > 768)
                return false;
            if (targetId.Any(char.IsControl))
                return false;
            if (targetId.Contains("..", StringComparison.Ordinal)
                || targetId.Contains(@"\\", StringComparison.Ordinal)
                || targetId.Contains("//", StringComparison.Ordinal))
                return false;
            if (System.Text.RegularExpressions.Regex.IsMatch(targetId, @"%[A-Za-z_][A-Za-z0-9_]*%"))
                return false;
            if (targetId.Contains(@":\", StringComparison.Ordinal)
                || targetId.Contains(":/", StringComparison.Ordinal))
                return false;
            return true;
        }
    }

    /// <summary>
    /// Second line of defense inside the helper: rejects critical services,
    /// protected registry areas, and banned operations even if parameters were
    /// otherwise well-formed.
    /// </summary>
    public static class HardcodedRedList
    {
        private static readonly HashSet<string> CriticalServices =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "WinDefend", "SecurityHealthService", "Sense",
                "wuauserv", "UsoSvc", "TrustedInstaller", "CryptSvc",
                "mpssvc", "BFE", "Dhcp", "Dnscache", "NlaSvc", "Netman",
                "AudioSrv", "AudioEndpointBuilder",
                "RpcSs", "DcomLaunch", "LSM", "SamSs", "EventLog",
                "PlugPlay", "Power", "ProfSvc", "Schedule", "Winmgmt",
                "UserManager", "SystemEventsBroker"
            };

        private static readonly string[] ProtectedFragments =
        {
            @"windows defender",
            @"windowsupdate",
            @"windows update",
            @"firewall",
            @"tcpip",
            @"memory management",
            @"currentcontrolset\services",
            @"pagefile",
            @"disabledefender",
            @"disablewindowsupdate",
            @"disablefirewall",
            @"registrycleaner",
            @"registry cleaner",
            @"resetbase"
        };

        private static readonly HashSet<string> BannedOperationTokens =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "resetbase",
                "defrag",
                "retrim",
                "ssdtrim",
                "trim"
            };

        public static bool IsRedListed(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            string normalized = value.Trim().ToLowerInvariant().Replace('/', '\\');
            foreach (string fragment in ProtectedFragments)
            {
                if (normalized.Contains(fragment, StringComparison.Ordinal))
                    return true;
            }

            string compact = new string(normalized.Where(char.IsAsciiLetterOrDigit).ToArray());
            foreach (string banned in new[]
                     {
                         "disabledefender", "disablewindowsupdate",
                         "disablefirewall", "registrycleaner",
                         "windowsdefender", "pagefile", "resetbase"
                     })
            {
                if (compact.Contains(banned, StringComparison.Ordinal))
                    return true;
            }

            foreach (string token in normalized.Split(
                         new[] { '\\', ':', ';', ',', ' ', '\t', '|', '=', '-', '_' },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                if (CriticalServices.Contains(token) || BannedOperationTokens.Contains(token))
                    return true;
            }
            return false;
        }
    }
}
