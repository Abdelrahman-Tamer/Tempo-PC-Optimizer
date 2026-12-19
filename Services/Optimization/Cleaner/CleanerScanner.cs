using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Tempo.Services.Optimization.Cleaner
{
    /// <summary>Shared file eligibility: strictly under a category
    /// root, no reparse point on the file or any ancestor component,
    /// never Prefetch\ReadyBoot, source/VCS files protected, cutoff
    /// and scan-fingerprint times honored.</summary>
    public static class CleanerFileRules
    {
        private static readonly HashSet<string> ForbiddenExtensions =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ".cs", ".xaml", ".csproj", ".sln", ".config", ".cpp",
                ".h", ".py", ".java", ".go", ".rs"
            };

        public static bool HasReparseInPath(string path)
        {
            try
            {
                var info = new FileInfo(Path.GetFullPath(path));
                if (info.Exists
                    && (info.Attributes & FileAttributes.ReparsePoint) != 0)
                    return true;
                var dir = info.Directory;
                while (dir != null)
                {
                    if (dir.Exists
                        && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                        return true;
                    dir = dir.Parent;
                }
                return false;
            }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException or ArgumentException)
            {
                return true; // fail closed
            }
        }

        public static bool IsUnderRoot(string path, string root)
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
                return false;
            string full = Path.GetFullPath(path).TrimEnd('\\', '/');
            string cleanRoot = Path.GetFullPath(root).TrimEnd('\\', '/');
            return full.StartsWith(cleanRoot + Path.DirectorySeparatorChar,
                       StringComparison.OrdinalIgnoreCase)
                   || full.StartsWith(cleanRoot + Path.AltDirectorySeparatorChar,
                       StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsEligible(FileInfo file, string root,
            int cutoffHours, DateTimeOffset scannedAtUtc,
            DateTimeOffset nowUtc)
        {
            if (!IsUnderRoot(file.FullName, root)) return false;
            if (file.FullName.IndexOf(@"\Prefetch\ReadyBoot",
                    StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            if (ForbiddenExtensions.Contains(file.Extension)) return false;
            foreach (string segment in file.FullName.Split(
                         new[] { '\\', '/' },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment.Equals(".git", StringComparison.OrdinalIgnoreCase)
                    || segment.Equals(".vs", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            // Thumbnail category: only thumbcache databases.
            if (Path.GetFileName(root).Equals("Explorer",
                    StringComparison.OrdinalIgnoreCase)
                && !file.Name.StartsWith("thumbcache_",
                    StringComparison.OrdinalIgnoreCase))
                return false;
            var created = new DateTimeOffset(file.CreationTimeUtc, TimeSpan.Zero);
            var written = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);
            if (created > scannedAtUtc || written > scannedAtUtc)
                return false;
            if (cutoffHours > 0
                && written > nowUtc.AddHours(-cutoffHours))
                return false;
            return !HasReparseInPath(file.FullName);
        }

        /// <summary>Enumerate eligible files under roots without
        /// crossing reparse points. Roots that are files (cookies /
        /// history) yield themselves when eligible.</summary>
        public static IEnumerable<(FileInfo File, string Root)> Enumerate(
            IReadOnlyList<string> roots, int cutoffHours,
            DateTimeOffset scannedAtUtc, DateTimeOffset nowUtc,
            CancellationToken ct)
        {
            foreach (string root in roots)
            {
                ct.ThrowIfCancellationRequested();
                if (File.Exists(root))
                {
                    var file = new FileInfo(root);
                    // Single-file roots yield root == file so the
                    // executor re-checks with the single-file rule,
                    // never the under-root rule.
                    if (IsEligibleSingleFile(file, cutoffHours,
                            scannedAtUtc, nowUtc))
                        yield return (file, root);
                    continue;
                }
                if (!Directory.Exists(root)) continue;
                if (HasReparseInPath(root)) continue;
                foreach (var file in EnumerateDir(new DirectoryInfo(root), ct))
                {
                    if (IsEligible(file, root, cutoffHours,
                            scannedAtUtc, nowUtc))
                        yield return (file, root);
                }
            }
        }

        public static bool IsEligibleSingleFile(FileInfo file,
            int cutoffHours, DateTimeOffset scannedAtUtc,
            DateTimeOffset nowUtc)
        {
            string name = file.Name;
            bool allowed = name.Equals("Cookies", StringComparison.OrdinalIgnoreCase)
                || name.Equals("History", StringComparison.OrdinalIgnoreCase)
                || name.Equals("cookies.sqlite", StringComparison.OrdinalIgnoreCase)
                || name.Equals("places.sqlite", StringComparison.OrdinalIgnoreCase)
                || name.Equals("sessionstore.jsonlz4", StringComparison.OrdinalIgnoreCase);
            if (!allowed) return false;
            var created = new DateTimeOffset(file.CreationTimeUtc, TimeSpan.Zero);
            var written = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);
            if (created > scannedAtUtc || written > scannedAtUtc)
                return false;
            if (cutoffHours > 0 && written > nowUtc.AddHours(-cutoffHours))
                return false;
            return !HasReparseInPath(file.FullName);
        }

        private static IEnumerable<FileInfo> EnumerateDir(
            DirectoryInfo dir, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            FileInfo[] files;
            DirectoryInfo[] subDirs;
            try
            {
                files = dir.GetFiles();
                subDirs = dir.GetDirectories();
            }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException)
            {
                yield break;
            }
            foreach (var file in files) yield return file;
            foreach (var sub in subDirs)
            {
                if ((sub.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                if (sub.Name.Equals("ReadyBoot",
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (var file in EnumerateDir(sub, ct))
                    yield return file;
            }
        }
    }

    /// <summary>
    /// Dry-run scanner: read-only, 30 seconds per category, honest
    /// partial results, streaming counts (no giant file lists).
    /// </summary>
    public sealed class CleanerScanner
    {
        public static readonly TimeSpan CategoryTimeout =
            TimeSpan.FromSeconds(30);

        private readonly CleanerCatalog _catalog;
        private readonly IBrowserProcessProbe _browserProbe;
        private readonly IRecycleBinAdapter _recycleBin;
        private readonly IRebootPendingProbe _rebootProbe;
        private readonly IDevToolProcessProbe _devProbe;
        private readonly PrivacyTraces _privacy;
        private readonly Func<DateTimeOffset> _clock;

        public CleanerScanner(CleanerCatalog? catalog = null,
            IBrowserProcessProbe? browserProbe = null,
            IRecycleBinAdapter? recycleBin = null,
            IRebootPendingProbe? rebootProbe = null,
            PrivacyTraces? privacy = null,
            Func<DateTimeOffset>? clock = null,
            IDevToolProcessProbe? devProbe = null)
        {
            _catalog = catalog ?? new CleanerCatalog();
            _browserProbe = browserProbe ?? new WindowsBrowserProcessProbe();
            _recycleBin = recycleBin ?? new WindowsRecycleBinAdapter();
            _rebootProbe = rebootProbe ?? new WindowsRebootPendingProbe();
            _privacy = privacy ?? new PrivacyTraces();
            _devProbe = devProbe ?? new WindowsDevToolProcessProbe();
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
        }

        public async Task<CleanerPreview> ScanAsync(
            IReadOnlyCollection<CleanerCategoryId> selected,
            IProgress<string>? progress = null,
            CancellationToken ct = default)
        {
            var scannedAt = _clock();
            var results = new List<CleanerCategoryPreview>();
            foreach (var id in selected)
            {
                ct.ThrowIfCancellationRequested();
                var category = _catalog.Get(id);
                progress?.Report(category.TitleKey);
                results.Add(await ScanCategoryAsync(category, scannedAt, ct)
                    .ConfigureAwait(false));
            }
            return new CleanerPreview(scannedAt, results);
        }

        private async Task<CleanerCategoryPreview> ScanCategoryAsync(
            CleanerCategory category, DateTimeOffset scannedAt,
            CancellationToken ct)
        {
            if (category.BrowserKey != null
                && _browserProbe.IsRunning(category.BrowserKey))
            {
                return Skipped(category, CleanerSkipReason.BrowserRunning);
            }
            if (_devProbe.IsRunning(category.Id))
            {
                return Skipped(category, CleanerSkipReason.ToolRunning);
            }
            if (category.Id == CleanerCategoryId.SystemUpdateDownload
                && _rebootProbe.IsRebootPending())
            {
                return Skipped(category, CleanerSkipReason.RebootPending);
            }
            using var timeout = CancellationTokenSource
                .CreateLinkedTokenSource(ct);
            timeout.CancelAfter(CategoryTimeout);
            try
            {
                return await Task.Run(
                    () => ScanCategoryCore(category, scannedAt,
                        timeout.Token), timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Skipped(category, CleanerSkipReason.TimedOut,
                    isPartial: true);
            }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException)
            {
                return Skipped(category, CleanerSkipReason.SourceError,
                    isPartial: true, error: ex.Message);
            }
        }

        private CleanerCategoryPreview ScanCategoryCore(
            CleanerCategory category, DateTimeOffset scannedAt,
            CancellationToken ct)
        {
            if (category.Id == CleanerCategoryId.RecycleBin)
            {
                var (items, binBytes) = _recycleBin.Query();
                return new CleanerCategoryPreview(category, items, binBytes,
                    0, false, CleanerSkipReason.None, null,
                    Array.Empty<string>());
            }
            if (category.Id == CleanerCategoryId.PrivacyRegistry)
            {
                var snapshot = _privacy.Capture();
                long values = snapshot.Values.Count(v => v != null);
                return new CleanerCategoryPreview(category, values, 0,
                    0, false, CleanerSkipReason.None, null,
                    Array.Empty<string>());
            }
            if (category.Id == CleanerCategoryId.DismComponentCleanup)
            {
                // Size unknown until DISM analyze runs elevated; the
                // preview says so instead of inventing a number.
                return new CleanerCategoryPreview(category, 0, 0,
                    0, false, CleanerSkipReason.None, null,
                    Array.Empty<string>());
            }
            long count = 0, bytes = 0;
            var sample = new List<string>();
            foreach (var (file, _) in CleanerFileRules.Enumerate(
                         category.Roots, category.CutoffHours,
                         scannedAt, _clock(), ct))
            {
                count++;
                bytes += file.Length;
                if (sample.Count < 5) sample.Add(file.Name);
            }
            return new CleanerCategoryPreview(category, count, bytes,
                0, false, CleanerSkipReason.None, null, sample);
        }

        private static CleanerCategoryPreview Skipped(
            CleanerCategory category, CleanerSkipReason reason,
            bool isPartial = false, string? error = null)
            => new(category, 0, 0, 0, isPartial, reason, error,
                Array.Empty<string>());
    }

    public sealed class WindowsRecycleBinAdapter : IRecycleBinAdapter
    {
        [System.Runtime.InteropServices.StructLayout(
            System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct SHQUERYRBINFO
        {
            public int cbSize;
            public long i64Size;
            public long i64NumItems;
        }

        [System.Runtime.InteropServices.DllImport("shell32.dll",
            CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int SHQueryRecycleBin(string? pszRootPath,
            ref SHQUERYRBINFO pSHQueryRBInfo);

        [System.Runtime.InteropServices.DllImport("shell32.dll",
            CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int SHEmptyRecycleBin(IntPtr hwnd,
            string? pszRootPath, uint dwFlags);

        public (long Items, long Bytes) Query()
        {
            var info = new SHQUERYRBINFO
            {
                cbSize = System.Runtime.InteropServices.Marshal
                    .SizeOf<SHQUERYRBINFO>()
            };
            int hr = SHQueryRecycleBin(null, ref info);
            return hr == 0 ? (info.i64NumItems, info.i64Size) : (0, 0);
        }

        public (long Items, long Bytes) Empty()
        {
            var before = Query();
            // SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND
            SHEmptyRecycleBin(IntPtr.Zero, null, 0x1 | 0x2 | 0x4);
            var after = Query();
            return (Math.Max(0, before.Items - after.Items),
                Math.Max(0, before.Bytes - after.Bytes));
        }
    }
}
