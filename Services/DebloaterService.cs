using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services.Elevation;

namespace Tempo.Services
{
    public sealed record DebloatAllowlistEntry(
        string PackageFamilyName,
        string PackageName,
        string DisplayNameEn,
        string DisplayNameAr,
        string ReinstallReference);

    public sealed record InstalledAppxPackage(
        string PackageName,
        string PackageFamilyName,
        string PackageFullName,
        string Version = "");

    public sealed record AppxRemovalResult(
        bool Succeeded,
        string? Error = null);

    public interface IAppxDebloatAdapter
    {
        Task<IReadOnlyList<InstalledAppxPackage>> GetInstalledPackagesAsync(CancellationToken ct = default);
        Task<AppxRemovalResult> RemoveCurrentUserPackageAsync(string packageFullName, CancellationToken ct = default);
    }

    /// <summary>
    /// Closed, double-locked allowlist of safe optional consumer AppX packages.
    /// Every entry MUST be present here AND pass HardcodedRedList.ValidateTarget(Debloat).
    /// Store, WinGet/DesktopAppInstaller, SecHealthUI, Edge, Terminal, Calculator,
    /// Paint, Notepad, Photos, Snipping Tool, Camera, codecs, UI.Xaml, and VCLibs
    /// are permanently excluded.
    /// </summary>
    public static class DebloaterCatalog
    {
        public const string ActionId = "tune.debloat.remove-user";
        public const string Category = "tune.debloat";

        private static readonly DebloatAllowlistEntry[] CuratedEntries =
        {
            new("Clipchamp.Clipchamp_yxz26nhyzhsrt", "Clipchamp.Clipchamp", "Microsoft Clipchamp", "Microsoft Clipchamp", "Microsoft Store / winget install 9P1J8S7CCWWT"),
            new("Microsoft.BingNews_8wekyb3d8bbwe", "Microsoft.BingNews", "Microsoft News", "أخبار Microsoft", "Microsoft Store / winget install 9WZDNCRFHVFW"),
            new("Microsoft.BingWeather_8wekyb3d8bbwe", "Microsoft.BingWeather", "Microsoft Weather", "الطقس من Microsoft", "Microsoft Store / winget install 9WZDNCRFJ3Q2"),
            new("Microsoft.MicrosoftSolitaireCollection_8wekyb3d8bbwe", "Microsoft.MicrosoftSolitaireCollection", "Microsoft Solitaire Collection", "مجموعة ألعاب سوليتير", "Microsoft Store / winget install 9WZDNCRFHWD2"),
            new("Microsoft.ZuneMusic_8wekyb3d8bbwe", "Microsoft.ZuneMusic", "Media Player (Legacy Groove)", "مشغّل الوسائط (Groove)", "Microsoft Store / winget install 9WZDNCRFJ3PT"),
            new("Microsoft.ZuneVideo_8wekyb3d8bbwe", "Microsoft.ZuneVideo", "Movies & TV", "الأفلام والتلفاز", "Microsoft Store / winget install 9WZDNCRFJ3P2"),
            new("Microsoft.Getstarted_8wekyb3d8bbwe", "Microsoft.Getstarted", "Microsoft Tips (Get Started)", "تلميحات Windows", "Microsoft Store / winget install 9WZDNCRDTBVB"),
            new("Microsoft.People_8wekyb3d8bbwe", "Microsoft.People", "Microsoft People", "جهات اتصال Microsoft", "Microsoft Store / winget install 9NBLGGH10PG8"),
            new("Microsoft.MicrosoftOfficeHub_8wekyb3d8bbwe", "Microsoft.MicrosoftOfficeHub", "Microsoft 365 (Office Hub)", "تطبيق Microsoft 365", "Microsoft Store / winget install 9WZDNCRD29V9"),
            new("Microsoft.WindowsFeedbackHub_8wekyb3d8bbwe", "Microsoft.WindowsFeedbackHub", "Feedback Hub", "مركز الملاحظات", "Microsoft Store / winget install 9NBLGGH4R32N"),
            new("MicrosoftCorporationII.QuickAssist_8wekyb3d8bbwe", "MicrosoftCorporationII.QuickAssist", "Quick Assist", "المساعدة السريعة", "Microsoft Store / winget install 9P7BP5VNWKX5"),
            new("Microsoft.Todos_8wekyb3d8bbwe", "Microsoft.Todos", "Microsoft To Do", "تطبيق Microsoft To Do", "Microsoft Store / winget install 9NBLGGH5R558"),
            new("Microsoft.549981C3F5F10_8wekyb3d8bbwe", "Microsoft.549981C3F5F10", "Cortana", "Cortana", "Microsoft Store / winget install 9NFFX4SZZ23L")
        };

        private static readonly Dictionary<string, DebloatAllowlistEntry> ByFamilyName =
            CuratedEntries.ToDictionary(e => e.PackageFamilyName, StringComparer.OrdinalIgnoreCase);

        private static readonly Dictionary<string, DebloatAllowlistEntry> ByPackageName =
            CuratedEntries.ToDictionary(e => e.PackageName, StringComparer.OrdinalIgnoreCase);

        private static readonly char[] ForbiddenFullNameChars =
        {
            '*', '?', '\'', '"', ';', '|', '`', '$', '&', '<', '>', '(', ')', '\\', '/'
        };

        public static IReadOnlyList<DebloatAllowlistEntry> Allowlist => CuratedEntries;

        public static bool TryGetEntry(string? packageNameOrFamily, out DebloatAllowlistEntry? entry)
        {
            entry = null;
            if (string.IsNullOrWhiteSpace(packageNameOrFamily))
                return false;

            string trimmed = packageNameOrFamily.Trim();
            if (trimmed.IndexOfAny(ForbiddenFullNameChars) >= 0 || trimmed.Any(char.IsWhiteSpace) || trimmed.Any(char.IsControl))
                return false;

            if (ByFamilyName.TryGetValue(trimmed, out var famMatch))
            {
                entry = famMatch;
                return true;
            }

            if (ByPackageName.TryGetValue(trimmed, out var nameMatch))
            {
                entry = nameMatch;
                return true;
            }

            // Support PackageFullName prefix matching (e.g. Name_Version_Arch_ResourceId_PublisherId)
            int underscore = trimmed.IndexOf('_');
            if (underscore > 0)
            {
                string prefix = trimmed.Substring(0, underscore);
                if (ByPackageName.TryGetValue(prefix, out var prefixMatch))
                {
                    entry = prefixMatch;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Double-lock check: MUST match the closed allowlist AND pass HardcodedRedList.
        /// Rejects unknown, wildcard, Store, WinGet, security, Edge, and core apps fail-closed.
        /// </summary>
        public static bool IsAllowedPackage(string? packageNameOrFamily)
        {
            if (string.IsNullOrWhiteSpace(packageNameOrFamily))
                return false;

            string trimmed = packageNameOrFamily.Trim();
            if (!TryGetEntry(trimmed, out var entry) || entry == null)
                return false;

            // Validate both the input and the canonical allowlist entry against HardcodedRedList
            return HardcodedRedList.ValidateTarget(RedListTargetKind.Debloat, trimmed).IsAllowed
                && HardcodedRedList.ValidateTarget(RedListTargetKind.Debloat, entry.PackageName).IsAllowed
                && HardcodedRedList.ValidateTarget(RedListTargetKind.Debloat, entry.PackageFamilyName).IsAllowed;
        }

        /// <summary>
        /// Validates an exact PackageFullName before passing to Remove-AppxPackage.
        /// Rejects wildcards, whitespace, shell metacharacters, non-allowlisted names, and red-listed targets.
        /// </summary>
        public static bool IsExactPackageFullNameSafe(string? packageFullName)
        {
            if (string.IsNullOrWhiteSpace(packageFullName))
                return false;

            string trimmed = packageFullName.Trim();
            if (trimmed.Length > 256 || trimmed.Any(char.IsWhiteSpace) || trimmed.Any(char.IsControl))
                return false;

            if (trimmed.IndexOfAny(ForbiddenFullNameChars) >= 0)
                return false;

            // Must contain package structure separators (Name_Version_Arch__PublisherHash)
            string[] parts = trimmed.Split('_');
            if (parts.Length < 4)
                return false;

            string packageName = parts[0];
            if (!ByPackageName.TryGetValue(packageName, out var entry))
                return false;

            return HardcodedRedList.ValidateTarget(RedListTargetKind.Debloat, packageName).IsAllowed
                && HardcodedRedList.ValidateTarget(RedListTargetKind.Debloat, entry.PackageFamilyName).IsAllowed
                && HardcodedRedList.ValidateTarget(RedListTargetKind.Debloat, trimmed).IsAllowed;
        }
    }

    /// <summary>
    /// Current-user-only AppX Debloater service. Zero -AllUsers, zero wildcards, zero UAC.
    /// </summary>
    public static class DebloaterService
    {
        public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(45);

        public static IReadOnlyList<InstalledAppxPackage> FilterToAllowlisted(IEnumerable<InstalledAppxPackage> installed)
        {
            if (installed == null)
                return Array.Empty<InstalledAppxPackage>();

            return installed
                .Where(p => p != null
                    && DebloaterCatalog.IsAllowedPackage(p.PackageFamilyName)
                    && DebloaterCatalog.IsAllowedPackage(p.PackageName)
                    && DebloaterCatalog.IsExactPackageFullNameSafe(p.PackageFullName))
                .GroupBy(p => p.PackageFamilyName, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(p => p.PackageName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static string BuildGetPackagesCommandArguments()
            => "-NoProfile -NonInteractive -Command \"Get-AppxPackage | Select-Object Name,PackageFamilyName,PackageFullName,Version | ConvertTo-Json -Compress\"";

        public static string BuildRemoveCommandArguments(string packageFullName)
        {
            if (!DebloaterCatalog.IsExactPackageFullNameSafe(packageFullName))
            {
                throw new InvalidOperationException(
                    $"Blocked package removal: '{packageFullName}' is not in the closed safe allowlist or failed HardcodedRedList validation.");
            }

            string trimmed = packageFullName.Trim();
            // Current-user only. Never passes -AllUsers, never uses wildcards.
            return $"-NoProfile -NonInteractive -Command \"Remove-AppxPackage -Package '{trimmed}' -ErrorAction Stop\"";
        }

        public static bool IsRedListBlocked(string? identifier)
            => !HardcodedRedList.ValidateTarget(RedListTargetKind.Debloat, identifier).IsAllowed;
    }

    /// <summary>
    /// Production Windows adapter invoking current-user PowerShell AppX cmdlets without UAC.
    /// </summary>
    public sealed class WindowsAppxDebloatAdapter : IAppxDebloatAdapter
    {
        public async Task<IReadOnlyList<InstalledAppxPackage>> GetInstalledPackagesAsync(CancellationToken ct = default)
        {
            string args = DebloaterService.BuildGetPackagesCommandArguments();
            var (exitCode, stdout, _) = await RunPowerShellAsync(args, ct).ConfigureAwait(false);
            if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
                return Array.Empty<InstalledAppxPackage>();

            var list = new List<InstalledAppxPackage>();
            try
            {
                using var doc = JsonDocument.Parse(stdout);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                        TryAddPackage(el, list);
                }
                else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    TryAddPackage(doc.RootElement, list);
                }
            }
            catch (JsonException)
            {
                return Array.Empty<InstalledAppxPackage>();
            }

            return DebloaterService.FilterToAllowlisted(list);
        }

        public async Task<AppxRemovalResult> RemoveCurrentUserPackageAsync(string packageFullName, CancellationToken ct = default)
        {
            string args;
            try
            {
                args = DebloaterService.BuildRemoveCommandArguments(packageFullName);
            }
            catch (InvalidOperationException ex)
            {
                return new AppxRemovalResult(false, ex.Message);
            }

            var (exitCode, _, stderr) = await RunPowerShellAsync(args, ct).ConfigureAwait(false);
            return exitCode == 0
                ? new AppxRemovalResult(true)
                : new AppxRemovalResult(false, string.IsNullOrWhiteSpace(stderr) ? $"Remove-AppxPackage exited with code {exitCode}." : stderr.Trim());
        }

        private static void TryAddPackage(JsonElement el, List<InstalledAppxPackage> target)
        {
            string name = GetString(el, "Name");
            string family = GetString(el, "PackageFamilyName");
            string full = GetString(el, "PackageFullName");
            string version = GetString(el, "Version");

            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(family) && !string.IsNullOrWhiteSpace(full))
            {
                target.Add(new InstalledAppxPackage(name, family, full, version));
            }
        }

        private static string GetString(JsonElement el, string prop)
            => el.TryGetProperty(prop, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : string.Empty;

        private static async Task<(int ExitCode, string StdOut, string StdErr)> RunPowerShellAsync(string arguments, CancellationToken ct)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var process = Process.Start(psi);
            if (process == null)
                return (-1, string.Empty, "Failed to start PowerShell.");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(DebloaterService.CommandTimeout);

            try
            {
                Task<string> outTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                Task<string> errTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                string stdout = await outTask.ConfigureAwait(false);
                string stderr = await errTask.ConfigureAwait(false);
                return (process.ExitCode, stdout, stderr);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                if (ct.IsCancellationRequested)
                    throw;
                return (-1, string.Empty, "Command timed out.");
            }
        }
    }
}
