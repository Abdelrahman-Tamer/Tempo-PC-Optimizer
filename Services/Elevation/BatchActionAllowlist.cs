using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Tempo.Services.Optimization.Transactions;

namespace Tempo.Services.Elevation
{
    /// <summary>Closed set of production batch actions. Adding an action
    /// is a code change plus advisor review plus the user's permission
    /// gate — never configuration, reflection, or a plugin. Test actions
    /// (batch.test.*) are banned from the Release binary by construction:
    /// they exist only as fake handlers injected by tests, so the
    /// production registry below rejects them like any unknown action.</summary>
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

    /// <summary>One allowlisted action. ValidateParameters runs for the
    /// whole plan before any step executes; CaptureBefore feeds the
    /// optimistic-concurrency check against the plan's expectedBefore.</summary>
    public interface IBatchActionHandler
    {
        string ActionId { get; }
        bool ValidateParameters(BatchStep step, out string error);
        StateValue CaptureBefore(BatchStep step);
        StateValue Apply(BatchStep step);
    }

    public static class BatchActionAllowlist
    {
        public const string RestorePointActionId = "system.restore-point.create";
        public const string RestorePointTargetId = "system-restore-point";
        // Slice 3 boot actions, approved by the user 2026-12-19.
        // Exactly these three; no service, shell-extension, delete or
        // generic-registry action exists.
        public const string BootRunApprovedActionId = "boot.run-approved.set";
        public const string BootStartupFolderActionId =
            "boot.startup-folder-approved.set";
        public const string BootScheduledTaskActionId =
            "boot.scheduled-task.set-enabled";
        // Slice 4 cleaner actions, approved by the user 2026-12-19.
        // Exactly these two; no service stop, no free path, no
        // DISM /ResetBase.
        public const string CleanSystemPurgeActionId =
            "clean.system-category.purge";
        public const string CleanDismActionId =
            "clean.dism.component-cleanup";
        // Slice 5 privacy action, approved by the user 2026-12-19.
        // Exactly one; closed 3-tweak target enum, hardcoded paths
        // in the handler, fixed apply values, no free registry.
        public const string PrivacySystemTweakActionId =
            "privacy.system-tweak.set";
        // Slice 6 services action, approved by the user 2026-12-19.
        // Exactly one; closed catalog target, apply writes Manual
        // only, restore writes the recorded original only.
        public const string ServiceStartupTypeActionId =
            "services.startup-type.set";

        private static readonly IReadOnlyDictionary<string, BatchActionId>
            ProductionActions = new Dictionary<string, BatchActionId>(
                StringComparer.Ordinal)
            {
                [RestorePointActionId] = BatchActionId.SystemRestorePointCreate,
                [BootRunApprovedActionId] = BatchActionId.BootRunApprovedSet,
                [BootStartupFolderActionId] =
                    BatchActionId.BootStartupFolderApprovedSet,
                [BootScheduledTaskActionId] =
                    BatchActionId.BootScheduledTaskSetEnabled,
                [CleanSystemPurgeActionId] =
                    BatchActionId.CleanSystemCategoryPurge,
                [CleanDismActionId] =
                    BatchActionId.CleanDismComponentCleanup,
                [PrivacySystemTweakActionId] =
                    BatchActionId.PrivacySystemTweakSet,
                [ServiceStartupTypeActionId] =
                    BatchActionId.ServiceStartupTypeSet
            };

        public static IReadOnlyCollection<string> ProductionActionIds
            => ProductionActions.Keys.ToList();

        public static bool TryGetProductionAction(string actionId,
            out BatchActionId action)
            => ProductionActions.TryGetValue(actionId, out action);

        /// <summary>Validate the whole plan before execution: registered
        /// actions only, unique steps, sane targets, red-list, and each
        /// handler's parameter schema. Any failure rejects everything.</summary>
        public static bool ValidatePlan(BatchPlan plan,
            IReadOnlyDictionary<string, IBatchActionHandler> handlers,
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
            var stepIds = new HashSet<string>(StringComparer.Ordinal);
            var actionTargets = new HashSet<string>(StringComparer.Ordinal);
            foreach (var step in plan.Steps)
            {
                if (!IsValidStepId(step.StepId) || !stepIds.Add(step.StepId))
                {
                    error = "Invalid or duplicate stepId.";
                    return false;
                }
                if (!handlers.TryGetValue(step.ActionId, out var handler))
                {
                    error = "Unregistered batch action: " + step.ActionId;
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
                if (plan.RequestRestorePoint
                    && step.ActionId == RestorePointActionId)
                {
                    // Step 0 already creates the point; an explicit step
                    // would create it twice inside one UAC.
                    error = "Restore point requested twice.";
                    return false;
                }
                if (!handler.ValidateParameters(step, out error))
                    return false;
            }
            return true;
        }

        internal static bool IsValidStepId(string? stepId)
            => stepId != null && stepId.Length >= 1 && stepId.Length <= 32
               && stepId.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'
                                  || c == '_');

        internal static bool IsValidDescriptionKey(string? key)
            => key != null && key.Length >= 1 && key.Length <= 64
               && key.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

        internal static bool IsValidTargetId(string? targetId)
        {
            if (string.IsNullOrWhiteSpace(targetId) || targetId.Length > 768)
                return false;
            if (targetId.Contains("..", StringComparison.Ordinal))
                return false;
            return !targetId.Any(char.IsControl);
        }
    }

    /// <summary>
    /// Second line of defense inside the helper: even if a future
    /// allowlist entry were added carelessly, a step whose target or
    /// string parameters name a critical service, a protected registry
    /// area, or a banned operation is rejected before execution.
    /// Matching is case-insensitive on normalized text.
    /// </summary>
    public static class HardcodedRedList
    {
        private static readonly HashSet<string> CriticalServices =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                // Defender / security
                "WinDefend", "SecurityHealthService", "Sense",
                // Windows Update / servicing
                "wuauserv", "UsoSvc", "TrustedInstaller", "CryptSvc",
                // Firewall / networking
                "mpssvc", "BFE", "Dhcp", "Dnscache", "NlaSvc", "Netman",
                // Audio
                "AudioSrv", "AudioEndpointBuilder",
                // Core system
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
            @"registry cleaner"
        };

        public static bool IsRedListed(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;
            string normalized = value.Trim().ToLowerInvariant()
                .Replace('/', '\\');
            foreach (string fragment in ProtectedFragments)
            {
                if (normalized.Contains(fragment, StringComparison.Ordinal))
                    return true;
            }
            // Separator-insensitive pass so "disable-defender" and
            // "disable_defender" cannot slip past "disabledefender".
            string compact = new string(normalized
                .Where(char.IsAsciiLetterOrDigit).ToArray());
            foreach (string banned in new[]
                     {
                         "disabledefender", "disablewindowsupdate",
                         "disablefirewall", "registrycleaner",
                         "windowsdefender", "pagefile"
                     })
            {
                if (compact.Contains(banned, StringComparison.Ordinal))
                    return true;
            }
            // Service names match as whole tokens so a future legitimate
            // target containing a service name as a substring of a longer
            // word is not blocked, while "WinDefend", "service:WinDefend"
            // and "services\WinDefend" all are.
            foreach (string token in normalized.Split(
                         new[] { '\\', ':', ';', ',', ' ', '\t', '|', '=' },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                if (CriticalServices.Contains(token))
                    return true;
            }
            return false;
        }
    }

    /// <summary>Create a System
    /// Restore Point inside the batch's single UAC. No settings are
    /// changed and the creation-frequency value is never written.</summary>
    internal sealed class RestorePointBatchHandler : IBatchActionHandler
    {
        private readonly IRestorePointService _restorePoints;

        internal RestorePointOutcome? LastOutcome { get; private set; }

        internal RestorePointBatchHandler(IRestorePointService restorePoints)
            => _restorePoints = restorePoints;

        public string ActionId => BatchActionAllowlist.RestorePointActionId;

        public bool ValidateParameters(BatchStep step, out string error)
        {
            error = string.Empty;
            if (step.TargetId != BatchActionAllowlist.RestorePointTargetId)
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

        public StateValue CaptureBefore(BatchStep step)
            => new StateValue.Missing();

        public StateValue Apply(BatchStep step)
        {
            LastOutcome = _restorePoints.TryBegin("Tempo: batch restore point");
            // The outcome (including honest skips) is reported in the
            // batch result; the step itself applied as requested.
            return new StateValue.Text(LastOutcome.Status.ToString());
        }
    }

    public static class BatchProductionHandlers
    {
        public static IReadOnlyDictionary<string, IBatchActionHandler> Create(
            IRestorePointService? restorePoints = null,
            IEnumerable<IBatchActionHandler>? bootHandlers = null,
            IEnumerable<IBatchActionHandler>? cleanerHandlers = null,
            IEnumerable<IBatchActionHandler>? privacyHandlers = null,
            IEnumerable<IBatchActionHandler>? serviceHandlers = null)
        {
            var handler = new RestorePointBatchHandler(
                restorePoints ?? new SystemRestorePointService());
            var handlers = new Dictionary<string, IBatchActionHandler>(
                StringComparer.Ordinal)
            {
                [handler.ActionId] = handler
            };
            foreach (var bootHandler in bootHandlers
                ?? Tempo.Services.Optimization.Boot.BootBatchHandlers.Create())
            {
                handlers[bootHandler.ActionId] = bootHandler;
            }
            foreach (var cleanerHandler in cleanerHandlers
                ?? Tempo.Services.Optimization.Cleaner
                    .CleanerBatchHandlers.Create())
            {
                handlers[cleanerHandler.ActionId] = cleanerHandler;
            }
            foreach (var privacyHandler in privacyHandlers
                ?? Tempo.Services.Optimization.Privacy
                    .PrivacyBatchHandlers.Create())
            {
                handlers[privacyHandler.ActionId] = privacyHandler;
            }
            foreach (var serviceHandler in serviceHandlers
                ?? Tempo.Services.Optimization.Services
                    .ServiceBatchHandlers.Create())
            {
                handlers[serviceHandler.ActionId] = serviceHandler;
            }
            return handlers;
        }
    }
}
