using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Tempo.Models;
using Tempo.Services.Elevation;

namespace Tempo.Services
{
    public class CleanupResult
    {
        public bool Success { get; set; }
        public string ActionName { get; set; } = string.Empty;
        public long ReclaimedBytes { get; set; }
        public double ReclaimedMb => Math.Round(ReclaimedBytes / (1024.0 * 1024.0), 2);
        public int DeletedFilesCount { get; set; }
        public int SkippedFilesCount { get; set; }
        public string Message { get; set; } = string.Empty;
        public string? Warning { get; set; }

        /// <summary>
        /// Honest result construction (P2 #22): Success is claimed only
        /// when at least one operation was actually performed. A scan
        /// that found nothing to do, or a flush with no targets, is
        /// reported as not-success with an explanatory message instead
        /// of a green checkmark for work that never happened.
        /// </summary>
        internal static CleanupResult FromOperations(
            string actionName, int operationsPerformed,
            long reclaimedBytes, int deletedFiles, int skippedFiles,
            string message, string? warning = null)
            => new CleanupResult
            {
                ActionName = actionName,
                Success = operationsPerformed > 0,
                ReclaimedBytes = reclaimedBytes,
                DeletedFilesCount = deletedFiles,
                SkippedFilesCount = skippedFiles,
                Message = message,
                Warning = warning
            };
    }

    public class RecycleBinInfo
    {
        public long ItemCount { get; set; }
        public long TotalSizeBytes { get; set; }
        public double TotalSizeMb => Math.Round(TotalSizeBytes / (1024.0 * 1024.0), 2);
    }

    public class CleanupService
    {
        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool EmptyWorkingSet(IntPtr hProcess);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);


        /// <summary>Top N items by size, actually sorted descending
        /// (P2 #22). The old Turbo RAM loop trimmed the first 10
        /// processes enumeration happened to return while claiming
        /// "top 10".</summary>
        internal static List<T> TopBySizeDescending<T>(
            IEnumerable<T> items, Func<T, long> size, int count = 10)
            => items.OrderByDescending(size).Take(count).ToList();

        /// <summary>
        /// Freed-memory attribution (P2 #22): available RAM can rise
        /// for unrelated reasons while trimming, so credit at most the
        /// working-set total actually trimmed, and never a negative.
        /// </summary>
        internal static long AttributableFreedBytes(
            long availBefore, long availAfter, long trimmedWorkingSetBytes)
            => Math.Min(Math.Max(0, availAfter - availBefore),
                        Math.Max(0, trimmedWorkingSetBytes));

        /// <summary>
        /// Drive action whose label matches the defrag.exe command
        /// actually executed (P2 #22): HDD runs traditional defrag
        /// (/D) and is labeled Defrag; SSD runs retrim (/L) and is
        /// labeled Retrim. Unknown media gets no action at all. The
        /// old code labeled HDD "Defrag" but always ran /L (retrim),
        /// which does nothing useful on a spinning disk.
        /// </summary>
        internal static (string Label, string DefragArgument) DriveActionFor(string? mediaType)
        {
            if (string.Equals(mediaType, "HDD", StringComparison.OrdinalIgnoreCase))
                return ("Defrag", "/D");
            if (string.Equals(mediaType, "SSD", StringComparison.OrdinalIgnoreCase))
                return ("Retrim", "/L");
            return ("", "");
        }

        // defrag /D on a large HDD legitimately takes far longer than
        // an SSD retrim; the watchdog must reflect the executed action.
        internal static int DriveActionTimeoutMs(string? mediaType)
            => string.Equals(mediaType, "HDD", StringComparison.OrdinalIgnoreCase)
                ? 60 * 60 * 1000
                : 120 * 1000;

        public static bool IsSafePath(string path)
            => IsSafePath(path, includeSensitiveSystemLocations: false);

        /// <summary>
        /// Allowlist guard (P0 #2/#3): a path is deletable only when it sits
        /// strictly under a known Temp/Cache root. Sensitive system locations
        /// (Prefetch, Windows Update download cache, CBS logs, Minidump, WER)
        /// are allowed only when the caller explicitly opted in. Anything else
        /// (work folders, UNC shares, drive roots, personal folders) is refused.
        /// </summary>
        public static bool IsSafePath(string path, bool includeSensitiveSystemLocations)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                string trimmed = path.Trim();
                // UNC paths are never cleanup targets.
                if (trimmed.StartsWith(@"\\", StringComparison.Ordinal)) return false;

                string fullPath = Path.GetFullPath(trimmed).TrimEnd('\\', '/');

                // A reparse point (symlink/junction) itself is never deleted.
                if (File.Exists(fullPath) || Directory.Exists(fullPath))
                {
                    var attr = File.GetAttributes(fullPath);
                    if ((attr & FileAttributes.ReparsePoint) != 0)
                        return false;
                }

                // ReadyBoot inside Prefetch is never deletable, even with opt-in.
                if (fullPath.IndexOf(@"\Prefetch\ReadyBoot", StringComparison.OrdinalIgnoreCase) >= 0)
                    return false;

                // Source/project files and VCS segments stay protected even in Temp.
                string ext = Path.GetExtension(fullPath);
                var forbiddenExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    ".cs", ".xaml", ".csproj", ".sln", ".config", ".cpp", ".h", ".py", ".java", ".go", ".rs"
                };
                if (forbiddenExts.Contains(ext)) return false;

                var segments = fullPath.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var segment in segments)
                {
                    if (segment.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                        segment.Equals(".vs", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }

                foreach (string root in GetAllowedCleanupRoots(includeSensitiveSystemLocations))
                {
                    string cleanRoot = root.TrimEnd('\\', '/');
                    // Strictly below an allowlisted root; the root itself stays.
                    if (fullPath.StartsWith(cleanRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                        fullPath.StartsWith(cleanRoot + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
            {
                return false;
            }
        }

        /// <summary>
        /// A TEMP/TMP value is trusted only when it points at (or under) the
        /// expected per-user Temp folder or the Windows Temp folder. Redirected
        /// values (work folders, UNC shares) are rejected, never followed.
        /// </summary>
        internal static bool IsExpectedTempRoot(string? candidate, string localAppData, string windowsDir)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return false;
            string trimmed = candidate.Trim();
            if (trimmed.StartsWith(@"\\", StringComparison.Ordinal)) return false;
            try
            {
                string full = Path.GetFullPath(trimmed).TrimEnd('\\', '/');
                string userTemp = Path.Combine(localAppData, "Temp").TrimEnd('\\', '/');
                string windowsTemp = Path.Combine(windowsDir, "Temp").TrimEnd('\\', '/');
                return full.Equals(userTemp, StringComparison.OrdinalIgnoreCase) ||
                       full.StartsWith(userTemp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                       full.Equals(windowsTemp, StringComparison.OrdinalIgnoreCase) ||
                       full.StartsWith(windowsTemp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
            {
                return false;
            }
        }

        private static readonly Lazy<List<string>> DefaultCleanupRoots =
            new Lazy<List<string>>(() => BuildAllowedCleanupRoots(includeSensitiveSystemLocations: false));
        private static readonly Lazy<List<string>> SensitiveCleanupRoots =
            new Lazy<List<string>>(() => BuildAllowedCleanupRoots(includeSensitiveSystemLocations: true));

        private static List<string> GetAllowedCleanupRoots(bool includeSensitiveSystemLocations)
            => includeSensitiveSystemLocations ? SensitiveCleanupRoots.Value : DefaultCleanupRoots.Value;

        private static List<string> BuildAllowedCleanupRoots(bool includeSensitiveSystemLocations)
        {
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                roots.Add(Path.Combine(localAppData, "Temp"));
                roots.Add(Path.Combine(localAppData, "CrashDumps"));
                roots.Add(Path.Combine(localAppData, "D3DSCache"));
                roots.Add(Path.Combine(localAppData, "NVIDIA", "DXCache"));
                roots.Add(Path.Combine(localAppData, "AMD", "DxCache"));
                roots.Add(Path.Combine(localAppData, "Intel", "ShaderCache"));
                roots.Add(Path.Combine(localAppData, "npm-cache"));
                roots.Add(Path.Combine(localAppData, "pip", "cache"));
                roots.Add(Path.Combine(localAppData, "NuGet", "v3-cache"));
            }
            // Browser caches: the exact cache directories only, never the
            // whole profile (bookmarks, sessions, passwords stay out).
            foreach (string cacheDir in GetBrowserCacheDirectories())
            {
                roots.Add(cacheDir);
            }
            if (!string.IsNullOrWhiteSpace(winDir))
            {
                roots.Add(Path.Combine(winDir, "Temp"));
            }

            // Environment Temp values join the allowlist only when expected.
            foreach (string? candidate in new[]
            {
                Path.GetTempPath(),
                Environment.GetEnvironmentVariable("TEMP"),
                Environment.GetEnvironmentVariable("TMP")
            })
            {
                if (IsExpectedTempRoot(candidate, localAppData, winDir))
                    roots.Add(Path.GetFullPath(candidate!));
            }

            if (includeSensitiveSystemLocations)
            {
                foreach (string dir in GetSensitiveSystemDirectories())
                    roots.Add(dir);
            }

            return new List<string>(roots);
        }

        /// <summary>
        /// True when any ancestor directory of the path is a reparse point
        /// (junction/symlink). Checked immediately before deletion so a
        /// junction swapped in after enumeration cannot redirect the delete
        /// outside the allowlist (P1 #7).
        /// </summary>
        internal static bool HasReparseAncestor(string path)
        {
            try
            {
                var dir = new DirectoryInfo(Path.GetFullPath(path)).Parent;
                while (dir != null)
                {
                    if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                        return true;
                    dir = dir.Parent;
                }
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
            {
                return true; // fail closed
            }
        }

        internal static bool TryDeleteFileSafely(FileInfo file, bool includeSensitiveSystemLocations = false)
        {
            try
            {
                if (!IsSafePath(file.FullName, includeSensitiveSystemLocations))
                    return false;
                if (HasReparseAncestor(file.FullName))
                    return false;
                file.Delete();
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                return false;
            }
        }

        public static IEnumerable<FileInfo> SafeEnumerateFiles(DirectoryInfo rootDir, bool apply24HourCutoff = false)
        {
            if (!rootDir.Exists) yield break;
            if (HasReparseAncestor(rootDir.FullName)) yield break;

            try
            {
                if ((rootDir.Attributes & FileAttributes.ReparsePoint) != 0)
                    yield break;
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
            {
                yield break;
            }

            var cutoff = DateTime.Now.AddHours(-24);
            var stack = new Stack<DirectoryInfo>();
            stack.Push(rootDir);

            while (stack.Count > 0)
            {
                var currentDir = stack.Pop();
                try
                {
                    if ((currentDir.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
                {
                    continue;
                }

                FileInfo[] files;
                try
                {
                    files = currentDir.GetFiles();
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
                {
                    continue;
                }

                foreach (var file in files)
                {
                    try
                    {
                        if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                            continue;

                        if (apply24HourCutoff)
                        {
                            if (file.LastWriteTime > cutoff)
                                continue;
                        }
                    }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
                    {
                        continue;
                    }

                    yield return file;
                }

                DirectoryInfo[] subDirs;
                try
                {
                    subDirs = currentDir.GetDirectories();
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
                {
                    continue;
                }

                foreach (var sub in subDirs)
                {
                    try
                    {
                        if (sub.Name.Equals("ReadyBoot", StringComparison.OrdinalIgnoreCase))
                            continue;

                        if ((sub.Attributes & FileAttributes.ReparsePoint) == 0)
                        {
                            stack.Push(sub);
                        }
                    }
                    catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
                    {
                    }
                }
            }
        }

        public static void SafeDeleteEmptySubdirectories(DirectoryInfo dir)
        {
            try
            {
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return;
                foreach (var sub in dir.GetDirectories())
                {
                    try
                    {
                        if (sub.Name.Equals("ReadyBoot", StringComparison.OrdinalIgnoreCase))
                            continue;

                        if ((sub.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        SafeDeleteEmptySubdirectories(sub);
                        if (sub.GetFileSystemInfos().Length == 0 && IsSafePath(sub.FullName))
                        {
                            sub.Delete();
                        }
                    }
                    catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
            {
            }
        }

        private static bool GlobalMemoryStatusEx(MEMORYSTATUSEX lpBuffer) => NativeMethods.GlobalMemoryStatusEx(lpBuffer);

        // Win32 Shell Recycle Bin APIs
        [StructLayout(LayoutKind.Sequential)]
        private struct SHQUERYRBINFO
        {
            public int cbSize;
            public long i64Size;
            public long i64NumItems;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Auto)]
        private static extern int SHQueryRecycleBin(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

        [DllImport("shell32.dll", CharSet = CharSet.Auto)]
        private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

        private const uint SHERB_NOCONFIRMATION = 0x00000001;
        private const uint SHERB_NOPROGRESSUI   = 0x00000002;
        private const uint SHERB_NOSOUND        = 0x00000004;

        // Comprehensive Protected System & Shell Processes Whitelist (Never evict working set of these)
        public static readonly HashSet<string> ExcludedProcessNames = new(StringComparer.OrdinalIgnoreCase)
        {
            // 1. Core NT Kernel & Subsystems
            "System",
            "Idle",
            "Registry",
            "Secure System",
            "smss",
            "csrss",
            "wininit",
            "winlogon",
            "services",
            "lsass",
            "Memory Compression",

            // 2. Desktop Window Manager, Graphics & Audio
            "dwm",
            "fontdrvhost",
            "audiodg",

            // 3. Windows Shell & Core Experience
            "explorer",
            "svchost",
            "sihost",
            "taskhostw",
            "RuntimeBroker",
            "ApplicationFrameHost",
            "ShellExperienceHost",
            "StartMenuExperienceHost",
            "SearchHost",
            "SearchIndexer",
            "SearchApp",
            "StartMenu",
            "SystemSettings",
            "TextInputHost",
            "ctfmon",
            "conhost",
            "spoolsv",
            "wlanext",

            // 4. Windows Security & Antivirus
            "MsMpEng",
            "SecurityHealthService",
            "SecurityHealthSystray",
            "NisSrv",

            // 5. Host Application
            "Tempo"
        };

        private readonly string _logFilePath;

        public CleanupService()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string logDir = Path.Combine(appData, "Tempo", "logs");
            if (!Directory.Exists(logDir))
            {
                Directory.CreateDirectory(logDir);
            }
            _logFilePath = Path.Combine(logDir, "app.log");
        }

        private static readonly object _logLock = new();
        private const long MaxLogSizeBytes = 5 * 1024 * 1024; // 5 MB rotation threshold

        public void Log(string message, string level = "INFO")
        {
            try
            {
                lock (_logLock)
                {
                    var fi = new FileInfo(_logFilePath);
                    if (fi.Exists && fi.Length > MaxLogSizeBytes)
                    {
                        string oldLog = _logFilePath + ".old";
                        File.Move(_logFilePath, oldLog, overwrite: true);
                    }

                    string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}";
                    File.AppendAllText(_logFilePath, line + Environment.NewLine);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
            }
        }

        public CleanupResult TurboRamBoost()
        {
            var result = new CleanupResult { ActionName = "Turbo RAM Boost" };
            Log($"Starting Turbo RAM Boost (Protected list contains {ExcludedProcessNames.Count} system processes)...");

            var memBefore = new MEMORYSTATUSEX();
            GlobalMemoryStatusEx(memBefore);
            ulong availBefore = memBefore.ullAvailPhys;

            int processedCount = 0;
            int skippedCount = 0;

            // Identify active foreground process to avoid lag/stutter in the user's active window
            uint foregroundPid = 0;
            try
            {
                IntPtr fgWnd = GetForegroundWindow();
                if (fgWnd != IntPtr.Zero)
                {
                    GetWindowThreadProcessId(fgWnd, out foregroundPid);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log($"[Warning] Failed to identify foreground window: {ex.Message}");
            }

            long trimmedWorkingSetBytes = 0;
            Process[] processes = Array.Empty<Process>();
            try
            {
                processes = Process.GetProcesses();
                var candidates = new List<(Process Process, long WorkingSet)>();
                foreach (Process process in processes)
                {
                    try
                    {
                        string pName = process.ProcessName;
                        int pid = process.Id;

                        // Skip system kernel, protected processes (verified by
                        // expected system path + session, not name alone), the
                        // active foreground window, and Tempo itself.
                        string? exePath = null;
                        int sessionId = -1;
                        try { exePath = process.MainModule?.FileName; } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
                        try { sessionId = process.SessionId; } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
                        bool isProtected = ProcessIdentity.IsProtectedProcess(
                            pName, exePath, sessionId, ExcludedProcessNames,
                            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
                        if (pid <= 4 || pid == foregroundPid || isProtected)
                        {
                            skippedCount++;
                            continue;
                        }

                        // Smart threshold: Only trim non-system processes using significant memory (> 40 MB)
                        // Capping at top 10 processes avoids hard page-fault storms and guarantees lightning fast completion (<150ms)
                        long workingSet = 0;
                        try { workingSet = process.WorkingSet64; } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
                        if (workingSet < 40L * 1024 * 1024)
                        {
                            skippedCount++;
                            continue;
                        }

                        candidates.Add((process, workingSet));
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                    {
                        skippedCount++;
                    }
                }

                // Actually the top 10 by working set (P2 #22), sorted
                // descending before trimming — not the first 10 that
                // enumeration returned. Capping at 10 avoids hard
                // page-fault storms.
                foreach (var (process, workingSet) in
                         TopBySizeDescending(candidates, c => c.WorkingSet, count: 10))
                {
                    try
                    {
                        if (EmptyWorkingSet(process.Handle))
                        {
                            processedCount++;
                            trimmedWorkingSetBytes += workingSet;
                        }
                        else
                        {
                            skippedCount++;
                        }
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                    {
                        skippedCount++;
                    }
                }
            }
            finally
            {
                foreach (var p in processes)
                {
                    try { p.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
                }
            }

            var memAfter = new MEMORYSTATUSEX();
            GlobalMemoryStatusEx(memAfter);
            ulong availAfter = memAfter.ullAvailPhys;

            // Attribute only the available-memory rise up to what was
            // actually trimmed (P2 #22); unrelated rises are not ours.
            long freedBytes = AttributableFreedBytes(
                (long)availBefore, (long)availAfter, trimmedWorkingSetBytes);

            bool isAr = LocalizationManager.CurrentLanguage == "ar";
            result = CleanupResult.FromOperations(
                result.ActionName, processedCount, freedBytes,
                processedCount, skippedCount,
                processedCount > 0
                    ? (isAr
                        ? $"تم تسريع الذاكرة: تحرير \u200E{Math.Round(freedBytes / (1024.0 * 1024.0), 2):F1} MB\u200E من {processedCount} عملية"
                        : $"RAM Boosted: \u200E{Math.Round(freedBytes / (1024.0 * 1024.0), 2):F1} MB\u200E freed from {processedCount} processes")
                    : (isAr
                        ? "لا توجد عمليات مؤهلة لتحرير الذاكرة منها"
                        : "No eligible processes to trim"));
            Log($"Turbo RAM Boost completed: Reclaimed {result.ReclaimedMb:F1} MB across {processedCount} processes.");

            return result;
        }

        public static List<string> GetUserTemporaryDirectories()
        {
            var list = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

            // Only expected Temp roots are trusted; a redirected TEMP/TMP
            // pointing at a work folder or UNC share is ignored (P0 #2).
            foreach (string? candidate in new[]
            {
                Path.GetTempPath(),
                Environment.GetEnvironmentVariable("TEMP"),
                Environment.GetEnvironmentVariable("TMP")
            })
            {
                if (IsExpectedTempRoot(candidate, localAppData, winDir))
                    list.Add(Path.GetFullPath(candidate!));
            }
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                list.Add(Path.Combine(localAppData, "Temp"));
                list.Add(Path.Combine(localAppData, "CrashDumps"));
                list.Add(Path.Combine(localAppData, "D3DSCache"));
                list.Add(Path.Combine(localAppData, "NVIDIA", "DXCache"));
                list.Add(Path.Combine(localAppData, "AMD", "DxCache"));
                list.Add(Path.Combine(localAppData, "Intel", "ShaderCache"));
            }

            return new List<string>(list);
        }

        /// <summary>Default system scope: Windows Temp only.</summary>
        public static List<string> GetSystemTemporaryDirectories()
        {
            var list = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(winDir))
            {
                list.Add(Path.Combine(winDir, "Temp"));
            }
            return new List<string>(list);
        }

        /// <summary>
        /// Sensitive system locations (P0 #3). Never part of default Quick
        /// Clean; cleaned only behind explicit user opt-in + confirmation.
        /// </summary>
        public static List<string> GetSensitiveSystemDirectories()
        {
            var list = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(winDir))
            {
                list.Add(Path.Combine(winDir, "Prefetch"));
                list.Add(Path.Combine(winDir, "SoftwareDistribution", "Download"));
                list.Add(Path.Combine(winDir, "Logs", "CBS"));
                list.Add(Path.Combine(winDir, "Minidump"));
            }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                list.Add(Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportArchive"));
                list.Add(Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportQueue"));
                list.Add(Path.Combine(localAppData, "Microsoft", "Windows", "WER", "Temp"));
            }

            string commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (!string.IsNullOrWhiteSpace(commonAppData))
            {
                list.Add(Path.Combine(commonAppData, "Microsoft", "Windows", "WER", "ReportArchive"));
                list.Add(Path.Combine(commonAppData, "Microsoft", "Windows", "WER", "ReportQueue"));
                list.Add(Path.Combine(commonAppData, "Microsoft", "Windows", "WER", "Temp"));
            }

            return new List<string>(list);
        }

        public static List<string> GetQuickCleanDirectories(bool includeSensitiveSystemLocations = false)
        {
            var set = new HashSet<string>(GetUserTemporaryDirectories(), StringComparer.OrdinalIgnoreCase);
            foreach (var d in GetSystemTemporaryDirectories())
            {
                set.Add(d);
            }
            if (includeSensitiveSystemLocations)
            {
                foreach (var d in GetSensitiveSystemDirectories())
                {
                    set.Add(d);
                }
            }
            return new List<string>(set);
        }

        public static List<string> GetAllTemporaryDirectories()
            => GetQuickCleanDirectories(includeSensitiveSystemLocations: false);

        public static void CleanDirectoriesInternal(
            IEnumerable<string> directories,
            ref long totalFreedBytes,
            ref int deletedFiles,
            ref int skippedFiles,
            bool includeSensitiveSystemLocations = false)
        {
            foreach (var dirPath in directories)
            {
                if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath))
                    continue;
                if (HasReparseAncestor(dirPath))
                    continue;

                DirectoryInfo dirInfo = new DirectoryInfo(dirPath);

                foreach (FileInfo file in SafeEnumerateFiles(dirInfo, apply24HourCutoff: true))
                {
                    long size;
                    try { size = file.Length; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                    {
                        skippedFiles++;
                        continue;
                    }

                    // Re-validated (allowlist + ancestor reparse) at delete time.
                    if (TryDeleteFileSafely(file, includeSensitiveSystemLocations))
                    {
                        totalFreedBytes += size;
                        deletedFiles++;
                    }
                    else
                    {
                        skippedFiles++;
                    }
                }

                // Safely clean empty subdirectories without touching or traversing reparse points
                SafeDeleteEmptySubdirectories(dirInfo);
            }
        }

        public CleanupResult QuickCleanTemp(bool elevateIfNeeded = false, bool includeSensitiveSystemLocations = false)
        {
            var result = new CleanupResult { ActionName = "Quick Clean (Temp)" };
            Log("Starting Quick Clean (Temp)...");

            long totalFreedBytes = 0;
            int deletedFiles = 0;
            int skippedFiles = 0;

            bool isAdmin = App.IsAdministrator();
            int directoriesScanned = 0;

            if (isAdmin)
            {
                // Full administrator privileges: clean user and system folders directly.
                // Sensitive locations join only with explicit opt-in.
                var allDirs = GetQuickCleanDirectories(includeSensitiveSystemLocations);
                directoriesScanned += allDirs.Count(Directory.Exists);
                CleanDirectoriesInternal(allDirs, ref totalFreedBytes, ref deletedFiles, ref skippedFiles, includeSensitiveSystemLocations);
            }
            else
            {
                // Clean user-accessible temporary folders first
                var userDirs = GetUserTemporaryDirectories();
                directoriesScanned += userDirs.Count(Directory.Exists);
                CleanDirectoriesInternal(userDirs, ref totalFreedBytes, ref deletedFiles, ref skippedFiles);

                // Also clean whatever is accessible in system temp
                var sysDirs = GetSystemTemporaryDirectories();
                directoriesScanned += sysDirs.Count(Directory.Exists);
                CleanDirectoriesInternal(sysDirs, ref totalFreedBytes, ref deletedFiles, ref skippedFiles, includeSensitiveSystemLocations);

                // If elevation requested and not admin, prompt UAC to clean protected system temp
                if (elevateIfNeeded)
                {
                    var (elevatedOk, userCancelled, elevatedDeleted, elevatedFreed, elevatedError) = ExecuteSystemCleanElevated(includeSensitiveSystemLocations);
                    if (elevatedOk)
                    {
                        deletedFiles += elevatedDeleted;
                        totalFreedBytes += elevatedFreed;
                        Log($"Elevated system clean succeeded: Deleted {elevatedDeleted} files, freed {elevatedFreed / (1024.0 * 1024.0):F1} MB.");
                    }
                    else if (userCancelled)
                    {
                        Log("Elevated system clean was cancelled by user (UAC).", "INFO");
                        result.Warning = (LocalizationManager.CurrentLanguage == "ar")
                            ? "تم إلغاء إذن المسؤول لتنظيف ملفات النظام المؤقتة."
                            : "Administrator permission cancelled for system temp files.";
                    }
                    else if (!string.IsNullOrEmpty(elevatedError))
                    {
                        Log($"Elevated system clean failed: {elevatedError}", "WARN");
                    }
                }
            }

            // Success only when directories were actually scanned
            // (P2 #22); "cleaned 0 files" after a real scan is honest,
            // success with no targets at all is not.
            string? quickWarning = result.Warning;
            result = CleanupResult.FromOperations(
                result.ActionName, directoriesScanned, totalFreedBytes,
                deletedFiles, skippedFiles,
                (LocalizationManager.CurrentLanguage == "ar")
                    ? $"تم تنظيف {deletedFiles} ملف مؤقت (\u200E{Math.Round(totalFreedBytes / (1024.0 * 1024.0), 2):F1} MB\u200E)"
                    : $"Cleaned {deletedFiles} temp files (\u200E{Math.Round(totalFreedBytes / (1024.0 * 1024.0), 2):F1} MB\u200E)",
                quickWarning);
            Log($"Quick Clean completed: Deleted {deletedFiles} files, freed {result.ReclaimedMb:F1} MB.");

            return result;
        }

        public static (bool Success, bool UserCancelled, int DeletedCount, long FreedBytes, string? Error) ExecuteSystemCleanElevated(bool includeSensitiveSystemLocations = false)
        {
            var trustVerdict = RuntimeModeDetector.EnsureElevationAllowed(App.GetOwnExePath());
            if (!trustVerdict.Allowed)
            {
                return (false, false, 0, 0, trustVerdict.Reason ?? "Elevation is disabled in Portable or untrusted mode.");
            }

            // %ProgramData%\Tempo channel (P1 #14): readable by the
            // interactive user even when UAC used a different admin
            // account, unlike that account's %AppData%.
            // Random correlation ID per run: the result filename is
            // derived from it, so only this run's result can be read
            // back (no stale/planted fixed-name result).
            Guid correlationId = Guid.NewGuid();

            try
            {
                string exePath = App.GetOwnExePath();
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = includeSensitiveSystemLocations
                        ? $"--clean-system-temp {correlationId:N} include-sensitive"
                        : $"--clean-system-temp {correlationId:N}",
                    UseShellExecute = true,
                    Verb = "runas"
                };

                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    // Elevated child: this non-elevated parent cannot
                    // kill it, so do not pretend a timeout stopped the
                    // cleanup. 5 minutes is realistic for deleting a
                    // large system temp tree once UAC is answered; on
                    // timeout the child may still finish and write its
                    // result file, which the next run cleans up.
                    var wait = ProcessRunner.WaitForExit(proc, timeoutMs: 300000, killOnTimeout: false);
                    if (wait.TimedOut)
                    {
                        return (false, false, 0, 0, "Timed out waiting for elevated cleanup; it may still be running in the background");
                    }

                    // Reparse-validated read (P1 #6): a junction planted
                    // in the channel path must not feed us a result
                    // from outside it.
                    if (wait.ExitCode == 0
                        && ElevatedIpcChannel.TryReadResult(out string? json, correlationId)
                        && json != null)
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(json);
                        int count = doc.RootElement.GetProperty("DeletedCount").GetInt32();
                        long bytes = doc.RootElement.GetProperty("FreedBytes").GetInt64();
                        // The result file stays until the next elevated
                        // run clears stale results: the parent's access
                        // to the channel is read-only by design.
                        return (true, false, count, bytes, null);
                    }
                    return (false, false, 0, 0, $"ExitCode: {wait.ExitCode}");
                }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return (false, true, 0, 0, "Cancelled by user");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return (false, false, 0, 0, ex.Message);
            }

            return (false, false, 0, 0, "Unable to launch elevated process");
        }

        public RecycleBinInfo QueryRecycleBin()
        {
            var info = new RecycleBinInfo();
            try
            {
                var rb = new SHQUERYRBINFO();
                rb.cbSize = Marshal.SizeOf(typeof(SHQUERYRBINFO));
                int hr = SHQueryRecycleBin(null, ref rb);
                if (hr != 0)
                {
                    hr = SHQueryRecycleBin(@"C:\", ref rb);
                }
                if (hr == 0)
                {
                    info.ItemCount = rb.i64NumItems;
                    info.TotalSizeBytes = rb.i64Size;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log($"[Warning] QueryRecycleBin failed: {ex.Message}");
            }
            return info;
        }

        public CleanupResult EmptyRecycleBin()
        {
            var result = new CleanupResult { ActionName = "Recycle Bin Cleanup" };
            try
            {
                var before = QueryRecycleBin();
                if (before.ItemCount == 0)
                {
                    result.Success = true;
                    result.Message = (LocalizationManager.CurrentLanguage == "ar")
                        ? "سلة المحذوفات فارغة بالفعل"
                        : "Recycle Bin is already empty";
                    return result;
                }

                uint flags = SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND;
                int hr = SHEmptyRecycleBin(IntPtr.Zero, null, flags);

                // Verify actual state after call
                var after = QueryRecycleBin();

                if (after.ItemCount == 0)
                {
                    result.Success = true;
                    result.ReclaimedBytes = before.TotalSizeBytes;
                    result.DeletedFilesCount = (int)before.ItemCount;
                    result.Message = (LocalizationManager.CurrentLanguage == "ar")
                        ? $"تم إفراغ سلة المحذوفات: توفير \u200E{before.TotalSizeMb:F1} MB\u200E"
                        : $"Recycle Bin emptied: \u200E{before.TotalSizeMb:F1} MB\u200E freed";
                    Log($"Recycle bin emptied successfully: Reclaimed {before.TotalSizeMb:F1} MB across {before.ItemCount} items.");
                }
                else if (after.ItemCount < before.ItemCount)
                {
                    long deletedCount = before.ItemCount - after.ItemCount;
                    long freedBytes = Math.Max(0, before.TotalSizeBytes - after.TotalSizeBytes);
                    double freedMb = Math.Round(freedBytes / (1024.0 * 1024.0), 2);

                    result.Success = false; // Partial failure
                    result.ReclaimedBytes = freedBytes;
                    result.DeletedFilesCount = (int)deletedCount;
                    result.SkippedFilesCount = (int)after.ItemCount;
                    result.Warning = (LocalizationManager.CurrentLanguage == "ar")
                        ? "فشل جزئي في تفريغ سلة المحذوفات"
                        : "Partial Recycle Bin cleanup";
                    result.Message = (LocalizationManager.CurrentLanguage == "ar")
                        ? $"تم حذف {deletedCount} عنصر فقط (\u200E{freedMb:F1} MB\u200E). تعذر حذف {after.ItemCount} عنصر لوجود ملفات مقفلة أو قيد الاستخدام."
                        : $"Deleted {deletedCount} items (\u200E{freedMb:F1} MB\u200E). Unable to delete {after.ItemCount} locked files.";
                    Log($"Recycle bin partial cleanup: Deleted {deletedCount}, remaining {after.ItemCount}.", "WARN");
                }
                else
                {
                    result.Success = false;
                    result.Message = hr != 0
                        ? ((LocalizationManager.CurrentLanguage == "ar")
                            ? $"تعذر تفريغ سلة المحذوفات (رمز الخطأ: 0x{hr:X8}). قد تكون الملفات قيد الاستخدام بواسطة تطبيق آخر."
                            : $"Unable to empty Recycle Bin (Error code: 0x{hr:X8}). Files may be locked by another application.")
                        : ((LocalizationManager.CurrentLanguage == "ar")
                            ? "تعذر تفريغ سلة المحذوفات: بقيت الملفات دون حذف."
                            : "Unable to empty Recycle Bin: files remained undeleted.");
                    Log($"Recycle bin empty failed. HRESULT=0x{hr:X8}", "ERROR");
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                result.Success = false;
                result.Message = (LocalizationManager.CurrentLanguage == "ar")
                    ? $"خطأ أثناء محاولة تفريغ سلة المحذوفات: {ex.Message}"
                    : $"Error emptying Recycle Bin: {ex.Message}";
                Log($"Recycle bin exception: {ex.Message}", "ERROR");
            }
            return result;
        }

        public static List<string> GetBrowserCacheDirectories()
        {
            var dirs = new List<string>();
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

            // Chrome Profiles (Default, Profile 1, Profile 2, etc.)
            AddChromiumProfiles(Path.Combine(localAppData, "Google", "Chrome", "User Data"), dirs);

            // Edge Profiles
            AddChromiumProfiles(Path.Combine(localAppData, "Microsoft", "Edge", "User Data"), dirs);

            // Brave Profiles
            AddChromiumProfiles(Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data"), dirs);

            // Firefox Profiles
            string firefoxProfiles = Path.Combine(appData, "Mozilla", "Firefox", "Profiles");
            if (Directory.Exists(firefoxProfiles))
            {
                try
                {
                    foreach (var pDir in Directory.GetDirectories(firefoxProfiles))
                    {
                        string c2 = Path.Combine(pDir, "cache2", "entries");
                        if (Directory.Exists(c2)) dirs.Add(c2);
                        string sc = Path.Combine(pDir, "startupCache");
                        if (Directory.Exists(sc)) dirs.Add(sc);
                    }
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
                {
                }
            }

            return dirs;
        }

        private static void AddChromiumProfiles(string userDataDir, List<string> dirs)
        {
            if (!Directory.Exists(userDataDir)) return;
            try
            {
                foreach (var sub in Directory.GetDirectories(userDataDir))
                {
                    string name = Path.GetFileName(sub);
                    if (name.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("Profile", StringComparison.OrdinalIgnoreCase))
                    {
                        string c = Path.Combine(sub, "Cache");
                        if (Directory.Exists(c)) dirs.Add(c);
                        string cc = Path.Combine(sub, "Code Cache");
                        if (Directory.Exists(cc)) dirs.Add(cc);
                    }
                }
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
            {
            }
        }

        public CleanupResult BrowserCacheFlush()
        {
            var result = new CleanupResult { ActionName = "Browser Cache Flush" };

            var runningBrowsers = new List<string>();
            CheckRunningBrowser("chrome", "Google Chrome", runningBrowsers);
            CheckRunningBrowser("msedge", "Microsoft Edge", runningBrowsers);
            CheckRunningBrowser("brave", "Brave", runningBrowsers);
            CheckRunningBrowser("firefox", "Mozilla Firefox", runningBrowsers);

            if (runningBrowsers.Count > 0)
            {
                result.Success = false;
                string browserNames = string.Join(LocalizationManager.CurrentLanguage == "ar" ? " و " : " & ", runningBrowsers);
                result.Warning = (LocalizationManager.CurrentLanguage == "ar")
                    ? $"المتصفح قيد التشغيل: ({browserNames})."
                    : $"Browser is running: ({browserNames}).";
                result.Message = (LocalizationManager.CurrentLanguage == "ar")
                    ? $"يرجى إغلاق {browserNames} أولاً"
                    : $"Please close {browserNames} first";
                return result;
            }

            var cacheDirs = GetBrowserCacheDirectories();
            long freedBytes = 0;
            int deletedFiles = 0;
            int directoriesScanned = 0;

            foreach (string cacheDir in cacheDirs)
            {
                if (!Directory.Exists(cacheDir)) continue;
                directoriesScanned++;

                try
                {
                    DirectoryInfo dir = new DirectoryInfo(cacheDir);
                    foreach (FileInfo file in SafeEnumerateFiles(dir, apply24HourCutoff: true))
                    {
                        try
                        {
                            long size = file.Length;
                            if (!TryDeleteFileSafely(file)) continue;
                            freedBytes += size;
                            deletedFiles++;
                        }
                        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
                        {
                        }
                    }
                    SafeDeleteEmptySubdirectories(dir);
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
                {
                }
            }

            bool browserAr = LocalizationManager.CurrentLanguage == "ar";
            return CleanupResult.FromOperations(
                result.ActionName, directoriesScanned, freedBytes,
                deletedFiles, 0,
                directoriesScanned > 0
                    ? (browserAr
                        ? $"تم تنظيف كاش المتصفح (\u200E{Math.Round(freedBytes / (1024.0 * 1024.0), 2):F1} MB\u200E)"
                        : $"Browser cache cleaned (\u200E{Math.Round(freedBytes / (1024.0 * 1024.0), 2):F1} MB\u200E)")
                    : (browserAr
                        ? "لم يتم العثور على كاش متصفح لتنظيفه"
                        : "No browser cache found to clean"));
        }

        private static void CheckRunningBrowser(string procName, string friendlyName, List<string> running)
        {
            try
            {
                var procs = Process.GetProcessesByName(procName);
                if (procs.Length > 0)
                {
                    running.Add(friendlyName);
                    foreach (var p in procs) p.Dispose();
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
            }
        }

        public CleanupResult DevCachesFlush()
        {
            var result = new CleanupResult { ActionName = "Dev Caches Flush" };
            long freedBytes = 0;
            int deletedFiles = 0;
            int operationsPerformed = 0;
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            var devDirs = new[]
            {
                Path.Combine(localAppData, "npm-cache"),
                Path.Combine(localAppData, "pip", "cache"),
                Path.Combine(localAppData, "NuGet", "v3-cache")
            };

            foreach (var devDir in devDirs)
            {
                if (!Directory.Exists(devDir)) continue;
                operationsPerformed++;
                try
                {
                    DirectoryInfo dir = new DirectoryInfo(devDir);
                    foreach (FileInfo file in SafeEnumerateFiles(dir, apply24HourCutoff: true))
                    {
                        try
                        {
                            long size = file.Length;
                            if (!TryDeleteFileSafely(file)) continue;
                            freedBytes += size;
                            deletedFiles++;
                        }
                        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
                        {
                        }
                    }
                    SafeDeleteEmptySubdirectories(dir);
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
                {
                }
            }

            try
            {
                string? resolvedDotnet = ResolveSignedDotnet();
                if (!string.IsNullOrEmpty(resolvedDotnet))
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = resolvedDotnet,
                        Arguments = "nuget locals http-cache --clear",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    // Drain stdout/stderr while waiting so a chatty
                    // dotnet cannot deadlock on a full pipe (P1 #13).
                    var dotnetRun = ProcessRunner.Run(psi, timeoutMs: 30000, killOnTimeout: true);
                    if (dotnetRun.ExitCode == 0)
                        operationsPerformed++;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException or UnauthorizedAccessException or SecurityException or CryptographicException or FormatException)
            {
            }

            bool devAr = LocalizationManager.CurrentLanguage == "ar";
            return CleanupResult.FromOperations(
                result.ActionName, operationsPerformed, freedBytes,
                deletedFiles, 0,
                operationsPerformed > 0
                    ? (devAr
                        ? $"تم تنظيف كاش المطورين (\u200E{Math.Round(freedBytes / (1024.0 * 1024.0), 2):F1} MB\u200E)"
                        : $"Developer cache cleaned (\u200E{Math.Round(freedBytes / (1024.0 * 1024.0), 2):F1} MB\u200E)")
                    : (devAr
                        ? "لم يتم العثور على كاش مطورين لتنظيفه"
                        : "No developer cache found to clean"));
        }

        // Strict dotnet resolution (P2 #27). Candidates are ONLY the
        // two Program Files install locations — never PATH, DOTNET_ROOT,
        // or any user-writable folder, where a planted dotnet.exe would
        // run with Tempo's privileges. A candidate must pass
        // WinVerifyTrust (valid chain to a trusted root; see
        // UpdateService.VerifyAuthenticode for the cache-only
        // revocation policy), carry a leaf certificate issued to
        // Microsoft Corporation with the Code Signing EKU, and report
        // Microsoft Corporation as its version-resource company.
        // Subject/issuer text alone is never accepted: a self-signed
        // certificate can claim any name.
        internal const string CodeSigningEkuOid = "1.3.6.1.5.5.7.3.3";

        internal static bool IsAllowedDotnetCandidatePath(
            string? candidate, string programFiles, string programFilesX86)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return false;
            string full;
            try { full = Path.GetFullPath(candidate.Trim()); }
            catch (Exception ex) when (ex is ArgumentException or IOException
                or UnauthorizedAccessException or SecurityException)
            {
                return false;
            }
            foreach (string root in new[] { programFiles, programFilesX86 })
            {
                if (string.IsNullOrWhiteSpace(root))
                    continue;
                string expected = Path.GetFullPath(
                    Path.Combine(root, "dotnet", "dotnet.exe"));
                if (string.Equals(full, expected, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>Pure signer gate: WinVerifyTrust success AND exact
        /// Microsoft Corporation leaf (CN or O component) AND Code
        /// Signing EKU. A self-signed spoof fails the first condition
        /// no matter what its subject text claims.</summary>
        internal static bool IsAcceptableDotnetSigner(
            bool winVerifyTrustSucceeded, string? leafSubject,
            IEnumerable<string> enhancedKeyUsageOids)
        {
            if (!winVerifyTrustSucceeded || string.IsNullOrWhiteSpace(leafSubject))
                return false;
            // Exact publisher: at least one of CN/O is Microsoft
            // Corporation and neither names anyone else.
            var nameParts = leafSubject.Split(',').Select(part => part.Trim()).ToList();
            bool hasMicrosoft = nameParts.Any(part =>
                part.Equals("CN=Microsoft Corporation", StringComparison.OrdinalIgnoreCase)
                || part.Equals("O=Microsoft Corporation", StringComparison.OrdinalIgnoreCase));
            bool hasOtherPublisher = nameParts.Any(part =>
                (part.StartsWith("CN=", StringComparison.OrdinalIgnoreCase)
                    || part.StartsWith("O=", StringComparison.OrdinalIgnoreCase))
                && !part.Equals("CN=Microsoft Corporation", StringComparison.OrdinalIgnoreCase)
                && !part.Equals("O=Microsoft Corporation", StringComparison.OrdinalIgnoreCase));
            if (!hasMicrosoft || hasOtherPublisher)
                return false;
            return enhancedKeyUsageOids.Contains(CodeSigningEkuOid);
        }

        internal static string? ValidateSignedDotnetCandidate(
            string candidate, string programFiles, string programFilesX86)
        {
            try
            {
                if (!IsAllowedDotnetCandidatePath(candidate, programFiles, programFilesX86))
                    return null;

                string fullPath = Path.GetFullPath(candidate.Trim());
                if (!File.Exists(fullPath))
                    return null;

                var (signatureValid, _) = UpdateService.VerifyAuthenticode(fullPath);
                if (!signatureValid)
                    return null;

#pragma warning disable SYSLIB0057
                using var rawCert = X509Certificate.CreateFromSignedFile(fullPath);
#pragma warning restore SYSLIB0057
                using var cert = new X509Certificate2(rawCert);

                var ekuOids = new List<string>();
                foreach (var extension in cert.Extensions)
                {
                    if (extension is X509EnhancedKeyUsageExtension eku)
                    {
                        foreach (var oid in eku.EnhancedKeyUsages)
                        {
                            if (oid.Value != null)
                                ekuOids.Add(oid.Value);
                        }
                    }
                }

                if (!IsAcceptableDotnetSigner(signatureValid, cert.Subject, ekuOids))
                    return null;

                var fvi = FileVersionInfo.GetVersionInfo(fullPath);
                if (!string.Equals(fvi.CompanyName, "Microsoft Corporation",
                        StringComparison.OrdinalIgnoreCase))
                    return null;

                return fullPath;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return null;
            }
        }

        internal static string? ResolveSignedDotnet()
        {
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pfx86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

            foreach (string root in new[] { pf, pfx86 })
            {
                if (string.IsNullOrEmpty(root))
                    continue;
                string candidate = Path.Combine(root, "dotnet", "dotnet.exe");
                string? valid = ValidateSignedDotnetCandidate(candidate, pf, pfx86);
                if (valid != null)
                    return valid;
            }

            return null;
        }

        public CleanupResult SsdReTrim(string driveLetter = "C")
            => OptimizeDrive(driveLetter, "SSD");

        /// <summary>
        /// Run the drive action matching the media type (P2 #22):
        /// HDD = defrag.exe /D labeled Defrag, SSD = defrag.exe /L
        /// labeled Retrim. Unknown media executes nothing.
        /// </summary>
        public CleanupResult OptimizeDrive(string driveLetter, string mediaType)
        {
            bool isAr = LocalizationManager.CurrentLanguage == "ar";
            var (label, defragArgument) = DriveActionFor(mediaType);
            var result = new CleanupResult
            {
                ActionName = label.Length > 0 ? $"{mediaType} {label}" : "Drive Optimize"
            };
            if (label.Length == 0)
            {
                result.Success = false;
                result.Message = isAr
                    ? "نوع القرص غير معروف — تم تعطيل التحسين"
                    : "Unknown drive type — optimization disabled";
                return result;
            }
            string actionAr = label == "Defrag" ? "إلغاء التجزئة" : "تنشيط TRIM";
            if (string.IsNullOrWhiteSpace(driveLetter))
            {
                result.Success = false;
                result.Message = isAr ? "حرف القرص غير صالح." : "Invalid drive letter.";
                return result;
            }
            driveLetter = driveLetter.Trim().TrimEnd(':', '\\', '/').ToUpperInvariant();

            if (driveLetter.Length != 1 || driveLetter[0] < 'A' || driveLetter[0] > 'Z')
            {
                result.Success = false;
                result.Message = isAr ? "حرف القرص غير صالح." : "Invalid drive letter.";
                return result;
            }

            try
            {
                var dInfo = new DriveInfo(driveLetter);
                if (dInfo.DriveType != DriveType.Fixed)
                {
                    result.Success = false;
                    result.Message = isAr
                        ? $"القرص {driveLetter}: ليس قرصاً ثابتاً."
                        : $"Drive {driveLetter}: is not a fixed drive.";
                    return result;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                result.Success = false;
                result.Message = ex.Message;
                return result;
            }

            try
            {
                string defragExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "defrag.exe");
                if (!File.Exists(defragExe))
                {
                    result.Success = false;
                    result.Message = isAr
                        ? $"تعذر إكمال {actionAr} على القرص {driveLetter}: defrag.exe not found"
                        : $"Unable to complete {label} on drive {driveLetter}: defrag.exe not found";
                    return result;
                }

                var defragPsi = new ProcessStartInfo
                {
                    FileName = defragExe,
                    Arguments = $"{driveLetter}: {defragArgument}",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                // Async stream draining + checked wait result:
                // no pipe deadlock, no ExitCode read on timeout.
                int timeoutMs = DriveActionTimeoutMs(mediaType);
                var defragRun = ProcessRunner.Run(defragPsi, timeoutMs, killOnTimeout: true);
                string defragOut = defragRun.StandardOutput;
                string defragErr = defragRun.StandardError;

                if (defragRun.TimedOut)
                {
                    result.Success = false;
                    result.Message = isAr
                        ? $"انتهت مهلة {actionAr} على القرص {driveLetter}: بعد {timeoutMs / 1000} ثانية وتم إيقاف defrag."
                        : $"{label} on drive {driveLetter}: timed out after {timeoutMs / 1000}s and defrag was stopped.";
                    return result;
                }

                if (defragRun.ExitCode == 0)
                {
                    result.Success = true;
                    result.Message = isAr
                        ? $"اكتمل {actionAr} للقرص {driveLetter}: بنجاح"
                        : $"{label} on drive {driveLetter}: complete";
                    return result;
                }

                string combinedErr = !string.IsNullOrWhiteSpace(defragErr) ? defragErr : defragOut;
                if (combinedErr.Contains("40001") || combinedErr.Contains("Access denied", StringComparison.OrdinalIgnoreCase) || combinedErr.Contains("0x89000024"))
                {
                    result.Success = false;
                    result.Message = isAr
                        ? $"يتطلب تشغيل {actionAr} على القرص {driveLetter}: تشغيل التطبيق بصلاحيات مسؤول النظام (Administrator)."
                        : $"Running {label} on drive {driveLetter}: requires Administrator privileges.";
                }
                else
                {
                    result.Success = false;
                    result.Message = isAr
                        ? $"تعذر إكمال {actionAr} على القرص {driveLetter}: {combinedErr.Trim()}"
                        : $"Unable to complete {label} on drive {driveLetter}: {combinedErr.Trim()}";
                }
                return result;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                result.Success = false;
                result.Message = isAr
                    ? $"خطأ أثناء تشغيل {actionAr}: {ex.Message}"
                    : $"Error executing {label}: {ex.Message}";
            }

            return result;
        }

        public CleanupScanSummary ScanAllCaches()
        {
            var summary = new CleanupScanSummary();

            // 1. Temp Files Scan (including Temp, %Temp%, Prefetch, crash dumps, and system caches)
            try
            {
                var dirs = GetAllTemporaryDirectories();

                foreach (var dir in dirs)
                {
                    if (!Directory.Exists(dir)) continue;
                    var di = new DirectoryInfo(dir);
                    try
                    {
                        foreach (var fi in SafeEnumerateFiles(di, apply24HourCutoff: true))
                        {
                            try
                            {
                                if (!IsSafePath(fi.FullName)) continue;
                                summary.TempBytes += fi.Length;
                                summary.TempFiles++;
                            }
                            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
                            {
                            }
                        }
                    }
                    catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
            {
            }

            // 2. Recycle Bin Scan
            try
            {
                var rb = QueryRecycleBin();
                summary.RecycleBinBytes = rb.TotalSizeBytes;
                summary.RecycleBinItems = rb.ItemCount;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log($"[Warning] Failed to scan Recycle Bin: {ex.Message}");
            }

            // 3. Browser Cache Scan (using SafeEnumerateFiles without symlink traversal)
            try
            {
                var browserDirs = GetBrowserCacheDirectories();

                foreach (var bd in browserDirs)
                {
                    if (!Directory.Exists(bd)) continue;
                    var di = new DirectoryInfo(bd);
                    try
                    {
                        foreach (var fi in SafeEnumerateFiles(di, apply24HourCutoff: true))
                        {
                            try
                            {
                                if (!IsSafePath(fi.FullName)) continue;
                                summary.BrowserCacheBytes += fi.Length;
                                summary.BrowserCacheFiles++;
                            }
                            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
                            {
                            }
                        }
                    }
                    catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
            {
            }

            // 4. Dev Cache Scan (using SafeEnumerateFiles without symlink traversal)
            try
            {
                string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var devDirs = new[]
                {
                    Path.Combine(localApp, "npm-cache"),
                    Path.Combine(localApp, @"pip\cache"),
                    Path.Combine(localApp, @"NuGet\v3-cache")
                };

                foreach (var dd in devDirs)
                {
                    if (!Directory.Exists(dd)) continue;
                    var di = new DirectoryInfo(dd);
                    try
                    {
                        foreach (var fi in SafeEnumerateFiles(di, apply24HourCutoff: true))
                        {
                            try
                            {
                                if (!IsSafePath(fi.FullName)) continue;
                                summary.DevCacheBytes += fi.Length;
                                summary.DevCacheFiles++;
                            }
                            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
                            {
                            }
                        }
                    }
                    catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
            {
            }

            return summary;
        }

        public (long UserTempBytes, int UserTempFiles, long WindowsUpdateBytes, int WindowsUpdateFiles, long BrowserCacheBytes, int BrowserCacheFiles, long RecycleBinBytes, long RecycleBinItems, long DevCacheBytes, int DevCacheFiles)
            ScanCleanTargets(bool isPortableMode)
        {
            var (userTempBytes, userTempFiles) = ScanDirectoriesReadOnly(
                GetUserTemporaryDirectories(), includeSensitiveSystemLocations: false);

            long wuBytes = 0;
            int wuFiles = 0;
            if (!isPortableMode)
            {
                string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (!string.IsNullOrWhiteSpace(winDir))
                {
                    (wuBytes, wuFiles) = ScanDirectoriesReadOnly(
                        new[] { Path.Combine(winDir, "SoftwareDistribution", "Download") },
                        includeSensitiveSystemLocations: true);
                }
            }

            var (browserBytes, browserFiles) = ScanDirectoriesReadOnly(
                GetBrowserCacheDirectories(), includeSensitiveSystemLocations: false);

            long rbBytes = 0;
            long rbItems = 0;
            try
            {
                var rb = QueryRecycleBin();
                rbBytes = rb.TotalSizeBytes;
                rbItems = rb.ItemCount;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log($"[Warning] Failed to scan Recycle Bin: {ex.Message}");
            }

            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var devDirs = new[]
            {
                Path.Combine(localApp, "npm-cache"),
                Path.Combine(localApp, @"pip\cache"),
                Path.Combine(localApp, @"NuGet\v3-cache")
            };
            var (devBytes, devFiles) = ScanDirectoriesReadOnly(devDirs, includeSensitiveSystemLocations: false);

            return (userTempBytes, userTempFiles, wuBytes, wuFiles, browserBytes, browserFiles, rbBytes, rbItems, devBytes, devFiles);
        }

        public CleanupResult CleanUserTempOnly()
        {
            long totalFreedBytes = 0;
            int deletedFiles = 0;
            int skippedFiles = 0;
            var userDirs = GetUserTemporaryDirectories();
            int directoriesScanned = userDirs.Count(Directory.Exists);
            CleanDirectoriesInternal(userDirs, ref totalFreedBytes, ref deletedFiles, ref skippedFiles, includeSensitiveSystemLocations: false);

            bool isAr = LocalizationManager.CurrentLanguage == "ar";
            return CleanupResult.FromOperations(
                "Temporary Files",
                directoriesScanned,
                totalFreedBytes,
                deletedFiles,
                skippedFiles,
                isAr
                    ? $"تم تنظيف {deletedFiles} ملف مؤقت (\u200E{Math.Round(totalFreedBytes / (1024.0 * 1024.0), 2):F1} MB\u200E)"
                    : $"Cleaned {deletedFiles} temp files (\u200E{Math.Round(totalFreedBytes / (1024.0 * 1024.0), 2):F1} MB\u200E)");
        }

        private static (long Bytes, int Files) ScanDirectoriesReadOnly(
            IEnumerable<string> directories,
            bool includeSensitiveSystemLocations)
        {
            long totalBytes = 0;
            int totalFiles = 0;

            foreach (var dir in directories)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
                if (HasReparseAncestor(dir)) continue;
                var di = new DirectoryInfo(dir);
                try
                {
                    foreach (var fi in SafeEnumerateFiles(di, apply24HourCutoff: true))
                    {
                        try
                        {
                            if (!IsSafePath(fi.FullName, includeSensitiveSystemLocations)) continue;
                            totalBytes += fi.Length;
                            totalFiles++;
                        }
                        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
                        {
                        }
                    }
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or IOException or UnauthorizedAccessException or SecurityException)
                {
                }
            }

            return (totalBytes, totalFiles);
        }
    }

    public class CleanupScanSummary
    {
        public long TempBytes { get; set; }
        public int TempFiles { get; set; }
        public long RecycleBinBytes { get; set; }
        public long RecycleBinItems { get; set; }
        public long BrowserCacheBytes { get; set; }
        public int BrowserCacheFiles { get; set; }
        public long DevCacheBytes { get; set; }
        public int DevCacheFiles { get; set; }

        public double TempMb => Math.Round(TempBytes / (1024.0 * 1024.0), 1);
        public double RecycleBinMb => Math.Round(RecycleBinBytes / (1024.0 * 1024.0), 1);
        public double BrowserCacheMb => Math.Round(BrowserCacheBytes / (1024.0 * 1024.0), 1);
        public double DevCacheMb => Math.Round(DevCacheBytes / (1024.0 * 1024.0), 1);
        public double TotalMb => Math.Round((TempBytes + RecycleBinBytes + BrowserCacheBytes + DevCacheBytes) / (1024.0 * 1024.0), 1);
        public int TotalItems => TempFiles + (int)RecycleBinItems + BrowserCacheFiles + DevCacheFiles;
    }
}
