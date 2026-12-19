using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Management;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Xml;
using Microsoft.Win32;
using Tempo.Models;
using Tempo.Services;
using Tempo.Services.Elevation;

namespace Tempo
{
    public partial class App : System.Windows.Application
    {
        private static readonly object _logLock = new();
        private const long MaxLogSizeBytes = 5 * 1024 * 1024; // 5 MB rotation threshold
        private static DateTime _lastUnhandledUiNoticeUtc = DateTime.MinValue;

        public static string GetOwnExePath()
        {
            string? path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
                return path;

            try
            {
                path = Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    return path;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }

            path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Tempo.exe");
            return path;
        }

        public static bool IsAdministrator()
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return false;
            }
        }

        private static void LogError(string level, string message)
        {
            try
            {
                lock (_logLock)
                {
                    string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Tempo");
                    if (!System.IO.Directory.Exists(dir)) System.IO.Directory.CreateDirectory(dir);
                    string logFile = System.IO.Path.Combine(dir, "error.log");

                    var fi = new System.IO.FileInfo(logFile);
                    if (fi.Exists && fi.Length > MaxLogSizeBytes)
                    {
                        string oldLog = logFile + ".old";
                        System.IO.File.Move(logFile, oldLog, overwrite: true);
                    }

                    string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}";
                    System.IO.File.AppendAllText(logFile, line + Environment.NewLine);
                }
            }
            catch (Exception logEx) when (logEx is System.IO.IOException or UnauthorizedAccessException or SecurityException)
            {
                // Defensive fallback: logging failure swallowed silently to avoid crash loop
            }
        }

        private static void HandleElevatedChildCommand(string[] args)
        {
            if (!IsAdministrator())
            {
                Environment.Exit(10); // Distinct exit code: Not Administrator
            }

            // Strict argument counts for every helper command (P1 #8):
            // extra arguments are rejected, never ignored.
            if (!ElevatedHelperValidation.HasValidArgumentCount(args))
            {
                Environment.Exit(11); // Invalid argument count
            }

            string command = args[0];
            if (command.Equals("--set-approved", StringComparison.OrdinalIgnoreCase))
            {

                try
                {
                    string subPath = Encoding.UTF8.GetString(Convert.FromBase64String(args[1]));
                    string appName = Encoding.UTF8.GetString(Convert.FromBase64String(args[2]));
                    byte[] bytes = Convert.FromBase64String(args[3]);

                    // P1 #8: only 0x02/0x03 markers, Run/Run32 approved
                    // subkeys only (no StartupFolder), and the name must
                    // already exist in the corresponding Run key. The
                    // 0x06 system-managed marker can neither be forged
                    // (rejected here) nor overwritten (checked below).
                    bool NameExistsInCorrespondingRunKey(string name)
                    {
                        var view = subPath.EndsWith("Run32", StringComparison.OrdinalIgnoreCase)
                            ? RegistryView.Registry32
                            : RegistryView.Registry64;
                        using var runBase = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                        using var runKey = runBase.OpenSubKey(ElevatedHelperValidation.RunSubKey, false);
                        return runKey != null
                            && runKey.GetValueNames().Any(n =>
                                n.Equals(name, StringComparison.OrdinalIgnoreCase));
                    }

                    if (!ElevatedHelperValidation.IsValidSetApprovedRequest(
                            subPath, appName, bytes, NameExistsInCorrespondingRunKey))
                    {
                        Environment.Exit(12); // Invalid --set-approved request
                    }

                    using var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                    using var existingKey = hklm64.OpenSubKey(subPath, false);
                    if (existingKey != null)
                    {
                        var existingVal = existingKey.GetValue(appName);
                        if (existingVal is byte[] existingBytes && existingBytes.Length > 0 && existingBytes[0] == 0x06)
                        {
                            Environment.Exit(12); // System managed app protected from modification
                        }
                    }

                    using var key = hklm64.CreateSubKey(subPath, true);
                    if (key != null)
                    {
                        key.SetValue(appName, bytes, RegistryValueKind.Binary);
                        Environment.Exit(0);
                    }
                    Environment.Exit(13);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Environment.Exit(13);
                }
            }
            else if (command.Equals("--measure-boot", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    ExecuteElevatedBootMeasure();
                    Environment.Exit(0);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Environment.Exit(20);
                }
            }
            else if (command.Equals("--trim", StringComparison.OrdinalIgnoreCase))
            {

                string letter = args[1].Trim().TrimEnd(':', '\\', '/').ToUpperInvariant();
                if (letter.Length != 1 || letter[0] < 'A' || letter[0] > 'Z')
                {
                    Environment.Exit(12); // Invalid drive letter
                }

                // Media type is validated by HasValidArgumentCount
                // (SSD/HDD only); the executed command matches the
                // label the user saw: HDD /D, SSD /L (P2 #22).
                string mediaType = args[2].ToUpperInvariant();
                var (_, defragArgument) = CleanupService.DriveActionFor(mediaType);
                if (defragArgument.Length == 0)
                {
                    Environment.Exit(12); // Unknown media type rejected
                }

                try
                {
                    var dInfo = new DriveInfo(letter);
                    if (dInfo.DriveType != DriveType.Fixed)
                    {
                        Environment.Exit(12); // Non-fixed drive rejected
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Environment.Exit(12);
                }

                try
                {
                    string defragExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "defrag.exe");
                    if (!File.Exists(defragExe))
                    {
                        Environment.Exit(13);
                    }

                    var defragPsi = new ProcessStartInfo
                    {
                        FileName = defragExe,
                        Arguments = $"{letter}: {defragArgument}",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };

                    // Drain stdout/stderr asynchronously while waiting:
                    // redirected-but-unread streams can deadlock defrag
                    // on a full pipe buffer (P1 #13). This elevated
                    // helper owns the defrag child, so killing it on
                    // timeout is both possible and intended.
                    var defragRun = ProcessRunner.Run(defragPsi,
                        CleanupService.DriveActionTimeoutMs(mediaType), killOnTimeout: true);
                    if (defragRun.TimedOut)
                    {
                        Environment.Exit(14); // Timeout watchdog triggered
                    }

                    Environment.Exit(defragRun.ExitCode == 0 ? 0 : (defragRun.ExitCode ?? 13));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Environment.Exit(13);
                }
            }
            else if (command.Equals("--run-batch", StringComparison.OrdinalIgnoreCase))
            {
                // GUID + plan hash only (validated above); all batch
                // logic and the action allowlist live in
                // Services/Elevation, not in this God class.
                if (!ElevatedIpcChannel.TryParseCorrelationId(args[1], out Guid planId))
                {
                    Environment.Exit(12);
                }
                Environment.Exit(BatchElevatedRunner.Run(planId, args[2]));
            }
            else if (command.Equals("--init-batch-channel", StringComparison.OrdinalIgnoreCase))
            {
                Environment.Exit(BatchElevatedRunner.RunInitChannel());
            }
            else if (command.Equals("--clean-system-temp", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    // Correlation ID only (GUID "N", validated in
                    // HasValidArgumentCount): no caller-supplied path
                    // is accepted, so there is no target to spoof.
                    if (!ElevatedIpcChannel.TryParseCorrelationId(args[1], out Guid correlationId))
                    {
                        Environment.Exit(12); // Invalid correlation ID
                    }
                    bool includeSensitive = args.Length == 3;
                    ExecuteElevatedSystemClean(correlationId, includeSensitive);
                    Environment.Exit(0);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Environment.Exit(30);
                }
            }

            Environment.Exit(1);
        }

        private static void ExecuteElevatedSystemClean(Guid correlationId, bool includeSensitiveSystemLocations = false)
        {
            // Result channel is %ProgramData%\Tempo (P1 #14): the elevated
            // account's %AppData% is unreachable for the interactive user
            // when UAC was approved with a different admin account. The
            // result filename derives from the run's correlation ID, so
            // no caller-supplied path can redirect the write.

            long freedBytes = 0;
            int deletedFiles = 0;
            int skippedFiles = 0;

            // Same allowlist/checks as the unelevated path; sensitive
            // locations only when the user explicitly opted in (P0 #3).
            var sysDirs = CleanupService.GetSystemTemporaryDirectories();
            if (includeSensitiveSystemLocations)
            {
                sysDirs.AddRange(CleanupService.GetSensitiveSystemDirectories());
            }
            CleanupService.CleanDirectoriesInternal(sysDirs, ref freedBytes, ref deletedFiles, ref skippedFiles, includeSensitiveSystemLocations);

            string json = $"{{\"DeletedCount\":{deletedFiles},\"FreedBytes\":{freedBytes},\"SkippedCount\":{skippedFiles}}}";
            // Reparse-validated write with restricted DACL (P1 #6). A
            // planted junction makes this throw, and the helper exits
            // non-zero instead of writing outside the channel.
            ElevatedIpcChannel.WriteResult(json, correlationId);
        }

        private static string? ExtractXmlValue(string xml, string fieldName)
        {
            string marker1 = $"Name='{fieldName}'";
            string marker2 = $"Name=\"{fieldName}\"";
            int idx = xml.IndexOf(marker1, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) idx = xml.IndexOf(marker2, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                int s = xml.IndexOf('>', idx);
                int e = xml.IndexOf('<', s);
                if (s >= 0 && e > s)
                {
                    return xml.Substring(s + 1, e - s - 1);
                }
            }
            return null;
        }

        private static void ExecuteElevatedBootMeasure()
        {
            long mainPathMs = 0;
            try
            {
                var query = new EventLogQuery("Microsoft-Windows-Diagnostics-Performance/Operational", PathType.LogName, "*[System[(EventID=100)]]")
                {
                    ReverseDirection = true
                };
                using var reader = new EventLogReader(query);
                EventRecord? rec = reader.ReadEvent();
                if (rec != null)
                {
                    using (rec)
                    {
                        string xml = rec.ToXml();
                        int idx = xml.IndexOf("MainPathBootTime", StringComparison.OrdinalIgnoreCase);
                        if (idx >= 0)
                        {
                            int s = xml.IndexOf('>', idx);
                            int e = xml.IndexOf('<', s);
                            if (s >= 0 && e > s)
                            {
                                string val = xml.Substring(s + 1, e - s - 1);
                                long.TryParse(val, out mainPathMs);
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }

            var apps = new List<BootMeasureAppItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                string sysRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                string wdiDir = Path.Combine(sysRoot, "System32", "wdi", "LogFiles", "StartupInfo");
                if (Directory.Exists(wdiDir))
                {
                    var di = new DirectoryInfo(wdiDir);
                    var xmlFiles = di.GetFiles("*.xml").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
                    if (xmlFiles.Count > 0)
                    {
                        var doc = new XmlDocument();
                        doc.Load(xmlFiles[0].FullName);
                        var procNodes = doc.SelectNodes("//process");
                        if (procNodes != null)
                        {
                            foreach (XmlNode pNode in procNodes)
                            {
                                string? pNameRaw = pNode.Attributes?["name"]?.Value;
                                if (string.IsNullOrWhiteSpace(pNameRaw)) continue;

                                string pName = HardwareMonitorService.ExtractProcessBaseName(pNameRaw, pNameRaw);
                                if (!string.IsNullOrEmpty(pName) && seen.Add(pName))
                                {
                                    long cpu = 0;
                                    long disk = 0;
                                    string? cpuAttr = pNode.Attributes?["cpuTimeMs"]?.Value;
                                    if (!string.IsNullOrEmpty(cpuAttr)) long.TryParse(cpuAttr, out cpu);

                                    string? diskAttr = pNode.Attributes?["diskBytes"]?.Value ?? pNode.Attributes?["diskBytesTotal"]?.Value;
                                    if (!string.IsNullOrEmpty(diskAttr)) long.TryParse(diskAttr, out disk);

                                    apps.Add(new BootMeasureAppItem
                                    {
                                        ProcessName = pName,
                                        CpuMs = cpu,
                                        DiskBytes = disk
                                    });
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }

            try
            {
                var query101 = new EventLogQuery("Microsoft-Windows-Diagnostics-Performance/Operational", PathType.LogName, "*[System[(EventID=101)]]")
                {
                    ReverseDirection = true
                };
                using var reader101 = new EventLogReader(query101);
                for (int i = 0; i < 50; i++)
                {
                    EventRecord? rec = reader101.ReadEvent();
                    if (rec == null) break;
                    using (rec)
                    {
                        string xml = rec.ToXml();
                        string? nameData = ExtractXmlValue(xml, "Name") ?? ExtractXmlValue(xml, "AppPath");
                        if (!string.IsNullOrWhiteSpace(nameData))
                        {
                            string pName = HardwareMonitorService.ExtractProcessBaseName(nameData, nameData);
                            if (!string.IsNullOrEmpty(pName) && seen.Add(pName))
                            {
                                long cpu = 0;
                                long disk = 0;
                                string? cpuData = ExtractXmlValue(xml, "TotalTime") ?? ExtractXmlValue(xml, "CpuTime");
                                if (!string.IsNullOrEmpty(cpuData)) long.TryParse(cpuData, out cpu);

                                string? diskData = ExtractXmlValue(xml, "DiskBytes") ?? ExtractXmlValue(xml, "TotalDiskBytes");
                                if (!string.IsNullOrEmpty(diskData)) long.TryParse(diskData, out disk);

                                apps.Add(new BootMeasureAppItem
                                {
                                    ProcessName = pName,
                                    CpuMs = cpu,
                                    DiskBytes = disk
                                });
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }

            string bootId = "";
            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT LastBootUpTime FROM Win32_OperatingSystem");
                using var coll = searcher.Get();
                foreach (ManagementObject mo in coll)
                {
                    using (mo)
                    {
                        if (mo["LastBootUpTime"] is string bStr)
                        {
                            bootId = ManagementDateTimeConverter.ToDateTime(bStr).ToUniversalTime().ToString("o");
                            break;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }

            var cacheObj = new BootMeasureCache
            {
                Timestamp = DateTime.UtcNow,
                BootId = bootId,
                MainPathBootMs = mainPathMs,
                Apps = apps
            };

            string json = JsonSerializer.Serialize(cacheObj, new JsonSerializerOptions { WriteIndented = true });

            // Same ProgramData channel as the clean result (P1 #6/#14):
            // reparse-validated directory with restricted DACL, and no
            // fallback into the elevated account's %AppData% where the
            // interactive user could never read it.
            string channelDir = ElevatedIpcChannel.EnsureChannelDirectory();
            string targetFile = Path.Combine(channelDir, "boot-measure.json");
            if (ElevatedIpcChannel.HasReparsePointInPath(targetFile))
            {
                throw new InvalidOperationException(
                    "Refusing boot-measure write: reparse point in path " + targetFile);
            }
            File.WriteAllText(targetFile, json, Encoding.UTF8);

            var fileInfo = new FileInfo(targetFile);
            var fileSecurity = fileInfo.GetAccessControl();
            fileSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

            fileSecurity.ResetAccessRule(new FileSystemAccessRule(adminSid, FileSystemRights.FullControl, AccessControlType.Allow));
            fileSecurity.AddAccessRule(new FileSystemAccessRule(usersSid, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            fileInfo.SetAccessControl(fileSecurity);
        }

        private static void RunSmartCareScanReminder()
        {
            try
            {
                var executor =
                    new Tempo.Services.Optimization.SmartCare
                        .SmartCareExecutor();
                var scan = executor.ScanAsync()
                    .GetAwaiter().GetResult();
                var keys = executor.DefaultCleanerKeys()
                    .Concat(executor.DefaultProfileKeys(scan.Profile))
                    .ToList();
                var preview = executor.PreviewAsync(scan, keys)
                    .GetAwaiter().GetResult();
                string dir = Path.Combine(
                    Environment.GetFolderPath(
                        Environment.SpecialFolder.LocalApplicationData),
                    "Tempo");
                Directory.CreateDirectory(dir);
                string line = DateTimeOffset.Now.ToString("o")
                    + " Smart Care scan: " + preview.Lines.Count
                    + " applicable item(s). Open Tempo > Optimize "
                    + "> Smart Care to preview and apply.";
                File.AppendAllText(Path.Combine(dir,
                    "smart-care-scan.log"), line + Environment.NewLine);
                MessageBox.Show(line, "Tempo Smart Care",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogError("SmartCareScan", ex.ToString());
            }
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            if (e.Args.Length == 1 && e.Args[0].Equals(
                    "--smart-care-scan",
                    StringComparison.OrdinalIgnoreCase))
            {
                // Weekly maintenance: scan + reminder only. This
                // path has no apply/delete capability at all.
                RunSmartCareScanReminder();
                Environment.Exit(0);
                return;
            }
            if (e.Args.Length > 0)
            {
                string firstArg = e.Args[0];
                if (firstArg.Equals("--set-approved", StringComparison.OrdinalIgnoreCase) ||
                    firstArg.Equals("--measure-boot", StringComparison.OrdinalIgnoreCase) ||
                    firstArg.Equals("--trim", StringComparison.OrdinalIgnoreCase) ||
                    firstArg.Equals("--clean-system-temp", StringComparison.OrdinalIgnoreCase) ||
                    firstArg.Equals("--run-batch", StringComparison.OrdinalIgnoreCase) ||
                    firstArg.Equals("--init-batch-channel", StringComparison.OrdinalIgnoreCase))
                {
                    HandleElevatedChildCommand(e.Args);
                    return;
                }
            }

            this.DispatcherUnhandledException += (s, args) =>
            {
                var ex = args.Exception;
                if (ex is OutOfMemoryException or StackOverflowException or AccessViolationException)
                {
                    return; // Fatal: let runtime terminate cleanly
                }

                // Log AND tell the user, instead of silently swallowing
                // (P1 #10): the app recovers, but the failure is visible
                // and understandable. Throttled so a repeating fault
                // cannot spam modal dialogs.
                LogError("ERROR", $"UI Exception ({ex.GetType().Name}): {ex.Message}\n{ex.StackTrace}");
                args.Handled = true;

                var now = DateTime.UtcNow;
                if (!this.Dispatcher.HasShutdownStarted &&
                    now - _lastUnhandledUiNoticeUtc >= TimeSpan.FromSeconds(30))
                {
                    _lastUnhandledUiNoticeUtc = now;
                    try
                    {
                        bool isAr = LocalizationManager.CurrentLanguage == "ar";
                        MessageBox.Show(
                            isAr
                                ? $"حدث خطأ غير متوقع وتمت استعادة التطبيق.\n{ex.Message}\nتم تسجيل التفاصيل في سجل الأخطاء."
                                : $"Tempo hit an unexpected error and recovered.\n{ex.Message}\nDetails were written to the error log.",
                            "Tempo",
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                    }
                    catch (Exception noticeEx) when (noticeEx is not OutOfMemoryException)
                    {
                        LogError("ERROR", $"Failed to show unhandled-exception notice: {noticeEx.Message}");
                    }
                }
            };

            AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            {
                LogError("FATAL", $"Domain Exception: {args.ExceptionObject}");
            };

            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, args) =>
            {
                LogError("ERROR", $"Unobserved task exception: {args.Exception.GetType().Name}: {args.Exception.Message}");
                args.SetObserved();
            };

            base.OnStartup(e);
            // Least privilege: runs normally for standard user; elevation requested only per-action
        }
    }
}
