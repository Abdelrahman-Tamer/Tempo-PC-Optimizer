using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Tempo.Services.Optimization.Cleaner
{
    public sealed record BrowserProfile(string BrowserKey, string ProfileDir);

    /// <summary>
    /// Discovers Chromium (Chrome/Edge/Brave) and Firefox profiles and
    /// derives exact cache / cookies-history file roots. Passwords
    /// (Login Data), Bookmarks and Extensions are never in any root.
    /// </summary>
    public static class BrowserProfileDiscovery
    {
        public static readonly string[] BrowserKeys =
            { "chrome", "edge", "brave", "firefox" };

        private static string ChromiumBase(string localAppData, string key)
            => key switch
            {
                "chrome" => Path.Combine(localAppData, "Google", "Chrome", "User Data"),
                "edge" => Path.Combine(localAppData, "Microsoft", "Edge", "User Data"),
                "brave" => Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data"),
                _ => string.Empty
            };

        public static IReadOnlyList<BrowserProfile> Discover(
            string localAppData, string roamingAppData)
        {
            var profiles = new List<BrowserProfile>();
            foreach (string key in new[] { "chrome", "edge", "brave" })
            {
                string baseDir = ChromiumBase(localAppData, key);
                if (!Directory.Exists(baseDir)) continue;
                foreach (string dir in SafeDirs(baseDir))
                {
                    string name = Path.GetFileName(dir);
                    if (name.Equals("Default", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Guest Profile", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("System Profile", StringComparison.OrdinalIgnoreCase))
                    {
                        profiles.Add(new BrowserProfile(key, dir));
                    }
                }
            }
            profiles.AddRange(DiscoverFirefox(roamingAppData));
            return profiles;
        }

        private static IEnumerable<string> SafeDirs(string dir)
        {
            try { return Directory.GetDirectories(dir); }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException) { return Array.Empty<string>(); }
        }

        private static IEnumerable<BrowserProfile> DiscoverFirefox(
            string roamingAppData)
        {
            string baseDir = Path.Combine(roamingAppData, "Mozilla", "Firefox");
            var found = new List<BrowserProfile>();
            string ini = Path.Combine(baseDir, "profiles.ini");
            try
            {
                if (File.Exists(ini))
                {
                    bool relative = true;
                    foreach (string raw in File.ReadAllLines(ini))
                    {
                        string line = raw.Trim();
                        if (line.StartsWith("IsRelative=", StringComparison.OrdinalIgnoreCase))
                            relative = line.EndsWith("1", StringComparison.Ordinal);
                        else if (line.StartsWith("Path=", StringComparison.OrdinalIgnoreCase))
                        {
                            string p = line.Substring(5).Trim()
                                .Replace('/', Path.DirectorySeparatorChar);
                            string full = relative ? Path.Combine(baseDir, p) : p;
                            if (Directory.Exists(full))
                                found.Add(new BrowserProfile("firefox", full));
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException) { /* fall through */ }
            if (found.Count == 0)
            {
                string profilesDir = Path.Combine(baseDir, "Profiles");
                foreach (string dir in SafeDirs(profilesDir))
                    found.Add(new BrowserProfile("firefox", dir));
            }
            return found;
        }

        /// <summary>Cache roots only. Service Worker CacheStorage is
        /// offline site data, not innocent cache, and stays out.</summary>
        public static IReadOnlyList<string> CacheRoots(BrowserProfile profile)
        {
            if (profile.BrowserKey == "firefox")
            {
                return new[]
                {
                    Path.Combine(profile.ProfileDir, "cache2", "entries"),
                    Path.Combine(profile.ProfileDir, "startupCache")
                };
            }
            return new[]
            {
                Path.Combine(profile.ProfileDir, "Cache"),
                Path.Combine(profile.ProfileDir, "Code Cache"),
                Path.Combine(profile.ProfileDir, "GPUCache")
            };
        }

        /// <summary>Cookies/history files only; never Login Data,
        /// Bookmarks, or Extensions.</summary>
        public static IReadOnlyList<string> CookiesHistoryFiles(
            BrowserProfile profile)
        {
            if (profile.BrowserKey == "firefox")
            {
                return new[]
                {
                    Path.Combine(profile.ProfileDir, "cookies.sqlite"),
                    Path.Combine(profile.ProfileDir, "places.sqlite"),
                    Path.Combine(profile.ProfileDir, "sessionstore.jsonlz4")
                };
            }
            return new[]
            {
                Path.Combine(profile.ProfileDir, "Network", "Cookies"),
                Path.Combine(profile.ProfileDir, "Cookies"),
                Path.Combine(profile.ProfileDir, "History"),
                Path.Combine(profile.ProfileDir, "Sessions")
            };
        }

        public static string ExpectedExeName(string browserKey) => browserKey switch
        {
            "chrome" => "chrome.exe",
            "edge" => "msedge.exe",
            "brave" => "brave.exe",
            "firefox" => "firefox.exe",
            _ => string.Empty
        };

        /// <summary>True only when a running process's executable file
        /// name matches the browser and its path sits under a known
        /// install area (Program Files / LocalAppData). A fake process
        /// with the same name elsewhere does not block cleanup, and a
        /// background-mode browser still counts as running.</summary>
        internal static bool IsBrowserExePath(string browserKey, string? exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath)) return false;
            if (!Path.GetFileName(exePath).Equals(
                    ExpectedExeName(browserKey),
                    StringComparison.OrdinalIgnoreCase))
                return false;
            string full;
            try { full = Path.GetFullPath(exePath); }
            catch (Exception ex) when (ex is ArgumentException
                or IOException) { return false; }
            foreach (var folder in new[]
                     {
                         Environment.SpecialFolder.ProgramFiles,
                         Environment.SpecialFolder.ProgramFilesX86,
                         Environment.SpecialFolder.LocalApplicationData
                     })
            {
                string root = Environment.GetFolderPath(folder);
                if (!string.IsNullOrWhiteSpace(root)
                    && full.StartsWith(
                        root.TrimEnd(Path.DirectorySeparatorChar)
                        + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }

    public sealed class WindowsBrowserProcessProbe : IBrowserProcessProbe
    {
        public bool IsRunning(string browserKey)
        {
            string exe = BrowserProfileDiscovery.ExpectedExeName(browserKey);
            if (exe.Length == 0) return false;
            string processName = Path.GetFileNameWithoutExtension(exe);
            foreach (var process in Process.GetProcessesByName(processName))
            {
                using (process)
                {
                    try
                    {
                        if (BrowserProfileDiscovery.IsBrowserExePath(
                                browserKey, process.MainModule?.FileName))
                            return true;
                    }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
                        or InvalidOperationException or NotSupportedException)
                    {
                        // Cannot read the path: fail closed, treat as running.
                        return true;
                    }
                }
            }
            return false;
        }
    }
}
