using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Tempo.Services.Elevation
{
    public interface IPrivacyTweakRegistryStore
    {
        uint? ReadHklmDword(string subKey, string valueName);
        void WriteHklmDword(string subKey, string valueName, uint value);
        void DeleteHklmValue(string subKey, string valueName);
    }

    public interface IServiceStartupStore
    {
        string? ReadStartupState(string serviceName);
        void SetStartupState(string serviceName, string desiredState);
    }

    /// <summary>
    /// Concrete elevated handlers for the closed allowlist actions used by
    /// Tempo.ElevatedHelper. Every parameter is already validated by
    /// BatchActionAllowlist; each handler re-checks safety invariants locally.
    /// </summary>
    public static class ProductionBatchHandlers
    {
        public static IReadOnlyDictionary<string, IBatchActionHandler> CreateRegistry(
            IRestorePointService? restorePointService = null,
            IPrivacyTweakRegistryStore? privacyStore = null,
            IServiceStartupStore? serviceStore = null)
        {
            var rpService = restorePointService ?? new Win32RestorePointService();
            var regStore = privacyStore ?? new WindowsRegistryPrivacyTweakStore();
            var svcStore = serviceStore ?? new WindowsScmServiceStartupStore();
            var list = new IBatchActionHandler[]
            {
                new RestorePointCreateHandler(rpService),
                new CleanSystemCategoryHandler(),
                new CleanDismHandler(),
                new BootRunApprovedHandler(),
                new BootStartupFolderApprovedHandler(),
                new BootScheduledTaskHandler(),
                new PrivacySystemTweakHandler(regStore),
                new ServiceStartupTypeHandler(svcStore)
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

        private sealed class PrivacySystemTweakHandler : IBatchActionHandler
        {
            private readonly IPrivacyTweakRegistryStore _store;

            public PrivacySystemTweakHandler(IPrivacyTweakRegistryStore store) => _store = store;

            public string ActionId => BatchActionAllowlist.PrivacySystemTweakActionId;

            public bool ValidateParameters(BatchStep step, out string error)
            {
                error = string.Empty;
                if (!step.Parameters.TryGetValue("tweakId", out var tweakEl) || tweakEl.ValueKind != JsonValueKind.String
                    || !step.Parameters.TryGetValue("mode", out var modeEl) || modeEl.ValueKind != JsonValueKind.String
                    || !step.Parameters.TryGetValue("desiredState", out var desiredEl) || desiredEl.ValueKind != JsonValueKind.String)
                {
                    error = "Missing privacy.system-tweak.set parameters.";
                    return false;
                }

                string tweakId = tweakEl.GetString() ?? string.Empty;
                string mode = modeEl.GetString() ?? string.Empty;
                string desiredState = desiredEl.GetString() ?? string.Empty;

                if (!TuneCatalog.SystemPrivacyTweaks.TryGetValue(tweakId, out var def))
                {
                    error = "TweakId is not in the closed system privacy catalog.";
                    return false;
                }

                if (!string.Equals(step.TargetId, tweakId, StringComparison.Ordinal))
                {
                    error = "TargetId does not match tweakId.";
                    return false;
                }

                if (mode == "apply")
                {
                    string expectedApply = TuneCatalog.BuildApplyStateJson(def);
                    if (!string.Equals(desiredState, expectedApply, StringComparison.Ordinal))
                    {
                        error = "desiredState does not match the closed apply target values for this tweak.";
                        return false;
                    }
                    return true;
                }

                if (mode == "restore")
                    return TuneCatalog.TryParseRestoreState(def, desiredState, out _, out error);

                error = "Unsupported privacy mode.";
                return false;
            }

            public StateValue CaptureBefore(BatchStep step)
            {
                string tweakId = step.Parameters["tweakId"].GetString()!;
                if (!TuneCatalog.SystemPrivacyTweaks.TryGetValue(tweakId, out var def))
                    throw new BatchStepException("unknown-tweak", "Unknown system privacy tweak.");

                return ReadCurrentSnapshot(def);
            }

            public StateValue Apply(BatchStep step)
            {
                if (!ValidateParameters(step, out string error))
                    throw new BatchStepException("invalid-privacy-step", error);

                string tweakId = step.Parameters["tweakId"].GetString()!;
                string mode = step.Parameters["mode"].GetString()!;
                string desiredState = step.Parameters["desiredState"].GetString()!;
                var def = TuneCatalog.SystemPrivacyTweaks[tweakId];

                if (mode == "apply")
                {
                    foreach (var target in def.Targets)
                        _store.WriteHklmDword(target.SubKey, target.ValueName, target.TargetValue);
                    return ReadCurrentSnapshot(def);
                }

                if (!TuneCatalog.TryParseRestoreState(def, desiredState, out var restoreMap, out string parseError))
                    throw new BatchStepException("invalid-restore-state", parseError);

                foreach (var target in def.Targets)
                {
                    if (restoreMap.TryGetValue(target.ValueName, out uint? val) && val.HasValue)
                        _store.WriteHklmDword(target.SubKey, target.ValueName, val.Value);
                    else
                        _store.DeleteHklmValue(target.SubKey, target.ValueName);
                }

                return ReadCurrentSnapshot(def);
            }

            private StateValue ReadCurrentSnapshot(SystemPrivacyTweakDefinition def)
            {
                var pairs = new List<(string ValueName, uint? Value)>(def.Targets.Count);
                bool anyPresent = false;
                foreach (var target in def.Targets)
                {
                    uint? current = _store.ReadHklmDword(target.SubKey, target.ValueName);
                    if (current.HasValue)
                        anyPresent = true;
                    pairs.Add((target.ValueName, current));
                }

                return anyPresent
                    ? new StateValue.Text(TuneCatalog.SerializeDwordSnapshot(pairs))
                    : new StateValue.Missing();
            }
        }

        private sealed class ServiceStartupTypeHandler : IBatchActionHandler
        {
            private static readonly HashSet<string> AllowedRestoreStates = new(StringComparer.Ordinal)
            {
                "automatic",
                "automatic-delayed",
                "manual",
                "disabled"
            };

            private readonly IServiceStartupStore _store;

            public ServiceStartupTypeHandler(IServiceStartupStore store) => _store = store;

            public string ActionId => BatchActionAllowlist.ServiceStartupTypeActionId;

            public bool ValidateParameters(BatchStep step, out string error)
            {
                error = string.Empty;
                if (!step.Parameters.TryGetValue("serviceName", out var svcEl) || svcEl.ValueKind != JsonValueKind.String
                    || !step.Parameters.TryGetValue("mode", out var modeEl) || modeEl.ValueKind != JsonValueKind.String
                    || !step.Parameters.TryGetValue("desiredState", out var desiredEl) || desiredEl.ValueKind != JsonValueKind.String)
                {
                    error = "Missing services.startup-type.set parameters.";
                    return false;
                }

                string serviceName = svcEl.GetString() ?? string.Empty;
                string mode = modeEl.GetString() ?? string.Empty;
                string desiredState = desiredEl.GetString() ?? string.Empty;

                if (HardcodedRedList.IsCriticalService(serviceName)
                    || !HardcodedRedList.ValidateTarget(RedListTargetKind.Service, serviceName).IsAllowed)
                {
                    error = "Service is protected by HardcodedRedList.";
                    return false;
                }

                if (!TuneCatalog.IsCuratedSafeService(serviceName))
                {
                    error = "Service is not in the curated safe services catalog.";
                    return false;
                }

                if (!string.Equals(step.TargetId, serviceName, StringComparison.Ordinal))
                {
                    error = "TargetId does not match serviceName.";
                    return false;
                }

                if (mode == "apply")
                {
                    if (!string.Equals(desiredState, "manual", StringComparison.Ordinal))
                    {
                        error = "Apply mode permits 'manual' only, never 'disabled'.";
                        return false;
                    }
                    return true;
                }

                if (mode == "restore")
                {
                    if (!AllowedRestoreStates.Contains(desiredState))
                    {
                        error = "Restore state is outside the closed service startup enum.";
                        return false;
                    }
                    return true;
                }

                error = "Unsupported service startup mode.";
                return false;
            }

            public StateValue CaptureBefore(BatchStep step)
            {
                if (!ValidateParameters(step, out string error))
                    throw new BatchStepException("service-rejected", error);

                string serviceName = step.Parameters["serviceName"].GetString()!;
                string? current = _store.ReadStartupState(serviceName);
                return string.IsNullOrWhiteSpace(current)
                    ? new StateValue.Missing()
                    : new StateValue.Text(current);
            }

            public StateValue Apply(BatchStep step)
            {
                if (!ValidateParameters(step, out string error))
                    throw new BatchStepException("service-rejected", error);

                string serviceName = step.Parameters["serviceName"].GetString()!;
                string mode = step.Parameters["mode"].GetString()!;
                string desiredState = step.Parameters["desiredState"].GetString()!;

                if (mode == "apply" && !string.Equals(desiredState, "manual", StringComparison.Ordinal))
                    throw new BatchStepException("service-disabled-forbidden", "Only 'manual' startup type is permitted on apply.");

                string? existing = _store.ReadStartupState(serviceName);
                if (existing == null)
                    throw new BatchStepException("service-not-found", $"Service '{serviceName}' was not found on this system.");

                _store.SetStartupState(serviceName, desiredState);
                return new StateValue.Text(desiredState);
            }
        }

        private sealed class WindowsRegistryPrivacyTweakStore : IPrivacyTweakRegistryStore
        {
            public uint? ReadHklmDword(string subKey, string valueName)
            {
                using var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = hklm64.OpenSubKey(subKey, writable: false);
                object? val = key?.GetValue(valueName);
                return val switch
                {
                    int i => unchecked((uint)i),
                    uint u => u,
                    _ => null
                };
            }

            public void WriteHklmDword(string subKey, string valueName, uint value)
            {
                using var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = hklm64.CreateSubKey(subKey, writable: true)
                    ?? throw new BatchStepException("registry-open-failed", $"Failed to open HKLM\\{subKey}.");
                key.SetValue(valueName, unchecked((int)value), RegistryValueKind.DWord);
            }

            public void DeleteHklmValue(string subKey, string valueName)
            {
                using var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = hklm64.OpenSubKey(subKey, writable: true);
                key?.DeleteValue(valueName, throwOnMissingValue: false);
            }
        }

        private sealed class WindowsScmServiceStartupStore : IServiceStartupStore
        {
            private const uint ScManagerConnect = 0x0001;
            private const uint ServiceQueryConfig = 0x0001;
            private const uint ServiceChangeConfig = 0x0002;
            private const uint ServiceNoChange = 0xFFFFFFFF;
            private const uint ServiceAutoStart = 2;
            private const uint ServiceDemandStart = 3;
            private const uint ServiceDisabled = 4;
            private const uint ServiceConfigDelayedAutoStartInfo = 3;
            private const int ErrorServiceDoesNotExist = 1060;

            public string? ReadStartupState(string serviceName)
            {
                IntPtr scm = OpenSCManagerW(null, null, ScManagerConnect);
                if (scm == IntPtr.Zero)
                    throw new BatchStepException("scm-open-failed", "Failed to open Service Control Manager.");

                try
                {
                    IntPtr svc = OpenServiceW(scm, serviceName, ServiceQueryConfig);
                    if (svc == IntPtr.Zero)
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err == ErrorServiceDoesNotExist)
                            return null;
                        throw new BatchStepException("service-open-failed", $"Unable to open service '{serviceName}' (Win32 {err}).");
                    }

                    try
                    {
                        QueryServiceConfigW(svc, IntPtr.Zero, 0, out int bytesNeeded);
                        if (bytesNeeded <= 0)
                            throw new BatchStepException("service-query-failed", $"Unable to query config size for '{serviceName}'.");

                        IntPtr buf = Marshal.AllocHGlobal(bytesNeeded);
                        try
                        {
                            if (!QueryServiceConfigW(svc, buf, bytesNeeded, out _))
                                throw new BatchStepException("service-query-failed", $"Unable to query config for '{serviceName}'.");

                            uint startType = unchecked((uint)Marshal.ReadInt32(buf, 4));
                            if (startType == ServiceDemandStart)
                                return "manual";
                            if (startType == ServiceDisabled)
                                return "disabled";
                            if (startType == ServiceAutoStart)
                            {
                                bool delayed = ReadDelayedAutoStart(svc);
                                return delayed ? "automatic-delayed" : "automatic";
                            }
                            return "manual";
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(buf);
                        }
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

            public void SetStartupState(string serviceName, string desiredState)
            {
                uint startType = desiredState switch
                {
                    "manual" => ServiceDemandStart,
                    "automatic" or "automatic-delayed" => ServiceAutoStart,
                    "disabled" => ServiceDisabled,
                    _ => throw new BatchStepException("invalid-start-type", "Unsupported service startup type.")
                };

                IntPtr scm = OpenSCManagerW(null, null, ScManagerConnect);
                if (scm == IntPtr.Zero)
                    throw new BatchStepException("scm-open-failed", "Failed to open Service Control Manager.");

                try
                {
                    IntPtr svc = OpenServiceW(scm, serviceName, ServiceChangeConfig | ServiceQueryConfig);
                    if (svc == IntPtr.Zero)
                    {
                        int err = Marshal.GetLastWin32Error();
                        throw new BatchStepException("service-open-failed", $"Unable to open service '{serviceName}' for modification (Win32 {err}).");
                    }

                    try
                    {
                        if (!ChangeServiceConfigW(
                                svc,
                                ServiceNoChange,
                                startType,
                                ServiceNoChange,
                                null,
                                null,
                                IntPtr.Zero,
                                null,
                                null,
                                null,
                                null))
                        {
                            int err = Marshal.GetLastWin32Error();
                            throw new BatchStepException("service-change-failed", $"Failed to update startup type for '{serviceName}' (Win32 {err}).");
                        }

                        if (startType == ServiceAutoStart)
                        {
                            int delayedFlag = desiredState == "automatic-delayed" ? 1 : 0;
                            IntPtr infoPtr = Marshal.AllocHGlobal(sizeof(int));
                            try
                            {
                                Marshal.WriteInt32(infoPtr, delayedFlag);
                                ChangeServiceConfig2W(svc, ServiceConfigDelayedAutoStartInfo, infoPtr);
                            }
                            finally
                            {
                                Marshal.FreeHGlobal(infoPtr);
                            }
                        }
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

            private static bool ReadDelayedAutoStart(IntPtr svc)
            {
                IntPtr infoPtr = Marshal.AllocHGlobal(sizeof(int));
                try
                {
                    if (QueryServiceConfig2W(svc, ServiceConfigDelayedAutoStartInfo, infoPtr, sizeof(int), out _))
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

            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool ChangeServiceConfigW(
                IntPtr hService,
                uint dwServiceType,
                uint dwStartType,
                uint dwErrorControl,
                string? lpBinaryPathName,
                string? lpLoadOrderGroup,
                IntPtr lpdwTagId,
                string? lpDependencies,
                string? lpServiceStartName,
                string? lpPassword,
                string? lpDisplayName);

            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool ChangeServiceConfig2W(IntPtr hService, uint dwInfoLevel, IntPtr lpInfo);

            [DllImport("advapi32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool CloseServiceHandle(IntPtr hSCObject);
        }
    }
}
