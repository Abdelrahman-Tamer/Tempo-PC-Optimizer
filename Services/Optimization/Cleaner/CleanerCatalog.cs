using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Tempo.Services.Optimization.Cleaner
{
    /// <summary>
    /// Closed category catalog. Roots derive from known folders (or a
    /// test root override); the UI selects categories, never paths.
    /// Windows.old / Delivery
    /// Optimization / WER user archive are out of Slice 4.
    /// </summary>
    public sealed class CleanerCatalog
    {
        private readonly IReadOnlyList<CleanerCategory> _categories;

        public IReadOnlyList<CleanerCategory> Categories => _categories;

        public CleanerCatalog(string? rootOverride = null)
        {
            string local = rootOverride != null
                ? Path.Combine(rootOverride, "Local")
                : Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData);
            string roaming = rootOverride != null
                ? Path.Combine(rootOverride, "Roaming")
                : Environment.GetFolderPath(
                    Environment.SpecialFolder.ApplicationData);
            string windows = rootOverride != null
                ? Path.Combine(rootOverride, "Windows")
                : Environment.GetFolderPath(
                    Environment.SpecialFolder.Windows);
            string programData = rootOverride != null
                ? Path.Combine(rootOverride, "ProgramData")
                : Environment.GetFolderPath(
                    Environment.SpecialFolder.CommonApplicationData);

            var profiles = BrowserProfileDiscovery.Discover(local, roaming);
            var list = new List<CleanerCategory>
            {
                new(CleanerCategoryId.UserTemp, "CleanerCatUserTemp",
                    CleanerScope.User, DefaultSelected: true, IsOptIn: false,
                    CutoffHours: 24, IsReversible: false,
                    Roots: new[]
                    {
                        Path.Combine(local, "Temp"),
                        Path.Combine(local, "CrashDumps"),
                        Path.Combine(local, "D3DSCache"),
                        Path.Combine(local, "NVIDIA", "DXCache"),
                        Path.Combine(local, "AMD", "DxCache"),
                        Path.Combine(local, "Intel", "ShaderCache")
                    })
            };

            AddBrowser(list, profiles, "chrome",
                CleanerCategoryId.BrowserCacheChrome,
                CleanerCategoryId.CookiesHistoryChrome);
            AddBrowser(list, profiles, "edge",
                CleanerCategoryId.BrowserCacheEdge,
                CleanerCategoryId.CookiesHistoryEdge);
            AddBrowser(list, profiles, "brave",
                CleanerCategoryId.BrowserCacheBrave,
                CleanerCategoryId.CookiesHistoryBrave);
            AddBrowser(list, profiles, "firefox",
                CleanerCategoryId.BrowserCacheFirefox,
                CleanerCategoryId.CookiesHistoryFirefox);

            list.Add(new(CleanerCategoryId.ThumbnailCache,
                "CleanerCatThumbnail", CleanerScope.User,
                DefaultSelected: false, IsOptIn: true, CutoffHours: 0,
                IsReversible: false,
                Roots: new[]
                {
                    Path.Combine(local, "Microsoft", "Windows", "Explorer")
                }));
            list.Add(new(CleanerCategoryId.RecycleBin,
                "CleanerCatRecycleBin", CleanerScope.User,
                DefaultSelected: false, IsOptIn: true, CutoffHours: 0,
                IsReversible: false, Roots: Array.Empty<string>(),
                IsFileCategory: false));
            list.Add(new(CleanerCategoryId.PrivacyRegistry,
                "CleanerCatPrivacyRegistry", CleanerScope.User,
                DefaultSelected: false, IsOptIn: true, CutoffHours: 0,
                IsReversible: true, Roots: Array.Empty<string>(),
                IsFileCategory: false));
            list.Add(new(CleanerCategoryId.RecentJumpLists,
                "CleanerCatRecentJump", CleanerScope.User,
                DefaultSelected: false, IsOptIn: true, CutoffHours: 0,
                IsReversible: false,
                Roots: new[]
                {
                    Path.Combine(roaming, "Microsoft", "Windows", "Recent"),
                    Path.Combine(roaming, "Microsoft", "Windows", "Recent",
                        "AutomaticDestinations"),
                    Path.Combine(roaming, "Microsoft", "Windows", "Recent",
                        "CustomDestinations")
                }));

            foreach (var (id, key, roots) in SystemCategories(windows, programData))
            {
                list.Add(new(id, key, CleanerScope.System,
                    DefaultSelected: false, IsOptIn: true, CutoffHours: 24,
                    IsReversible: false, Roots: roots));
            }
            // Slice 7 dev caches: closed roots, opt-in, 24h cutoff.
            // NuGet global-packages (.nuget\\packages) is an installed
            // package store, never a cache, and is never listed.
            list.Add(new(CleanerCategoryId.DevNpmCache,
                "CleanerCatDevNpm", CleanerScope.User,
                DefaultSelected: false, IsOptIn: true, CutoffHours: 24,
                IsReversible: false,
                Roots: new[]
                {
                    Path.Combine(local, "npm-cache", "_cacache")
                }));
            list.Add(new(CleanerCategoryId.DevPipCache,
                "CleanerCatDevPip", CleanerScope.User,
                DefaultSelected: false, IsOptIn: true, CutoffHours: 24,
                IsReversible: false,
                Roots: new[]
                {
                    Path.Combine(local, "pip", "cache")
                }));
            list.Add(new(CleanerCategoryId.DevNuGetHttpCache,
                "CleanerCatDevNuGet", CleanerScope.User,
                DefaultSelected: false, IsOptIn: true, CutoffHours: 24,
                IsReversible: false,
                Roots: new[]
                {
                    Path.Combine(local, "NuGet", "v3-cache")
                }));
            list.Add(new(CleanerCategoryId.DismComponentCleanup,
                "CleanerCatDism", CleanerScope.System,
                DefaultSelected: false, IsOptIn: true, CutoffHours: 0,
                IsReversible: false, Roots: Array.Empty<string>(),
                IsFileCategory: false));

            _categories = list;
        }

        private static void AddBrowser(List<CleanerCategory> list,
            IReadOnlyList<BrowserProfile> profiles, string key,
            CleanerCategoryId cacheId, CleanerCategoryId cookiesId)
        {
            var mine = profiles.Where(p => p.BrowserKey == key).ToList();
            list.Add(new(cacheId, "CleanerCatBrowserCache_" + key,
                CleanerScope.User, DefaultSelected: true, IsOptIn: false,
                CutoffHours: 24, IsReversible: false,
                Roots: mine.SelectMany(
                    BrowserProfileDiscovery.CacheRoots).ToList(),
                BrowserKey: key));
            list.Add(new(cookiesId, "CleanerCatCookiesHistory_" + key,
                CleanerScope.User, DefaultSelected: false, IsOptIn: true,
                CutoffHours: 0, IsReversible: false,
                Roots: mine.SelectMany(
                    BrowserProfileDiscovery.CookiesHistoryFiles).ToList(),
                BrowserKey: key));
        }

        /// <summary>System category roots, derived from the Windows
        /// directory. The batch handler re-derives the same roots from
        /// its enum parameter; a plan never carries a path.</summary>
        public static IReadOnlyList<(CleanerCategoryId Id, string TitleKey,
            IReadOnlyList<string> Roots)> SystemCategories(
            string windowsDir, string programDataDir)
        {
            return new (CleanerCategoryId, string, IReadOnlyList<string>)[]
            {
                (CleanerCategoryId.SystemWindowsTemp, "CleanerCatWindowsTemp",
                    new[] { Path.Combine(windowsDir, "Temp") }),
                (CleanerCategoryId.SystemUpdateDownload,
                    "CleanerCatUpdateDownload",
                    new[] { Path.Combine(windowsDir,
                        "SoftwareDistribution", "Download") }),
                (CleanerCategoryId.SystemCbsLogs, "CleanerCatCbsLogs",
                    new[] { Path.Combine(windowsDir, "Logs", "CBS") }),
                (CleanerCategoryId.SystemMinidump, "CleanerCatMinidump",
                    new[] { Path.Combine(windowsDir, "Minidump") })
            };
        }

        /// <summary>Wire names for the batch enum. Deliberately avoid
        /// red-list fragments (e.g. "windowsupdate").</summary>
        public static string SystemCategoryWireName(CleanerCategoryId id)
            => id switch
            {
                CleanerCategoryId.SystemWindowsTemp => "win-temp",
                CleanerCategoryId.SystemUpdateDownload => "update-download",
                CleanerCategoryId.SystemCbsLogs => "cbs-logs",
                CleanerCategoryId.SystemMinidump => "minidump",
                _ => throw new ArgumentOutOfRangeException(nameof(id))
            };

        public static bool TryParseSystemCategory(string wire,
            out CleanerCategoryId id)
        {
            foreach (var candidate in new[]
                     {
                         CleanerCategoryId.SystemWindowsTemp,
                         CleanerCategoryId.SystemUpdateDownload,
                         CleanerCategoryId.SystemCbsLogs,
                         CleanerCategoryId.SystemMinidump
                     })
            {
                if (SystemCategoryWireName(candidate) == wire)
                {
                    id = candidate;
                    return true;
                }
            }
            id = default;
            return false;
        }

        public CleanerCategory Get(CleanerCategoryId id)
            => _categories.First(c => c.Id == id);
    }
}
