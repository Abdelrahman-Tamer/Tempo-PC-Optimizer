using System;
using System.Collections.Generic;

namespace Tempo.Services.Optimization.Cleaner
{
    /// <summary>Closed cleaner categories. Adding one is a code change
    /// plus advisor review; there is no free-form path category.</summary>
    public enum CleanerCategoryId
    {
        UserTemp,
        BrowserCacheChrome,
        BrowserCacheEdge,
        BrowserCacheBrave,
        BrowserCacheFirefox,
        ThumbnailCache,
        RecycleBin,
        CookiesHistoryChrome,
        CookiesHistoryEdge,
        CookiesHistoryBrave,
        CookiesHistoryFirefox,
        PrivacyRegistry,
        RecentJumpLists,
        SystemWindowsTemp,
        SystemUpdateDownload,
        SystemCbsLogs,
        SystemMinidump,
        DismComponentCleanup,
        DevNpmCache,
        DevPipCache,
        DevNuGetHttpCache
    }

    public enum CleanerScope { User, System }

    public enum CleanerSkipReason
    {
        None,
        BrowserRunning,
        RebootPending,
        ToolRunning,
        SourceError,
        TimedOut
    }

    /// <summary>One category definition: roots are derived in code from
    /// known folders, never supplied by the UI or a batch plan.</summary>
    public sealed record CleanerCategory(
        CleanerCategoryId Id,
        string TitleKey,
        CleanerScope Scope,
        bool DefaultSelected,
        bool IsOptIn,
        int CutoffHours,
        bool IsReversible,
        IReadOnlyList<string> Roots,
        string? BrowserKey = null,
        bool IsFileCategory = true);

    public sealed record CleanerCategoryPreview(
        CleanerCategory Category,
        long FileCount,
        long LogicalBytes,
        long LockedOrSkipped,
        bool IsPartial,
        CleanerSkipReason SkipReason,
        string? Error,
        IReadOnlyList<string> SampleNames)
    {
        public bool CanExecute => SkipReason == CleanerSkipReason.None;
    }

    /// <summary>Dry-run contract: execution may delete only files that
    /// existed at ScannedAtUtc (creation and last-write at or before it)
    /// and still pass cutoff and reparse checks at delete time. A file
    /// created after the scan is never deleted in this round.</summary>
    public sealed record CleanerPreview(
        DateTimeOffset ScannedAtUtc,
        IReadOnlyList<CleanerCategoryPreview> Categories)
    {
        public long TotalFiles
        {
            get { long n = 0; foreach (var c in Categories) n += c.FileCount; return n; }
        }
        public long TotalBytes
        {
            get { long n = 0; foreach (var c in Categories) n += c.LogicalBytes; return n; }
        }
    }

    public sealed record CleanerCategoryResult(
        CleanerCategoryId CategoryId,
        long DeletedFiles,
        long DeletedLogicalBytes,
        long SkippedFiles,
        string? Error = null);

    public enum CleanerApplyStatus
    {
        Applied,
        PartiallyApplied,
        Cancelled,
        Rejected,
        Failed,
        UnknownOutcome
    }

    public sealed record CleanerApplyResult(
        CleanerApplyStatus Status,
        Guid? TransactionId,
        IReadOnlyList<CleanerCategoryResult> Categories,
        string? Error = null,
        bool PortableWarning = false);

    /// <summary>Running-browser probe. Matching is by executable path,
    /// never by process name alone, and browsers are never killed.</summary>
    public interface IBrowserProcessProbe
    {
        bool IsRunning(string browserKey);
    }

    /// <summary>Dev-cache guard: a related build tool running means
    /// the whole category is skipped, never cleaned mid-build.</summary>
    public interface IDevToolProcessProbe
    {
        bool IsRunning(CleanerCategoryId category);
    }

    public sealed class WindowsDevToolProcessProbe
        : IDevToolProcessProbe
    {
        public bool IsRunning(CleanerCategoryId category)
        {
            string[] names = category switch
            {
                CleanerCategoryId.DevNpmCache =>
                    new[] { "node", "npm" },
                CleanerCategoryId.DevPipCache =>
                    new[] { "python", "python3", "pip" },
                CleanerCategoryId.DevNuGetHttpCache =>
                    new[] { "dotnet", "msbuild" },
                _ => Array.Empty<string>()
            };
            foreach (string name in names)
            {
                System.Diagnostics.Process[] processes;
                try
                {
                    processes = System.Diagnostics.Process
                        .GetProcessesByName(name);
                }
                catch (Exception ex)
                    when (ex is not OutOfMemoryException)
                {
                    return true; // fail closed
                }
                foreach (var process in processes) process.Dispose();
                if (processes.Length > 0) return true;
            }
            return false;
        }
    }

    public interface IRecycleBinAdapter
    {
        (long Items, long Bytes) Query();
        (long Items, long Bytes) Empty();
    }

    /// <summary>Reboot-pending indicators that block Windows Update
    /// download-cache cleanup. No service is ever stopped.</summary>
    public interface IRebootPendingProbe
    {
        bool IsRebootPending();
    }

    public sealed class WindowsRebootPendingProbe : IRebootPendingProbe
    {
        public bool IsRebootPending()
        {
            try
            {
                using var cbs = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending");
                if (cbs != null) return true;
                using var wu = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
                if (wu != null) return true;
                using var session = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Control\Session Manager");
                return session?.GetValue("PendingFileRenameOperations") != null;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException
                or UnauthorizedAccessException or System.IO.IOException)
            {
                return true; // fail closed
            }
        }
    }
}
