using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Win32;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;

namespace Tempo.Services.Optimization.Boot
{
    /// <summary>Target identity encoding shared by ledger entries,
    /// batch steps and restorers. Components are URI-escaped so a
    /// registry value name containing '|' cannot forge another target.</summary>
    public static class BootTargetId
    {
        public static string ForEntry(BootEntry entry)
        {
            string scope = entry.Scope == BootScope.System ? "system" : "user";
            return entry.Source switch
            {
                BootSourceKind.RegistryRun =>
                    "boot|run|" + scope + "|" + entry.View + "|"
                    + Uri.EscapeDataString(entry.Key),
                BootSourceKind.StartupFolder =>
                    "boot|folder|" + scope + "|"
                    + Uri.EscapeDataString(entry.Key),
                BootSourceKind.ScheduledTask =>
                    "boot|task|" + scope + "|"
                    + Uri.EscapeDataString(entry.Key),
                _ => "boot|readonly|" + scope + "|"
                    + Uri.EscapeDataString(entry.Key)
            };
        }

        public static bool TryParse(string targetId,
            out string kind, out string scope, out string view, out string key)
        {
            kind = scope = view = key = string.Empty;
            string[] parts = targetId.Split('|');
            if (parts.Length < 4 || parts[0] != "boot")
                return false;
            kind = parts[1];
            scope = parts[2];
            if (kind == "run")
            {
                if (parts.Length != 5)
                    return false;
                view = parts[3];
                key = Uri.UnescapeDataString(parts[4]);
                return view is "64" or "32" && key.Length > 0;
            }
            if (parts.Length != 4)
                return false;
            key = Uri.UnescapeDataString(parts[3]);
            return key.Length > 0;
        }
    }

    internal static class BootBatchParameters
    {
        internal static bool ExactKeys(BatchStep step, string[] keys,
            out string error)
        {
            error = string.Empty;
            if (step.Parameters.Count != keys.Length
                || keys.Any(k => !step.Parameters.ContainsKey(k)))
            {
                error = "Parameters do not match the action schema.";
                return false;
            }
            return true;
        }

        internal static bool TryApprovedBytes(BatchStep step,
            out byte[]? bytes, out string error)
        {
            bytes = null;
            error = string.Empty;
            var element = step.Parameters["approvedBytes"];
            if (element.ValueKind == JsonValueKind.Null)
                return true;
            if (element.ValueKind != JsonValueKind.String)
            {
                error = "approvedBytes must be base64 or null.";
                return false;
            }
            try
            {
                bytes = Convert.FromBase64String(element.GetString()!);
            }
            catch (FormatException)
            {
                error = "approvedBytes is not valid base64.";
                return false;
            }
            if (bytes.Length != 12 || (bytes[0] != 0x02 && bytes[0] != 0x03))
            {
                error = "approvedBytes must be 12 bytes starting 0x02/0x03.";
                bytes = null;
                return false;
            }
            return true;
        }

        internal static StateValue ApprovedState(byte[]? bytes)
            => bytes == null
                ? new StateValue.Missing()
                : new StateValue.Binary(Convert.ToBase64String(bytes));

        internal static bool ValidName(string? name, int max)
            => !string.IsNullOrWhiteSpace(name) && name.Length <= max
               && !name.Any(char.IsControl);
    }

    /// <summary>boot.run-approved.set — HKLM Run StartupApproved only.
    /// The Run value must already exist; 0x06 is never overwritten;
    /// the registry path is derived from the view enum, never input.</summary>
    internal sealed class BootRunApprovedBatchHandler : IBatchActionHandler
    {
        private readonly IBootRegistryStore _registry;
        internal BootRunApprovedBatchHandler(IBootRegistryStore registry)
            => _registry = registry;
        public string ActionId => BatchActionAllowlist.BootRunApprovedActionId;

        private bool TryRead(BatchStep step, out RegistryView view,
            out string valueName, out byte[]? approved, out string error)
        {
            view = RegistryView.Registry64;
            valueName = string.Empty;
            approved = null;
            if (!BootBatchParameters.ExactKeys(step,
                    new[] { "view", "valueName", "approvedBytes" }, out error))
                return false;
            var viewElement = step.Parameters["view"];
            var nameElement = step.Parameters["valueName"];
            if (viewElement.ValueKind != JsonValueKind.String
                || nameElement.ValueKind != JsonValueKind.String)
            {
                error = "view and valueName must be strings.";
                return false;
            }
            string viewText = viewElement.GetString()!;
            if (viewText == "registry64") view = RegistryView.Registry64;
            else if (viewText == "registry32") view = RegistryView.Registry32;
            else { error = "view must be registry64 or registry32."; return false; }
            valueName = nameElement.GetString()!;
            if (!BootBatchParameters.ValidName(valueName, 255))
            {
                error = "Invalid valueName.";
                return false;
            }
            if (!BootTargetId.TryParse(step.TargetId, out string kind,
                    out string scope, out string targetView, out string key)
                || kind != "run" || scope != "system"
                || targetView != (view == RegistryView.Registry32 ? "32" : "64")
                || key != valueName)
            {
                error = "Target does not match parameters.";
                return false;
            }
            return BootBatchParameters.TryApprovedBytes(step,
                out approved, out error);
        }

        public bool ValidateParameters(BatchStep step, out string error)
        {
            if (!TryRead(step, out var view, out string name, out _, out error))
                return false;
            string? command = _registry.GetRunCommand(
                RegistryHive.LocalMachine, view, name);
            if (command == null)
            {
                error = "Run value does not exist.";
                return false;
            }
            if (HardcodedRedList.IsRedListed(name)
                || HardcodedRedList.IsRedListed(command))
            {
                error = "Run entry is red-listed.";
                return false;
            }
            byte[]? current = _registry.ReadApproved(
                RegistryHive.LocalMachine,
                view == RegistryView.Registry32
                    ? BootApprovedKind.Run32 : BootApprovedKind.Run, name);
            if (BootEntryFactory.ApprovedSystemManaged(current))
            {
                error = "Entry is system-managed (0x06).";
                return false;
            }
            if (step.ExpectedBefore is not (StateValue.Missing
                    or StateValue.Binary))
            {
                error = "expectedBefore must be Missing or Binary.";
                return false;
            }
            error = string.Empty;
            return true;
        }

        public StateValue CaptureBefore(BatchStep step)
        {
            TryRead(step, out var view, out string name, out _, out _);
            return BootBatchParameters.ApprovedState(_registry.ReadApproved(
                RegistryHive.LocalMachine,
                view == RegistryView.Registry32
                    ? BootApprovedKind.Run32 : BootApprovedKind.Run, name));
        }

        public StateValue Apply(BatchStep step)
        {
            if (!TryRead(step, out var view, out string name,
                    out byte[]? approved, out string error))
                throw new BatchStepException("invalid-parameters", error);
            _registry.WriteApproved(RegistryHive.LocalMachine,
                view == RegistryView.Registry32
                    ? BootApprovedKind.Run32 : BootApprovedKind.Run,
                name, approved);
            return BootBatchParameters.ApprovedState(approved);
        }
    }

    /// <summary>boot.startup-folder-approved.set — CommonStartup
    /// StartupApproved only; the file is never moved or deleted.</summary>
    internal sealed class BootStartupFolderBatchHandler : IBatchActionHandler
    {
        private readonly IBootRegistryStore _registry;
        private readonly IBootFolderStore _folders;

        internal BootStartupFolderBatchHandler(IBootRegistryStore registry,
            IBootFolderStore folders)
        {
            _registry = registry;
            _folders = folders;
        }

        public string ActionId =>
            BatchActionAllowlist.BootStartupFolderActionId;

        private bool TryRead(BatchStep step, out string fileName,
            out byte[]? approved, out string error)
        {
            fileName = string.Empty;
            approved = null;
            if (!BootBatchParameters.ExactKeys(step,
                    new[] { "fileName", "approvedBytes" }, out error))
                return false;
            var nameElement = step.Parameters["fileName"];
            if (nameElement.ValueKind != JsonValueKind.String)
            {
                error = "fileName must be a string.";
                return false;
            }
            fileName = nameElement.GetString()!;
            if (!BootBatchParameters.ValidName(fileName, 255)
                || fileName.Contains('\\') || fileName.Contains('/')
                || fileName.Contains("..", StringComparison.Ordinal)
                || fileName.Contains(':'))
            {
                error = "fileName must be a plain file name.";
                return false;
            }
            if (!BootTargetId.TryParse(step.TargetId, out string kind,
                    out string scope, out _, out string key)
                || kind != "folder" || scope != "system" || key != fileName)
            {
                error = "Target does not match parameters.";
                return false;
            }
            return BootBatchParameters.TryApprovedBytes(step,
                out approved, out error);
        }

        public bool ValidateParameters(BatchStep step, out string error)
        {
            if (!TryRead(step, out string fileName, out _, out error))
                return false;
            if (!_folders.StartupFileExists(common: true, fileName))
            {
                error = "Common Startup file does not exist.";
                return false;
            }
            byte[]? current = _registry.ReadApproved(
                RegistryHive.LocalMachine, BootApprovedKind.StartupFolder,
                fileName);
            if (BootEntryFactory.ApprovedSystemManaged(current))
            {
                error = "Entry is system-managed (0x06).";
                return false;
            }
            if (step.ExpectedBefore is not (StateValue.Missing
                    or StateValue.Binary))
            {
                error = "expectedBefore must be Missing or Binary.";
                return false;
            }
            error = string.Empty;
            return true;
        }

        public StateValue CaptureBefore(BatchStep step)
        {
            TryRead(step, out string fileName, out _, out _);
            return BootBatchParameters.ApprovedState(_registry.ReadApproved(
                RegistryHive.LocalMachine, BootApprovedKind.StartupFolder,
                fileName));
        }

        public StateValue Apply(BatchStep step)
        {
            if (!TryRead(step, out string fileName, out byte[]? approved,
                    out string error))
                throw new BatchStepException("invalid-parameters", error);
            _registry.WriteApproved(RegistryHive.LocalMachine,
                BootApprovedKind.StartupFolder, fileName, approved);
            return BootBatchParameters.ApprovedState(approved);
        }
    }

    /// <summary>boot.scheduled-task.set-enabled — Enabled flag only.
    /// Microsoft tasks and red-listed actions are refused; the task
    /// must exist and carry a Boot/Logon trigger.</summary>
    internal sealed class BootScheduledTaskBatchHandler : IBatchActionHandler
    {
        private readonly IScheduledTaskBootProvider _tasks;
        internal BootScheduledTaskBatchHandler(
            IScheduledTaskBootProvider tasks) => _tasks = tasks;
        public string ActionId =>
            BatchActionAllowlist.BootScheduledTaskActionId;

        private bool TryRead(BatchStep step, out string taskPath,
            out bool enabled, out string error)
        {
            taskPath = string.Empty;
            enabled = false;
            if (!BootBatchParameters.ExactKeys(step,
                    new[] { "taskPath", "enabled" }, out error))
                return false;
            var pathElement = step.Parameters["taskPath"];
            var enabledElement = step.Parameters["enabled"];
            if (pathElement.ValueKind != JsonValueKind.String
                || (enabledElement.ValueKind != JsonValueKind.True
                    && enabledElement.ValueKind != JsonValueKind.False))
            {
                error = "taskPath must be a string and enabled a boolean.";
                return false;
            }
            taskPath = pathElement.GetString()!;
            enabled = enabledElement.GetBoolean();
            if (!taskPath.StartsWith("\\", StringComparison.Ordinal)
                || taskPath.Length > 512
                || taskPath.Contains("..", StringComparison.Ordinal)
                || taskPath.Any(char.IsControl))
            {
                error = "Invalid taskPath.";
                return false;
            }
            if (!BootTargetId.TryParse(step.TargetId, out string kind,
                    out string scope, out _, out string key)
                || kind != "task" || scope != "system" || key != taskPath)
            {
                error = "Target does not match parameters.";
                return false;
            }
            error = string.Empty;
            return true;
        }

        public bool ValidateParameters(BatchStep step, out string error)
        {
            if (!TryRead(step, out string taskPath, out _, out error))
                return false;
            if (BootClassifier.IsMicrosoftTaskPath(taskPath))
            {
                error = "Microsoft scheduled tasks are protected.";
                return false;
            }
            var task = _tasks.TryGetTask(taskPath);
            if (task == null || !task.HasBootOrLogonTrigger)
            {
                error = "Task does not exist or has no Boot/Logon trigger.";
                return false;
            }
            if (HardcodedRedList.IsRedListed(taskPath)
                || HardcodedRedList.IsRedListed(task.Command))
            {
                error = "Task is red-listed.";
                return false;
            }
            if (step.ExpectedBefore is not StateValue.DWord)
            {
                error = "expectedBefore must be DWord.";
                return false;
            }
            error = string.Empty;
            return true;
        }

        public StateValue CaptureBefore(BatchStep step)
        {
            TryRead(step, out string taskPath, out _, out _);
            var task = _tasks.TryGetTask(taskPath)
                ?? throw new BatchStepException("task-missing",
                    "Task no longer exists.");
            return new StateValue.DWord(task.Enabled ? 1u : 0u);
        }

        public StateValue Apply(BatchStep step)
        {
            if (!TryRead(step, out string taskPath, out bool enabled,
                    out string error))
                throw new BatchStepException("invalid-parameters", error);
            _tasks.SetEnabled(taskPath, enabled);
            return new StateValue.DWord(enabled ? 1u : 0u);
        }
    }

    public static class BootBatchHandlers
    {
        public static IReadOnlyList<IBatchActionHandler> Create(
            IBootRegistryStore? registry = null,
            IBootFolderStore? folders = null,
            IScheduledTaskBootProvider? tasks = null)
        {
            registry ??= new WindowsBootRegistryStore();
            folders ??= new WindowsBootFolderStore();
            tasks ??= new ComScheduledTaskBootProvider();
            return new IBatchActionHandler[]
            {
                new BootRunApprovedBatchHandler(registry),
                new BootStartupFolderBatchHandler(registry, folders),
                new BootScheduledTaskBatchHandler(tasks)
            };
        }
    }
}
