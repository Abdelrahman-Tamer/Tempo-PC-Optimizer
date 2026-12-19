using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Tempo.Services.Optimization.Boot
{
    public interface IBootSource
    {
        string Name { get; }
        Task<IReadOnlyList<BootEntry>> ReadAsync(CancellationToken ct);
    }

    public interface IPublisherVerifier
    {
        PublisherInfo Verify(string targetPath);
    }

    public enum BootApprovedKind { Run, Run32, StartupFolder }

    /// <summary>Registry seam: production reads/writes the real hive,
    /// tests inject a fake. Approved values always live under the
    /// 64-bit view (Run / Run32 / StartupFolder subkeys).</summary>
    public interface IBootRegistryStore
    {
        IReadOnlyList<(string Name, string Command)> ReadRunValues(
            RegistryHive hive, RegistryView view, bool runOnce);
        string? GetRunCommand(RegistryHive hive, RegistryView view, string name);
        byte[]? ReadApproved(RegistryHive hive, BootApprovedKind kind, string name);
        void WriteApproved(RegistryHive hive, BootApprovedKind kind,
            string name, byte[]? bytes);
        IReadOnlyList<(string Name, string ImagePath, string DisplayName)>
            ReadAutoStartServices();
        IReadOnlyList<(string Name, string Clsid, string? DllPath, BootScope Scope)>
            ReadShellExtensions();
    }

    public sealed record ScheduledTaskInfo(
        string Path,
        string Name,
        bool Enabled,
        string? Principal,
        string Command,
        string? Arguments,
        bool HasBootOrLogonTrigger);

    /// <summary>Task Scheduler seam (Gemini condition): all
    /// classification/red-list/rollback rules test against fakes,
    /// never against the CI runner's real Task Scheduler.</summary>
    public interface IScheduledTaskBootProvider
    {
        IReadOnlyList<ScheduledTaskInfo> ReadTasks();
        ScheduledTaskInfo? TryGetTask(string taskPath);
        void SetEnabled(string taskPath, bool enabled);
    }

    public interface IBootFolderStore
    {
        IReadOnlyList<(string FileName, string FullPath, string? TargetPath,
            string? Arguments)> ListStartupFiles(bool common);
        bool StartupFileExists(bool common, string fileName);
    }

    internal static class BootEntryFactory
    {
        internal static BootEntry FromCommand(
            string name, BootSourceKind source, BootScope scope,
            string view, string key, string command, bool isEnabled,
            bool isSystemManaged = false, byte[]? approvedBytes = null,
            bool isSystemPrincipal = false,
            bool isOtherUserPrincipal = false)
        {
            var parsed = BootCommandParser.Parse(command);
            bool orphan = parsed.IsParseable
                && BootCommandParser.IsOrphanTarget(parsed.TargetPath);
            return new BootEntry(name, source, scope, view, key, command,
                parsed.TargetPath, parsed.Arguments, isEnabled,
                isSystemManaged, parsed.IsGenericHost, orphan,
                isSystemPrincipal, approvedBytes, isOtherUserPrincipal)
            {
                Publisher = !parsed.IsParseable
                    ? new PublisherInfo(BootSignatureStatus.Unparseable)
                    : orphan
                        ? new PublisherInfo(BootSignatureStatus.TargetMissing)
                        : PublisherInfo.NotChecked
            };
        }

        internal static bool ApprovedEnabled(byte[]? bytes)
            => bytes == null || bytes.Length == 0 || bytes[0] % 2 == 0;

        internal static bool ApprovedSystemManaged(byte[]? bytes)
            => bytes != null && bytes.Length > 0 && bytes[0] == 0x06;

        internal static byte[] BuildApprovedBytes(byte[]? original, bool enable)
        {
            var bytes = new byte[12];
            if (original != null)
                Array.Copy(original, bytes,
                    Math.Min(original.Length, bytes.Length));
            bytes[0] = enable ? (byte)0x02 : (byte)0x03;
            return bytes;
        }
    }

    public sealed class RegistryBootSource : IBootSource
    {
        private readonly IBootRegistryStore _store;
        public RegistryBootSource(IBootRegistryStore store) => _store = store;
        public string Name => "Registry";

        public Task<IReadOnlyList<BootEntry>> ReadAsync(CancellationToken ct)
            => Task.Run<IReadOnlyList<BootEntry>>(() =>
            {
                var entries = new List<BootEntry>();
                foreach (var (hive, view, scope) in new[]
                {
                    (RegistryHive.CurrentUser, RegistryView.Registry64, BootScope.User),
                    (RegistryHive.CurrentUser, RegistryView.Registry32, BootScope.User),
                    (RegistryHive.LocalMachine, RegistryView.Registry64, BootScope.System),
                    (RegistryHive.LocalMachine, RegistryView.Registry32, BootScope.System)
                })
                {
                    ct.ThrowIfCancellationRequested();
                    string viewName = view == RegistryView.Registry32 ? "32" : "64";
                    var approvedKind = view == RegistryView.Registry32
                        ? BootApprovedKind.Run32 : BootApprovedKind.Run;
                    foreach (var (name, command) in
                             _store.ReadRunValues(hive, view, runOnce: false))
                    {
                        byte[]? approved = _store.ReadApproved(
                            hive, approvedKind, name);
                        entries.Add(BootEntryFactory.FromCommand(
                            name, BootSourceKind.RegistryRun, scope, viewName,
                            name, command,
                            BootEntryFactory.ApprovedEnabled(approved),
                            BootEntryFactory.ApprovedSystemManaged(approved),
                            approved));
                    }
                    foreach (var (name, command) in
                             _store.ReadRunValues(hive, view, runOnce: true))
                    {
                        entries.Add(BootEntryFactory.FromCommand(
                            name, BootSourceKind.RegistryRunOnce, scope,
                            viewName, name, command, isEnabled: true));
                    }
                }
                return entries;
            }, ct);
    }

    public sealed class StartupFolderBootSource : IBootSource
    {
        private readonly IBootFolderStore _folders;
        private readonly IBootRegistryStore _registry;

        public StartupFolderBootSource(IBootFolderStore folders,
            IBootRegistryStore registry)
        {
            _folders = folders;
            _registry = registry;
        }

        public string Name => "StartupFolder";

        public Task<IReadOnlyList<BootEntry>> ReadAsync(CancellationToken ct)
            => Task.Run<IReadOnlyList<BootEntry>>(() =>
            {
                var entries = new List<BootEntry>();
                foreach (bool common in new[] { false, true })
                {
                    ct.ThrowIfCancellationRequested();
                    var hive = common
                        ? RegistryHive.LocalMachine
                        : RegistryHive.CurrentUser;
                    foreach (var file in _folders.ListStartupFiles(common))
                    {
                        byte[]? approved = _registry.ReadApproved(
                            hive, BootApprovedKind.StartupFolder, file.FileName);
                        string command = file.TargetPath == null
                            ? file.FullPath
                            : "\"" + file.TargetPath + "\""
                              + (string.IsNullOrWhiteSpace(file.Arguments)
                                  ? string.Empty : " " + file.Arguments);
                        var entry = BootEntryFactory.FromCommand(
                            Path.GetFileNameWithoutExtension(file.FileName),
                            BootSourceKind.StartupFolder,
                            common ? BootScope.System : BootScope.User,
                            common ? "common" : "user",
                            file.FileName, command,
                            BootEntryFactory.ApprovedEnabled(approved),
                            BootEntryFactory.ApprovedSystemManaged(approved),
                            approved);
                        if (file.TargetPath == null
                            && file.FileName.EndsWith(".lnk",
                                StringComparison.OrdinalIgnoreCase))
                        {
                            entry = entry with
                            {
                                TargetPath = null,
                                IsOrphan = false,
                                Publisher = new PublisherInfo(
                                    BootSignatureStatus.Unparseable)
                            };
                        }
                        entries.Add(entry);
                    }
                }
                return entries;
            }, ct);
    }

    public sealed class ScheduledTaskBootSource : IBootSource
    {
        private readonly IScheduledTaskBootProvider _tasks;
        private readonly string _currentUser;
        private readonly string? _currentUserSid;

        public ScheduledTaskBootSource(IScheduledTaskBootProvider tasks,
            string? currentUser = null, string? currentUserSid = null)
        {
            _tasks = tasks;
            _currentUser = currentUser ?? Environment.UserName;
            _currentUserSid = currentUserSid ?? CurrentUserSid();
        }

        private static string? CurrentUserSid()
        {
            try
            {
                return System.Security.Principal.WindowsIdentity
                    .GetCurrent().User?.Value;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return null;
            }
        }

        /// <summary>Exact principal match only: bare user name,
        /// DOMAIN\user, or the current user's SID. A suffix match
        /// (wali for ali) is another user's task, never ours.</summary>
        internal bool IsOwnPrincipal(string? principal)
            => principal != null && _currentUser.Length > 0
                && (string.Equals(principal, _currentUser,
                        StringComparison.OrdinalIgnoreCase)
                    || principal.EndsWith("\\" + _currentUser,
                        StringComparison.OrdinalIgnoreCase)
                    || (_currentUserSid != null
                        && string.Equals(principal, _currentUserSid,
                            StringComparison.OrdinalIgnoreCase)));

        public string Name => "ScheduledTasks";

        public Task<IReadOnlyList<BootEntry>> ReadAsync(CancellationToken ct)
            => Task.Run<IReadOnlyList<BootEntry>>(() =>
            {
                var entries = new List<BootEntry>();
                foreach (var task in _tasks.ReadTasks())
                {
                    ct.ThrowIfCancellationRequested();
                    if (!task.HasBootOrLogonTrigger)
                        continue;
                    bool systemPrincipal = IsSystemPrincipal(task.Principal);
                    bool ownTask = !systemPrincipal
                        && IsOwnPrincipal(task.Principal);
                    bool otherUserTask = !systemPrincipal
                        && !ownTask
                        && !string.IsNullOrWhiteSpace(task.Principal);
                    string command = "\"" + task.Command + "\""
                        + (string.IsNullOrWhiteSpace(task.Arguments)
                            ? string.Empty : " " + task.Arguments);
                    entries.Add(BootEntryFactory.FromCommand(
                        task.Name, BootSourceKind.ScheduledTask,
                        ownTask ? BootScope.User : BootScope.System,
                        ownTask ? "user" : "system",
                        task.Path, command, task.Enabled,
                        isSystemPrincipal: systemPrincipal,
                        isOtherUserPrincipal: otherUserTask));
                }
                return entries;
            }, ct);

        internal static bool IsSystemPrincipal(string? principal)
            => principal != null && (principal.Contains("SYSTEM",
                    StringComparison.OrdinalIgnoreCase)
                || principal.Contains("LOCAL SERVICE",
                    StringComparison.OrdinalIgnoreCase)
                || principal.Contains("NETWORK SERVICE",
                    StringComparison.OrdinalIgnoreCase)
                || principal.StartsWith("S-1-5-18",
                    StringComparison.OrdinalIgnoreCase));
    }

    public sealed class AutoStartServiceBootSource : IBootSource
    {
        private readonly IBootRegistryStore _registry;
        public AutoStartServiceBootSource(IBootRegistryStore registry)
            => _registry = registry;
        public string Name => "Services";

        public Task<IReadOnlyList<BootEntry>> ReadAsync(CancellationToken ct)
            => Task.Run<IReadOnlyList<BootEntry>>(() =>
                _registry.ReadAutoStartServices()
                    .Select(s => BootEntryFactory.FromCommand(
                        string.IsNullOrWhiteSpace(s.DisplayName)
                            ? s.Name : s.DisplayName,
                        BootSourceKind.AutoStartService, BootScope.System,
                        "service", s.Name, s.ImagePath, isEnabled: true))
                    .ToList(), ct);
    }

    public sealed class ShellExtensionBootSource : IBootSource
    {
        private readonly IBootRegistryStore _registry;
        public ShellExtensionBootSource(IBootRegistryStore registry)
            => _registry = registry;
        public string Name => "ShellExtensions";

        public Task<IReadOnlyList<BootEntry>> ReadAsync(CancellationToken ct)
            => Task.Run<IReadOnlyList<BootEntry>>(() =>
                _registry.ReadShellExtensions()
                    .Select(s => BootEntryFactory.FromCommand(
                        s.Name, BootSourceKind.ShellExtension, s.Scope,
                        "shellex", s.Clsid,
                        s.DllPath ?? s.Clsid, isEnabled: true))
                    .ToList(), ct);
    }

    /// <summary>Production registry store. All paths are derived from
    /// enums; no caller-supplied registry path exists anywhere.</summary>
    public sealed class WindowsBootRegistryStore : IBootRegistryStore
    {
        private const string RunPath =
            @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunOncePath =
            @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
        private const string ApprovedBase =
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

        private static string ApprovedPath(BootApprovedKind kind) => kind switch
        {
            BootApprovedKind.Run => ApprovedBase + "Run",
            BootApprovedKind.Run32 => ApprovedBase + "Run32",
            _ => ApprovedBase + "StartupFolder"
        };

        public IReadOnlyList<(string Name, string Command)> ReadRunValues(
            RegistryHive hive, RegistryView view, bool runOnce)
        {
            var result = new List<(string, string)>();
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(runOnce ? RunOncePath : RunPath);
            if (key == null)
                return result;
            foreach (string name in key.GetValueNames())
            {
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                string command = key.GetValue(name)?.ToString() ?? string.Empty;
                result.Add((name, command));
            }
            return result;
        }

        public string? GetRunCommand(RegistryHive hive, RegistryView view,
            string name)
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(RunPath);
            return key?.GetValue(name)?.ToString();
        }

        public byte[]? ReadApproved(RegistryHive hive, BootApprovedKind kind,
            string name)
        {
            using var baseKey = RegistryKey.OpenBaseKey(
                hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(ApprovedPath(kind));
            return key?.GetValue(name) is byte[] bytes && bytes.Length > 0
                ? bytes : null;
        }

        public void WriteApproved(RegistryHive hive, BootApprovedKind kind,
            string name, byte[]? bytes)
        {
            using var baseKey = RegistryKey.OpenBaseKey(
                hive, RegistryView.Registry64);
            using var key = baseKey.CreateSubKey(ApprovedPath(kind), true)
                ?? throw new InvalidOperationException(
                    "StartupApproved key unavailable.");
            if (bytes == null)
                key.DeleteValue(name, throwOnMissingValue: false);
            else
                key.SetValue(name, bytes, RegistryValueKind.Binary);
        }

        public IReadOnlyList<(string Name, string ImagePath, string DisplayName)>
            ReadAutoStartServices()
        {
            var result = new List<(string, string, string)>();
            using var baseKey = RegistryKey.OpenBaseKey(
                RegistryHive.LocalMachine, RegistryView.Registry64);
            using var services = baseKey.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services");
            if (services == null)
                return result;
            foreach (string name in services.GetSubKeyNames())
            {
                if (result.Count >= 300)
                    break;
                using var svc = services.OpenSubKey(name);
                if (svc?.GetValue("Start") is not int start || start != 2)
                    continue;
                string image = svc.GetValue("ImagePath")?.ToString()
                    ?? string.Empty;
                string display = svc.GetValue("DisplayName")?.ToString()
                    ?? name;
                if (display.StartsWith("@", StringComparison.Ordinal))
                    display = name;
                result.Add((name, image, display));
            }
            return result;
        }

        public IReadOnlyList<(string Name, string Clsid, string? DllPath,
            BootScope Scope)> ReadShellExtensions()
        {
            var result = new List<(string, string, string?, BootScope)>();
            string[] handlerRoots =
            {
                @"Software\Classes\*\shellex\ContextMenuHandlers",
                @"Software\Classes\Directory\shellex\ContextMenuHandlers",
                @"Software\Classes\Folder\shellex\ContextMenuHandlers",
                @"Software\Classes\Drive\shellex\ContextMenuHandlers",
                @"Software\Classes\Directory\Background\shellex\ContextMenuHandlers",
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers"
            };
            foreach (var (hive, scope) in new[]
            {
                (RegistryHive.CurrentUser, BootScope.User),
                (RegistryHive.LocalMachine, BootScope.System)
            })
            {
                using var baseKey = RegistryKey.OpenBaseKey(
                    hive, RegistryView.Registry64);
                foreach (string root in handlerRoots)
                {
                    using var key = baseKey.OpenSubKey(root);
                    if (key == null)
                        continue;
                    foreach (string handler in key.GetSubKeyNames())
                    {
                        if (result.Count >= 200)
                            return result;
                        using var handlerKey = key.OpenSubKey(handler);
                        string? clsid = handlerKey?.GetValue(null)?.ToString();
                        if (string.IsNullOrWhiteSpace(clsid))
                            clsid = handler;
                        string? dll = null;
                        using var clsidKey = baseKey.OpenSubKey(
                            @"Software\Classes\CLSID\" + clsid
                            + @"\InprocServer32");
                        dll = clsidKey?.GetValue(null)?.ToString();
                        if (dll != null)
                            dll = Environment.ExpandEnvironmentVariables(dll);
                        result.Add((handler, clsid!, dll, scope));
                    }
                }
            }
            return result;
        }
    }

    public sealed class WindowsBootFolderStore : IBootFolderStore
    {
        private static string FolderPath(bool common)
            => Environment.GetFolderPath(common
                ? Environment.SpecialFolder.CommonStartup
                : Environment.SpecialFolder.Startup);

        public bool StartupFileExists(bool common, string fileName)
            => File.Exists(Path.Combine(FolderPath(common), fileName));

        public IReadOnlyList<(string FileName, string FullPath,
            string? TargetPath, string? Arguments)> ListStartupFiles(bool common)
        {
            var result = new List<(string, string, string?, string?)>();
            string folder = FolderPath(common);
            if (!Directory.Exists(folder))
                return result;
            foreach (string path in Directory.EnumerateFiles(folder))
            {
                string fileName = Path.GetFileName(path);
                if (fileName.Equals("desktop.ini",
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                string? target = path;
                string? arguments = null;
                if (fileName.EndsWith(".lnk",
                        StringComparison.OrdinalIgnoreCase))
                {
                    (target, arguments) = ResolveShortcut(path);
                }
                result.Add((fileName, path, target, arguments));
            }
            return result;
        }

        private static (string? Target, string? Arguments)
            ResolveShortcut(string lnkPath)
        {
            object? shell = null;
            object? shortcut = null;
            try
            {
                Type? type = Type.GetTypeFromProgID("WScript.Shell");
                if (type == null)
                    return (null, null);
                shell = Activator.CreateInstance(type);
                dynamic dynamicShell = shell!;
                shortcut = dynamicShell.CreateShortcut(lnkPath);
                dynamic dynamicShortcut = shortcut!;
                string? target = dynamicShortcut.TargetPath as string;
                string? arguments = dynamicShortcut.Arguments as string;
                return (string.IsNullOrWhiteSpace(target) ? null : target,
                    arguments);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Unresolvable shortcut = Unparseable, never Orphan.
                return (null, null);
            }
            finally
            {
                if (shortcut != null && Marshal.IsComObject(shortcut))
                    Marshal.FinalReleaseComObject(shortcut);
                if (shell != null && Marshal.IsComObject(shell))
                    Marshal.FinalReleaseComObject(shell);
            }
        }
    }

    /// <summary>Task Scheduler COM provider. Every COM object is
    /// tracked and FinalReleaseComObject'd; the reader sits behind
    /// IScheduledTaskBootProvider so rules test without COM.</summary>
    public sealed class ComScheduledTaskBootProvider
        : IScheduledTaskBootProvider
    {
        public IReadOnlyList<ScheduledTaskInfo> ReadTasks()
        {
            var result = new List<ScheduledTaskInfo>();
            var comObjects = new List<object>();
            try
            {
                dynamic service = Connect(comObjects);
                dynamic root = Track(comObjects, service.GetFolder("\\"));
                ReadFolder(root, result, comObjects, depth: 0);
                return result;
            }
            finally
            {
                ReleaseAll(comObjects);
            }
        }

        public ScheduledTaskInfo? TryGetTask(string taskPath)
        {
            var comObjects = new List<object>();
            try
            {
                dynamic service = Connect(comObjects);
                dynamic task = Track(comObjects, service.GetTask(taskPath));
                return ToInfo(task, comObjects);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return null;
            }
            finally
            {
                ReleaseAll(comObjects);
            }
        }

        public void SetEnabled(string taskPath, bool enabled)
        {
            var comObjects = new List<object>();
            try
            {
                dynamic service = Connect(comObjects);
                dynamic task = Track(comObjects, service.GetTask(taskPath));
                task.Enabled = enabled;
            }
            finally
            {
                ReleaseAll(comObjects);
            }
        }

        private static dynamic Connect(List<object> comObjects)
        {
            Type type = Type.GetTypeFromProgID("Schedule.Service")
                ?? throw new InvalidOperationException(
                    "Task Scheduler COM unavailable.");
            object service = Activator.CreateInstance(type)
                ?? throw new InvalidOperationException(
                    "Task Scheduler COM unavailable.");
            comObjects.Add(service);
            dynamic dynamicService = service;
            dynamicService.Connect();
            return dynamicService;
        }

        private static object Track(List<object> comObjects, object value)
        {
            if (value != null && Marshal.IsComObject(value))
                comObjects.Add(value);
            return value!;
        }

        private static void ReleaseAll(List<object> comObjects)
        {
            for (int i = comObjects.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (Marshal.IsComObject(comObjects[i]))
                        Marshal.FinalReleaseComObject(comObjects[i]);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                }
            }
        }

        private static void ReadFolder(dynamic folder,
            List<ScheduledTaskInfo> result, List<object> comObjects, int depth)
        {
            if (depth > 6 || result.Count >= 500)
                return;
            dynamic tasks = Track(comObjects, folder.GetTasks(1));
            int count = (int)tasks.Count;
            for (int i = 1; i <= count; i++)
            {
                dynamic task = Track(comObjects, tasks.Item(i));
                var info = ToInfo(task, comObjects);
                if (info != null)
                    result.Add(info);
            }
            dynamic folders = Track(comObjects, folder.GetFolders(0));
            int folderCount = (int)folders.Count;
            for (int i = 1; i <= folderCount; i++)
            {
                dynamic sub = Track(comObjects, folders.Item(i));
                ReadFolder(sub, result, comObjects, depth + 1);
            }
        }

        private static ScheduledTaskInfo? ToInfo(dynamic task,
            List<object> comObjects)
        {
            try
            {
                dynamic definition = Track(comObjects, task.Definition);
                dynamic triggers = Track(comObjects, definition.Triggers);
                bool bootOrLogon = false;
                int triggerCount = (int)triggers.Count;
                for (int i = 1; i <= triggerCount; i++)
                {
                    dynamic trigger = Track(comObjects, triggers.Item(i));
                    int type = (int)trigger.Type;
                    // TASK_TRIGGER_BOOT = 8, TASK_TRIGGER_LOGON = 9.
                    if (type == 8 || type == 9)
                        bootOrLogon = true;
                }
                string command = string.Empty;
                string? arguments = null;
                dynamic actions = Track(comObjects, definition.Actions);
                int actionCount = (int)actions.Count;
                for (int i = 1; i <= actionCount; i++)
                {
                    dynamic action = Track(comObjects, actions.Item(i));
                    if ((int)action.Type == 0)
                    {
                        command = (string)action.Path;
                        arguments = action.Arguments as string;
                        break;
                    }
                }
                dynamic principal = Track(comObjects, definition.Principal);
                string? principalId = principal.UserId as string;
                return new ScheduledTaskInfo(
                    (string)task.Path, (string)task.Name,
                    (bool)task.Enabled, principalId,
                    Environment.ExpandEnvironmentVariables(command ?? string.Empty),
                    arguments, bootOrLogon);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Authenticode publisher verification with cache-only URL
    /// retrieval (WTD_CACHE_ONLY_URL_RETRIEVAL): WinVerifyTrust never
    /// hits the network for CRL/OCSP during a scan. Results cache by
    /// (normalized path, last-write UTC) for the session.
    /// </summary>
    public sealed class AuthenticodePublisherVerifier : IPublisherVerifier
    {
        private readonly ConcurrentDictionary<string, PublisherInfo> _cache
            = new ConcurrentDictionary<string, PublisherInfo>(
                StringComparer.OrdinalIgnoreCase);

        public PublisherInfo Verify(string targetPath)
        {
            string key;
            try
            {
                key = Path.GetFullPath(targetPath) + "|"
                    + File.GetLastWriteTimeUtc(targetPath).Ticks;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new PublisherInfo(BootSignatureStatus.Unparseable);
            }
            return _cache.GetOrAdd(key, _ => VerifyUncached(targetPath));
        }

        internal static PublisherInfo VerifyUncached(string targetPath)
        {
            int result = WinVerifyTrustCacheOnly(targetPath);
            const int TrustENoSignature = unchecked((int)0x800B0100);
            if (result == TrustENoSignature)
                return new PublisherInfo(BootSignatureStatus.Unsigned);
            if (result != 0)
                return new PublisherInfo(BootSignatureStatus.InvalidSignature);
            string? publisher = null;
            try
            {
#pragma warning disable SYSLIB0057
                using var rawCert = X509Certificate.CreateFromSignedFile(targetPath);
#pragma warning restore SYSLIB0057
                using var cert = new X509Certificate2(rawCert);
                publisher = cert.GetNameInfo(
                    X509NameType.SimpleName, forIssuer: false);
                if (string.IsNullOrWhiteSpace(publisher))
                    publisher = cert.Subject;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
            bool microsoft = publisher != null
                && publisher.Contains("Microsoft",
                    StringComparison.OrdinalIgnoreCase);
            return new PublisherInfo(
                microsoft
                    ? BootSignatureStatus.SignedMicrosoft
                    : BootSignatureStatus.SignedThirdParty,
                publisher);
        }

        private static int WinVerifyTrustCacheOnly(string filePath)
        {
            var actionId = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
            IntPtr filePathPtr = Marshal.StringToCoTaskMemUni(filePath);
            IntPtr fileInfoPtr = IntPtr.Zero;
            try
            {
                var fileInfo = new WinTrustFileInfo
                {
                    cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
                    pcwszFilePath = filePathPtr
                };
                fileInfoPtr = Marshal.AllocCoTaskMem(
                    Marshal.SizeOf<WinTrustFileInfo>());
                Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);
                const uint WtdUiNone = 2;
                const uint WtdChoiceFile = 1;
                const uint WtdStateActionVerify = 1;
                const uint WtdStateActionClose = 2;
                const uint WtdRevokeWholeChain = 1;
                const uint WtdRevokeNone = 0;
                const uint WtdCacheOnlyUrlRetrieval = 0x00001000;
                const uint WtdRevocationCheckNone = 0x00000010;

                int Verify(uint revocation, uint flags)
                {
                    var data = new WinTrustData
                    {
                        cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                        dwUIChoice = WtdUiNone,
                        fdwRevocationChecks = revocation,
                        dwUnionChoice = WtdChoiceFile,
                        pFile = fileInfoPtr,
                        dwStateAction = WtdStateActionVerify,
                        dwProvFlags = flags
                    };
                    int result = WinVerifyTrust(IntPtr.Zero, ref actionId, ref data);
                    data.dwStateAction = WtdStateActionClose;
                    WinVerifyTrust(IntPtr.Zero, ref actionId, ref data);
                    return result;
                }

                int result = Verify(WtdRevokeWholeChain,
                    WtdCacheOnlyUrlRetrieval);
                if (result == unchecked((int)0x80092013)
                    || result == unchecked((int)0x80092012))
                {
                    result = Verify(WtdRevokeNone,
                        WtdCacheOnlyUrlRetrieval | WtdRevocationCheckNone);
                }
                return result;
            }
            finally
            {
                if (fileInfoPtr != IntPtr.Zero)
                    Marshal.FreeCoTaskMem(fileInfoPtr);
                Marshal.FreeCoTaskMem(filePathPtr);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WinTrustFileInfo
        {
            public uint cbStruct;
            public IntPtr pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WinTrustData
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public IntPtr pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
            public IntPtr pSignatureSettings;
        }

        [DllImport("wintrust.dll", ExactSpelling = true,
            SetLastError = false, CharSet = CharSet.Unicode)]
        private static extern int WinVerifyTrust(IntPtr hwnd,
            ref Guid pgActionID, ref WinTrustData pWVTData);
    }
}
