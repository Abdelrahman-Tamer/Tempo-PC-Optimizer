using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Tempo.Services.Elevation
{
    /// <summary>
    /// Concrete elevated handlers for the closed allowlist actions used by
    /// Tempo.ElevatedHelper. Every parameter is already validated by
    /// BatchActionAllowlist; each handler re-checks safety invariants locally.
    /// </summary>
    public static class ProductionBatchHandlers
    {
        public static IReadOnlyDictionary<string, IBatchActionHandler> CreateRegistry(
            IRestorePointService? restorePointService = null)
        {
            var rpService = restorePointService ?? new Win32RestorePointService();
            var list = new IBatchActionHandler[]
            {
                new RestorePointCreateHandler(rpService),
                new CleanSystemCategoryHandler(),
                new CleanDismHandler(),
                new BootRunApprovedHandler(),
                new BootStartupFolderApprovedHandler(),
                new BootScheduledTaskHandler()
            };

            var map = new Dictionary<string, IBatchActionHandler>(StringComparer.Ordinal);
            foreach (var handler in list)
                map[handler.ActionId] = handler;
            return map;
        }

        private sealed class RestorePointCreateHandler : IBatchActionHandler
        {
            private readonly IRestorePointService _service;
            public RestorePointCreateHandler(IRestorePointService service) => _service = service;
            public string ActionId => BatchActionAllowlist.RestorePointActionId;

            public bool ValidateParameters(BatchStep step, out string error)
            {
                error = string.Empty;
                return step.Parameters.Count == 0
                    && string.Equals(step.TargetId, BatchActionAllowlist.RestorePointTargetId, StringComparison.Ordinal);
            }

            public StateValue CaptureBefore(BatchStep step) => new StateValue.Missing();

            public StateValue Apply(BatchStep step)
            {
                var outcome = _service.TryBegin("Tempo PC Optimizer: Pre-Optimization Guard");
                if (outcome.SequenceNumber is long seq && seq > 0)
                    _service.TryEnd(seq);

                if (outcome.Status != RestorePointStatus.CreatedOrRecent)
                {
                    throw new BatchStepException(
                        outcome.Status == RestorePointStatus.SkippedDisabled ? "restore-point-disabled" : "restore-point-failed",
                        outcome.Warning ?? "Unable to create Windows Restore Point.");
                }

                return outcome.SequenceNumber.HasValue
                    ? new StateValue.Text($"sequence:{outcome.SequenceNumber.Value}")
                    : new StateValue.Text(outcome.Status.ToString());
            }
        }

        private sealed class CleanSystemCategoryHandler : IBatchActionHandler
        {
            public string ActionId => BatchActionAllowlist.CleanSystemPurgeActionId;

            public bool ValidateParameters(BatchStep step, out string error)
            {
                error = string.Empty;
                if (!step.Parameters.TryGetValue("category", out var catEl) || catEl.ValueKind != JsonValueKind.String)
                {
                    error = "Missing category.";
                    return false;
                }
                string? cat = catEl.GetString();
                if (ResolveCategoryDirectory(cat) == null)
                {
                    error = "Unsupported clean category.";
                    return false;
                }
                return true;
            }

            public StateValue CaptureBefore(BatchStep step) => new StateValue.Missing();

            public StateValue Apply(BatchStep step)
            {
                string category = step.Parameters["category"].GetString()!;
                int cutoffHours = step.Parameters["cutoffHours"].GetInt32();
                string? dir = ResolveCategoryDirectory(category);
                if (string.IsNullOrEmpty(dir))
                    throw new BatchStepException("invalid-category", "Category is not allowlisted.");

                if (!Directory.Exists(dir))
                    return new StateValue.Text("deleted=0;bytes=0");

                if (ElevatedIpcChannel.HasReparsePointInPath(dir))
                    throw new BatchStepException("reparse-blocked", "Refusing to clean through a reparse point.");

                DateTime cutoffUtc = DateTime.UtcNow.AddHours(-cutoffHours);
                long freedBytes = 0;
                int deletedFiles = 0;

                DeleteDirectoryFilesSafe(new DirectoryInfo(dir), cutoffUtc, ref freedBytes, ref deletedFiles);
                return new StateValue.Text($"deleted={deletedFiles};bytes={freedBytes}");
            }

            private static string? ResolveCategoryDirectory(string? category)
            {
                string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (string.IsNullOrWhiteSpace(winDir))
                    return null;

                return category switch
                {
                    "win-temp" => Path.Combine(winDir, "Temp"),
                    "update-download" => Path.Combine(winDir, "SoftwareDistribution", "Download"),
                    "cbs-logs" => Path.Combine(winDir, "Logs", "CBS"),
                    "minidump" => Path.Combine(winDir, "Minidump"),
                    _ => null
                };
            }

            private static void DeleteDirectoryFilesSafe(
                DirectoryInfo root,
                DateTime cutoffUtc,
                ref long freedBytes,
                ref int deletedFiles)
            {
                var stack = new Stack<DirectoryInfo>();
                stack.Push(root);
                while (stack.Count > 0)
                {
                    var current = stack.Pop();
                    if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;

                    try
                    {
                        foreach (var sub in current.EnumerateDirectories())
                        {
                            if ((sub.Attributes & FileAttributes.ReparsePoint) == 0)
                                stack.Push(sub);
                        }
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }

                    try
                    {
                        foreach (var file in current.EnumerateFiles())
                        {
                            try
                            {
                                if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                                    continue;
                                if (file.LastWriteTimeUtc > cutoffUtc)
                                    continue;
                                if (!HardcodedRedList.ValidateCleanerPath(file.FullName).IsAllowed)
                                    continue;

                                long len = file.Length;
                                file.Delete();
                                freedBytes += len;
                                deletedFiles++;
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                        }
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
                }
            }
        }

        private sealed class CleanDismHandler : IBatchActionHandler
        {
            public string ActionId => BatchActionAllowlist.CleanDismActionId;

            public bool ValidateParameters(BatchStep step, out string error)
            {
                error = string.Empty;
                if (!step.Parameters.TryGetValue("mode", out var modeEl) || modeEl.ValueKind != JsonValueKind.String)
                {
                    error = "Missing mode.";
                    return false;
                }
                string? mode = modeEl.GetString();
                if (mode != "analyze" && mode != "cleanup")
                {
                    error = "Only analyze and cleanup DISM modes are permitted; /ResetBase is forbidden.";
                    return false;
                }
                return true;
            }

            public StateValue CaptureBefore(BatchStep step) => new StateValue.Missing();

            public StateValue Apply(BatchStep step)
            {
                string mode = step.Parameters["mode"].GetString()!;
                string args = DismCommandLine.ArgumentsFor(mode);
                if (args.Contains("ResetBase", StringComparison.OrdinalIgnoreCase))
                    throw new BatchStepException("forbidden-dism-arg", "/ResetBase is strictly forbidden.");

                string dismExe = Path.Combine(Environment.SystemDirectory, "dism.exe");
                if (!File.Exists(dismExe))
                    throw new BatchStepException("dism-missing", "dism.exe was not found in System32.");

                var psi = new ProcessStartInfo
                {
                    FileName = dismExe,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var proc = Process.Start(psi)
                    ?? throw new BatchStepException("dism-launch-failed", "Failed to start dism.exe.");

                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();

                if (!proc.WaitForExit(mode == "cleanup" ? 600_000 : 240_000))
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    throw new BatchStepException("dism-timeout", "DISM timed out.");
                }

                string stdout = stdoutTask.GetAwaiter().GetResult();
                string stderr = stderrTask.GetAwaiter().GetResult();

                // 0 = success, 3010 = success (reboot required)
                if (proc.ExitCode != 0 && proc.ExitCode != 3010)
                {
                    string detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                    if (detail.Length > 280) detail = detail.Substring(0, 280);
                    throw new BatchStepException("dism-exit-" + proc.ExitCode,
                        $"DISM exited with code {proc.ExitCode}: {detail.Trim()}");
                }

                if (mode == "analyze")
                {
                    long reclaimable = ParseDismReclaimableBytes(stdout);
                    bool recommended = stdout.Contains("Component Store Cleanup Recommended : Yes", StringComparison.OrdinalIgnoreCase)
                        || stdout.Contains("Cleanup Recommended : Yes", StringComparison.OrdinalIgnoreCase);
                    return new StateValue.Text($"mode=analyze;reclaimableBytes={reclaimable};recommended={recommended};exit={proc.ExitCode}");
                }

                return new StateValue.Text($"mode=cleanup;exit={proc.ExitCode}");
            }
        }

        internal static long ParseDismReclaimableBytes(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
                return 0;

            foreach (string rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (line.IndexOf("Reclaimable Packages", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;
                if (line.IndexOf("Component Store", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("Reclaimable", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("Backups and Disabled Features", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var match = System.Text.RegularExpressions.Regex.Match(
                        line,
                        @"(\d+(?:[.,]\d+)?)\s*(GB|MB|KB)\b",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (match.Success &&
                        double.TryParse(match.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
                    {
                        string unit = match.Groups[2].Value.ToUpperInvariant();
                        long mult = unit switch
                        {
                            "GB" => 1024L * 1024 * 1024,
                            "MB" => 1024L * 1024,
                            _ => 1024L
                        };
                        return (long)Math.Round(val * mult);
                    }
                }
            }
            return 0;
        }

        private sealed class BootRunApprovedHandler : IBatchActionHandler
        {
            public string ActionId => BatchActionAllowlist.BootRunApprovedActionId;

            public bool ValidateParameters(BatchStep step, out string error)
            {
                error = string.Empty;
                return step.Parameters.ContainsKey("view")
                    && step.Parameters.ContainsKey("valueName")
                    && step.Parameters.ContainsKey("approvedBytes");
            }

            public StateValue CaptureBefore(BatchStep step)
            {
                string view = step.Parameters["view"].GetString()!;
                string valueName = step.Parameters["valueName"].GetString()!;
                string subKey = view == "registry32"
                    ? ElevatedHelperValidation.ApprovedRun32SubKey
                    : ElevatedHelperValidation.ApprovedRunSubKey;

                return ReadHklmApprovedState(subKey, valueName);
            }

            public StateValue Apply(BatchStep step)
            {
                string view = step.Parameters["view"].GetString()!;
                string valueName = step.Parameters["valueName"].GetString()!;
                string subKey = view == "registry32"
                    ? ElevatedHelperValidation.ApprovedRun32SubKey
                    : ElevatedHelperValidation.ApprovedRunSubKey;

                return WriteHklmApprovedState(subKey, valueName, step.Parameters["approvedBytes"]);
            }
        }

        private sealed class BootStartupFolderApprovedHandler : IBatchActionHandler
        {
            private const string ApprovedStartupFolderSubKey =
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";

            public string ActionId => BatchActionAllowlist.BootStartupFolderActionId;

            public bool ValidateParameters(BatchStep step, out string error)
            {
                error = string.Empty;
                return step.Parameters.ContainsKey("fileName")
                    && step.Parameters.ContainsKey("approvedBytes");
            }

            public StateValue CaptureBefore(BatchStep step)
            {
                string fileName = step.Parameters["fileName"].GetString()!;
                return ReadHklmApprovedState(ApprovedStartupFolderSubKey, fileName);
            }

            public StateValue Apply(BatchStep step)
            {
                string fileName = step.Parameters["fileName"].GetString()!;
                return WriteHklmApprovedState(ApprovedStartupFolderSubKey, fileName, step.Parameters["approvedBytes"]);
            }
        }

        private sealed class BootScheduledTaskHandler : IBatchActionHandler
        {
            public string ActionId => BatchActionAllowlist.BootScheduledTaskActionId;

            public bool ValidateParameters(BatchStep step, out string error)
            {
                error = string.Empty;
                if (!step.Parameters.TryGetValue("taskPath", out var pathEl) || pathEl.ValueKind != JsonValueKind.String)
                {
                    error = "Missing taskPath.";
                    return false;
                }
                string path = pathEl.GetString() ?? string.Empty;
                if (!HardcodedRedList.ValidateTarget(RedListTargetKind.Startup, path).IsAllowed)
                {
                    error = "Task is protected by HardcodedRedList.";
                    return false;
                }
                return true;
            }

            public StateValue CaptureBefore(BatchStep step)
            {
                string taskPath = step.Parameters["taskPath"].GetString()!;
                return QueryTaskEnabledDWord(taskPath);
            }

            public StateValue Apply(BatchStep step)
            {
                string taskPath = step.Parameters["taskPath"].GetString()!;
                bool enable = step.Parameters["enabled"].GetBoolean();

                string schtasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
                var psi = new ProcessStartInfo
                {
                    FileName = schtasks,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("/Change");
                psi.ArgumentList.Add("/TN");
                psi.ArgumentList.Add(taskPath);
                psi.ArgumentList.Add(enable ? "/ENABLE" : "/DISABLE");

                using var proc = Process.Start(psi)
                    ?? throw new BatchStepException("schtasks-launch-failed", "Failed to start schtasks.exe.");
                string stderr = proc.StandardError.ReadToEnd();
                proc.StandardOutput.ReadToEnd();
                if (!proc.WaitForExit(15_000))
                {
                    try { proc.Kill(); } catch { }
                    throw new BatchStepException("schtasks-timeout", "schtasks timed out.");
                }
                if (proc.ExitCode != 0)
                {
                    throw new BatchStepException("schtasks-exit-" + proc.ExitCode,
                        string.IsNullOrWhiteSpace(stderr) ? $"schtasks exited {proc.ExitCode}" : stderr.Trim());
                }

                return new StateValue.DWord(enable ? 1u : 0u);
            }

            private static StateValue QueryTaskEnabledDWord(string taskPath)
            {
                string schtasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
                var psi = new ProcessStartInfo
                {
                    FileName = schtasks,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("/Query");
                psi.ArgumentList.Add("/TN");
                psi.ArgumentList.Add(taskPath);
                psi.ArgumentList.Add("/XML");

                using var proc = Process.Start(psi)
                    ?? throw new BatchStepException("schtasks-launch-failed", "Failed to query scheduled task.");
                string xml = proc.StandardOutput.ReadToEnd();
                proc.StandardError.ReadToEnd();
                if (!proc.WaitForExit(15_000) || proc.ExitCode != 0)
                    throw new BatchStepException("task-query-failed", "Unable to query scheduled task state.");

                try
                {
                    var doc = XDocument.Parse(xml);
                    var enabledEl = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Enabled");
                    bool isEnabled = enabledEl == null || !string.Equals(enabledEl.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase);
                    return new StateValue.DWord(isEnabled ? 1u : 0u);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    throw new BatchStepException("task-xml-invalid", ex.Message);
                }
            }
        }

        private static StateValue ReadHklmApprovedState(string subKey, string valueName)
        {
            using var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm64.OpenSubKey(subKey, writable: false);
            if (key == null)
                return new StateValue.Missing();

            object? val = key.GetValue(valueName);
            if (val == null)
                return new StateValue.Missing();

            if (val is byte[] bytes && bytes.Length > 0)
            {
                if (bytes[0] == 0x06)
                    throw new BatchStepException("system-managed-0x06", "System-managed startup entry cannot be modified.");
                return new StateValue.Binary(Convert.ToBase64String(bytes));
            }

            throw new BatchStepException("unexpected-registry-type", "Unexpected StartupApproved value type.");
        }

        private static StateValue WriteHklmApprovedState(string subKey, string valueName, JsonElement approvedBytesEl)
        {
            using var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            if (approvedBytesEl.ValueKind == JsonValueKind.Null)
            {
                using var existing = hklm64.OpenSubKey(subKey, writable: true);
                existing?.DeleteValue(valueName, throwOnMissingValue: false);
                return new StateValue.Missing();
            }

            string base64 = approvedBytesEl.GetString()!;
            byte[] bytes = Convert.FromBase64String(base64);
            if (bytes.Length != 12 || (bytes[0] != 0x02 && bytes[0] != 0x03))
                throw new BatchStepException("invalid-approved-bytes", "Only 0x02/0x03 markers are permitted.");

            using var readKey = hklm64.OpenSubKey(subKey, writable: false);
            if (readKey?.GetValue(valueName) is byte[] current && current.Length > 0 && current[0] == 0x06)
                throw new BatchStepException("system-managed-0x06", "System-managed startup entry cannot be modified.");

            using var key = hklm64.CreateSubKey(subKey, writable: true)
                ?? throw new BatchStepException("registry-open-failed", "Failed to open StartupApproved registry key.");
            key.SetValue(valueName, bytes, RegistryValueKind.Binary);
            return new StateValue.Binary(base64);
        }
    }
}
