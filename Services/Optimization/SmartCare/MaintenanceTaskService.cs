using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace Tempo.Services.Optimization.SmartCare
{
    public sealed record MaintenanceTaskState(
        bool Exists, string? ExecutablePath, bool IsStalePath,
        string? Error);

    /// <summary>Task Scheduler seam for deterministic tests.</summary>
    public interface IMaintenanceTaskAdapter
    {
        MaintenanceTaskState Read(string currentExePath);
        void Create(string exePath);
        void Delete();
    }

    /// <summary>
    /// Opt-in weekly maintenance: scan and reminder only. The task
    /// runs Tempo with --smart-care-scan in the interactive user
    /// context, no UAC, no apply, no silent deletion. Disabling
    /// removes the task cleanly; a moved portable executable is
    /// reported stale instead of running an old path silently.
    /// </summary>
    public sealed class MaintenanceTaskService
    {
        public const string TaskPath = @"\Tempo\SmartCareMaintenance";
        public const string ScanArgument = "--smart-care-scan";

        private readonly IMaintenanceTaskAdapter _adapter;
        private readonly string _exePath;

        public MaintenanceTaskService(
            IMaintenanceTaskAdapter? adapter = null,
            string? exePath = null)
        {
            _adapter = adapter ?? new WindowsMaintenanceTaskAdapter();
            _exePath = exePath ?? Environment.ProcessPath
                ?? throw new InvalidOperationException(
                    "Executable path unavailable.");
        }

        public MaintenanceTaskState State()
            => _adapter.Read(_exePath);

        public void Enable() => _adapter.Create(_exePath);

        public void Disable() => _adapter.Delete();

        internal static bool IsStale(string? taskExe, string currentExe)
            => taskExe == null
               || !string.Equals(Path.GetFullPath(taskExe),
                   Path.GetFullPath(currentExe),
                   StringComparison.OrdinalIgnoreCase);
    }

    public sealed class WindowsMaintenanceTaskAdapter
        : IMaintenanceTaskAdapter
    {
        private const int TaskCreateOrUpdate = 6;
        private const int TaskLogonInteractiveToken = 3;
        private const int TaskTriggerWeekly = 3;
        private const int TaskActionExec = 0;

        public MaintenanceTaskState Read(string currentExePath)
        {
            var com = new List<object>();
            try
            {
                dynamic service = Connect(com);
                dynamic? task = FindTask(service, com);
                if (task == null)
                    return new MaintenanceTaskState(false, null,
                        false, null);
                string? exe = null;
                try
                {
                    dynamic definition = Track(com, task.Definition);
                    dynamic actions = Track(com, definition.Actions);
                    if ((int)actions.Count >= 1)
                    {
                        dynamic action = Track(com, actions.Item(1));
                        exe = (string?)action.Path;
                    }
                }
                catch (Exception ex) when (ex is not
                    OutOfMemoryException)
                {
                    return new MaintenanceTaskState(true, null, true,
                        ex.Message);
                }
                return new MaintenanceTaskState(true, exe,
                    MaintenanceTaskService.IsStale(exe,
                        currentExePath), null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new MaintenanceTaskState(false, null, false,
                    ex.Message);
            }
            finally { ReleaseAll(com); }
        }

        public void Create(string exePath)
        {
            var com = new List<object>();
            try
            {
                dynamic service = Connect(com);
                dynamic root = Track(com, service.GetFolder("\\"));
                dynamic? folder = null;
                try
                {
                    folder = Track(com, root.GetFolder("Tempo"));
                }
                catch (Exception ex) when (ex is not
                    OutOfMemoryException)
                {
                    folder = Track(com, root.CreateFolder("Tempo"));
                }
                dynamic definition = Track(com,
                    service.NewTask(0));
                dynamic registration = Track(com,
                    definition.RegistrationInfo);
                registration.Description =
                    "Tempo Smart Care weekly scan and reminder. "
                    + "Scan only: never deletes or applies changes.";
                dynamic principal = Track(com, definition.Principal);
                principal.LogonType = TaskLogonInteractiveToken;
                principal.RunLevel = 0; // least privilege, no UAC
                dynamic settings = Track(com, definition.Settings);
                settings.Enabled = true;
                settings.AllowDemandStart = true;
                settings.StartWhenAvailable = true;
                settings.DisallowStartIfOnBatteries = true;
                settings.StopIfGoingOnBatteries = true;
                settings.ExecutionTimeLimit = "PT15M";
                settings.MultipleInstances = 2; // ignore new
                settings.WakeToRun = false;
                dynamic triggers = Track(com, definition.Triggers);
                dynamic trigger = Track(com,
                    triggers.Create(TaskTriggerWeekly));
                var nextSunday = DateTime.Today.AddDays(
                    ((7 - (int)DateTime.Today.DayOfWeek) % 7) + 7)
                    .AddHours(10);
                trigger.StartBoundary = nextSunday
                    .ToString("yyyy-MM-ddTHH:mm:ss");
                trigger.DaysOfWeek = 1; // Sunday
                trigger.WeeksInterval = 1;
                dynamic actions = Track(com, definition.Actions);
                dynamic action = Track(com,
                    actions.Create(TaskActionExec));
                action.Path = exePath;
                action.Arguments =
                    MaintenanceTaskService.ScanArgument;
                action.WorkingDirectory =
                    Path.GetDirectoryName(exePath) ?? string.Empty;
                folder!.RegisterTaskDefinition(
                    "SmartCareMaintenance", definition,
                    TaskCreateOrUpdate, null, null,
                    TaskLogonInteractiveToken, null);
            }
            finally { ReleaseAll(com); }
        }

        public void Delete()
        {
            var com = new List<object>();
            try
            {
                dynamic service = Connect(com);
                dynamic root = Track(com, service.GetFolder("\\"));
                dynamic folder;
                try
                {
                    folder = Track(com, root.GetFolder("Tempo"));
                }
                catch (Exception ex) when (ex is not
                    OutOfMemoryException)
                {
                    return; // already gone
                }
                try
                {
                    folder.DeleteTask("SmartCareMaintenance", 0);
                }
                catch (Exception ex) when (ex is not
                    OutOfMemoryException)
                {
                    // Already deleted: disabling is idempotent.
                }
            }
            finally { ReleaseAll(com); }
        }

        private static dynamic? FindTask(dynamic service,
            List<object> com)
        {
            dynamic root = Track(com, service.GetFolder("\\"));
            dynamic folder;
            try
            {
                folder = Track(com, root.GetFolder("Tempo"));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return null;
            }
            try
            {
                return Track(com,
                    folder.GetTask("SmartCareMaintenance"));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return null;
            }
        }

        private static dynamic Connect(List<object> com)
        {
            Type type = Type.GetTypeFromProgID("Schedule.Service")
                ?? throw new InvalidOperationException(
                    "Task Scheduler COM unavailable.");
            object service = Activator.CreateInstance(type)
                ?? throw new InvalidOperationException(
                    "Task Scheduler COM unavailable.");
            com.Add(service);
            dynamic dynamicService = service;
            dynamicService.Connect();
            return dynamicService;
        }

        private static dynamic Track(List<object> com, object value)
        {
            com.Add(value);
            return value;
        }

        private static void ReleaseAll(List<object> com)
        {
            for (int i = com.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (Marshal.IsComObject(com[i]))
                        Marshal.FinalReleaseComObject(com[i]);
                }
                catch (Exception ex) when (ex is not
                    OutOfMemoryException)
                {
                }
            }
        }
    }
}
