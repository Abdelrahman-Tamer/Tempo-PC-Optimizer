using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;

namespace Tempo.Services.Optimization.Cleaner
{
    /// <summary>DISM seam: fixed System32 path, fixed arguments, no
    /// /ResetBase ever, output captured, never killed on timeout by
    /// the launcher (the batch timeout only stops waiting).</summary>
    public interface IDismRunner
    {
        (int ExitCode, string Output) Run(string mode);
    }

    public sealed class WindowsDismRunner : IDismRunner
    {
        public static string DismPath => Path.Combine(
            Environment.SystemDirectory, "dism.exe");

        public static string ArgumentsFor(string mode) => mode switch
        {
            "analyze" => "/Online /Cleanup-Image /AnalyzeComponentStore",
            "cleanup" => "/Online /Cleanup-Image /StartComponentCleanup",
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };

        public (int ExitCode, string Output) Run(string mode)
        {
            var start = new ProcessStartInfo
            {
                FileName = DismPath,
                Arguments = ArgumentsFor(mode),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var process = Process.Start(start)
                ?? throw new InvalidOperationException(
                    "DISM could not be started.");
            // Drain both pipes concurrently: reading stdout to EOF
            // first deadlocks when DISM fills the stderr pipe buffer.
            var errorTask = process.StandardError.ReadToEndAsync();
            var outputTask = process.StandardOutput.ReadToEndAsync();
            process.WaitForExit();
            string output = outputTask.GetAwaiter().GetResult();
            string error = errorTask.GetAwaiter().GetResult();
            return (process.ExitCode,
                (output + error).Trim());
        }
    }

    /// <summary>
    /// The two Slice 4 production batch actions approved by the user
    /// 2026-12-19, and no others. Roots derive from the closed enum;
    /// a plan never carries a path. No service is stopped, no restore
    /// point is requested for cache deletion (System Restore cannot
    /// bring temp files back), entries are documentation-only.
    /// </summary>
    public static class CleanerBatchHandlers
    {
        public const string SystemPurgeActionId =
            "clean.system-category.purge";
        public const string DismActionId = "clean.dism.component-cleanup";

        public static IReadOnlyList<IBatchActionHandler> Create(
            string? rootOverride = null,
            IRebootPendingProbe? rebootProbe = null,
            IDismRunner? dism = null,
            Func<DateTimeOffset>? clock = null)
            => new IBatchActionHandler[]
            {
                new SystemPurgeHandler(rootOverride, rebootProbe, clock),
                new DismHandler(dism)
            };

        internal static bool TryGetString(BatchStep step, string name,
            out string value)
        {
            value = string.Empty;
            if (!step.Parameters.TryGetValue(name, out var element)
                || element.ValueKind != JsonValueKind.String)
                return false;
            value = element.GetString() ?? string.Empty;
            return value.Length > 0;
        }

        internal static bool TryGetInt(BatchStep step, string name,
            out int value)
        {
            value = 0;
            return step.Parameters.TryGetValue(name, out var element)
                   && element.ValueKind == JsonValueKind.Number
                   && element.TryGetInt32(out value);
        }
    }

    internal sealed class SystemPurgeHandler : IBatchActionHandler
    {
        private readonly string? _rootOverride;
        private readonly IRebootPendingProbe _rebootProbe;
        private readonly Func<DateTimeOffset> _clock;

        internal SystemPurgeHandler(string? rootOverride,
            IRebootPendingProbe? rebootProbe,
            Func<DateTimeOffset>? clock)
        {
            _rootOverride = rootOverride;
            _rebootProbe = rebootProbe ?? new WindowsRebootPendingProbe();
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
        }

        public string ActionId => CleanerBatchHandlers.SystemPurgeActionId;

        private string WindowsDir => _rootOverride != null
            ? Path.Combine(_rootOverride, "Windows")
            : Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        private string ProgramDataDir => _rootOverride != null
            ? Path.Combine(_rootOverride, "ProgramData")
            : Environment.GetFolderPath(
                Environment.SpecialFolder.CommonApplicationData);

        private bool TryParse(BatchStep step, out CleanerCategoryId id,
            out int cutoffHours, out DateTimeOffset scannedAt,
            out string error)
        {
            id = default;
            cutoffHours = 0;
            scannedAt = default;
            error = string.Empty;
            if (step.Parameters.Count != 3
                || !CleanerBatchHandlers.TryGetString(step, "category",
                    out string wire)
                || !CleanerCatalog.TryParseSystemCategory(wire, out id)
                || !CleanerBatchHandlers.TryGetInt(step, "cutoffHours",
                    out cutoffHours)
                || cutoffHours < 24 || cutoffHours > 720
                || !CleanerBatchHandlers.TryGetString(step, "scannedAtUtc",
                    out string scannedText)
                || !DateTimeOffset.TryParse(scannedText,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out scannedAt))
            {
                error = "Invalid system purge parameters.";
                return false;
            }
            if (step.TargetId != "clean:" + wire)
            {
                error = "System purge target does not match category.";
                return false;
            }
            if (scannedAt > _clock().AddMinutes(5)
                || scannedAt < _clock().AddDays(-1))
            {
                error = "Scan fingerprint is stale or in the future.";
                return false;
            }
            return true;
        }

        public bool ValidateParameters(BatchStep step, out string error)
        {
            if (!TryParse(step, out var id, out _, out _, out error))
                return false;
            if (id == CleanerCategoryId.SystemUpdateDownload
                && _rebootProbe.IsRebootPending())
            {
                error = "Reboot pending: update download cache is left alone.";
                return false;
            }
            return true;
        }

        private IReadOnlyList<string> RootsFor(CleanerCategoryId id)
        {
            foreach (var (candidate, _, roots) in
                     CleanerCatalog.SystemCategories(WindowsDir,
                         ProgramDataDir))
            {
                if (candidate == id) return roots;
            }
            throw new InvalidOperationException("Unknown system category.");
        }

        public StateValue CaptureBefore(BatchStep step)
        {
            if (!TryParse(step, out _, out _, out _, out string error))
                throw new BatchStepException("invalid-parameters", error);
            // The dry-run fingerprint (scannedAtUtc + cutoff) is the
            // safety contract, not an exact recount: files that vanish
            // or lock between scan and UAC must not fail the batch.
            // Apply re-verifies every file at delete time.
            return step.ExpectedBefore;
        }

        public StateValue Apply(BatchStep step)
        {
            if (!TryParse(step, out var id, out int cutoff,
                    out var scannedAt, out string error))
                throw new BatchStepException("invalid-parameters", error);
            if (id == CleanerCategoryId.SystemUpdateDownload
                && _rebootProbe.IsRebootPending())
            {
                throw new BatchStepException("reboot-pending",
                    "Reboot pending: update download cache is left alone.");
            }
            long deleted = 0, bytes = 0, skipped = 0;
            var files = new List<(FileInfo File, string Root)>();
            foreach (var item in CleanerFileRules.Enumerate(
                         RootsFor(id), cutoff, scannedAt,
                         _clock(), default))
                files.Add(item);
            foreach (var (file, root) in files)
            {
                // Re-verify at delete time: fingerprint times, cutoff,
                // reparse on every component.
                var fresh = new FileInfo(file.FullName);
                if (!fresh.Exists
                    || !CleanerFileRules.IsEligible(fresh, root, cutoff,
                        scannedAt, _clock()))
                {
                    skipped++;
                    continue;
                }
                try
                {
                    long length = fresh.Length;
                    fresh.Delete();
                    deleted++;
                    bytes += length;
                }
                catch (Exception ex) when (ex is IOException
                    or UnauthorizedAccessException)
                {
                    skipped++; // locked files are skipped honestly
                }
            }
            return new StateValue.Text(
                deleted + ":" + bytes + ":" + skipped);
        }
    }

    internal sealed class DismHandler : IBatchActionHandler
    {
        private readonly IDismRunner _dism;

        internal DismHandler(IDismRunner? dism)
            => _dism = dism ?? new WindowsDismRunner();

        public string ActionId => CleanerBatchHandlers.DismActionId;

        private static bool TryParse(BatchStep step, out string mode,
            out string error)
        {
            mode = string.Empty;
            error = string.Empty;
            if (step.Parameters.Count != 1
                || !CleanerBatchHandlers.TryGetString(step, "mode",
                    out mode)
                || (mode != "analyze" && mode != "cleanup")
                || step.TargetId != "clean:dism-" + mode)
            {
                error = "Invalid DISM parameters.";
                return false;
            }
            return true;
        }

        public bool ValidateParameters(BatchStep step, out string error)
            => TryParse(step, out _, out error);

        public StateValue CaptureBefore(BatchStep step)
            => new StateValue.Missing();

        public StateValue Apply(BatchStep step)
        {
            if (!TryParse(step, out string mode, out string error))
                throw new BatchStepException("invalid-parameters", error);
            var (exitCode, output) = _dism.Run(mode);
            string summary = output.Length > 500
                ? output.Substring(output.Length - 500)
                : output;
            if (exitCode != 0 && exitCode != 3010)
            {
                throw new BatchStepException("dism-failed",
                    "DISM " + mode + " exited " + exitCode + ": " + summary);
            }
            // 3010 = success, reboot required; reported honestly.
            return new StateValue.Text(exitCode + ":" + summary);
        }
    }
}
